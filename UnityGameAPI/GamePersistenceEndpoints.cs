using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MySqlConnector;

// Place this file beside Program.cs, in UnityGameAPI, NOT in Assets/Scripts.
// Uses the existing ScoreEntry record declared at the end of Program.cs.
public static class GamePersistenceEndpoints
{
    public static void MapGamePersistenceEndpoints(this WebApplication app, string connectionString)
    {
        app.MapGet("/api/players/{playerId:long}/save", async Task<IResult> (long playerId) =>
        {
            if (playerId <= 0) return Results.BadRequest(new { error = "Invalid player ID." });
            try
            {
                await using var db = new MySqlConnection(connectionString);
                await db.OpenAsync();
                await using var command = Command(db, null, """
                    SELECT COALESCE(s.revision, 0), s.save_json,
                           EXISTS(SELECT 1 FROM game_results r
                                  WHERE r.player_id = p.id AND r.run_id = s.run_id)
                    FROM players p
                    LEFT JOIN player_checkpoints s ON s.player_id = p.id
                    WHERE p.id = @playerId;
                    """, ("@playerId", playerId));
                await using var reader = await command.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return Results.NotFound(new { error = "Player does not exist." });

                JsonElement? saveData = null;
                string? operationId = null;
                if (!reader.IsDBNull(1))
                {
                    using var document = JsonDocument.Parse(reader.GetString(1));
                    (saveData, operationId) = ReadStoredCheckpoint(document.RootElement);
                }
                // An existing player with no save MUST receive HTTP 200, revision 0.
                return Results.Ok(new
                {
                    schemaVersion = 1,
                    revision = reader.GetInt64(0),
                    saveData,
                    operationId,
                    isCompleted = reader.GetBoolean(2)
                });
            }
            catch (Exception exception) when (exception is MySqlException or JsonException)
            {
                app.Logger.LogError(exception, "Unable to read checkpoint for {PlayerId}.", playerId);
                return Results.Problem("Unable to read checkpoint.", statusCode: 500);
            }
        });

        app.MapPut("/api/players/{playerId:long}/save",
            async Task<IResult> (long playerId, CheckpointWriteRequest request) =>
        {
            if (playerId <= 0 || request.SchemaVersion != 1 ||
                request.OperationId == Guid.Empty ||
                request.ExpectedRevision < 0 || request.ExpectedRevision == long.MaxValue ||
                !ValidateSave(request.SaveData, out string runId))
                return Results.BadRequest(new { error = "Invalid checkpoint." });

            try
            {
                await using var db = new MySqlConnection(connectionString);
                await db.OpenAsync();
                await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                // Both saves and score submissions lock the same player row first.
                if (!await LockPlayer(db, tx, playerId))
                    return Results.NotFound(new { error = "Player does not exist." });

                long revision = 0;
                JsonElement? previousSave = null;
                string? previousOperation = null;
                await using (var read = Command(db, tx,
                    "SELECT revision, save_json FROM player_checkpoints WHERE player_id = @playerId FOR UPDATE;",
                    ("@playerId", playerId)))
                {
                    await using var reader = await read.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                    {
                        revision = reader.GetInt64(0);
                        using var document = JsonDocument.Parse(reader.GetString(1));
                        (previousSave, previousOperation) = ReadStoredCheckpoint(document.RootElement);
                    }
                }

                string operationId = request.OperationId.ToString("D");
                if (previousOperation == operationId)
                {
                    // Retry after a lost response: return the original acknowledgement
                    // without incrementing revision or reopening a completed run.
                    if (revision != request.ExpectedRevision + 1 || previousSave == null ||
                        !JsonElement.DeepEquals(previousSave.Value, request.SaveData))
                        return Results.Conflict(new { error = "Operation ID was reused with different data.", revision });
                    await tx.CommitAsync();
                    return Results.Ok(new { revision, operationId });
                }
                if (revision != request.ExpectedRevision)
                    return Results.Conflict(new { error = "Checkpoint changed. Load again.", revision });

                if (await FindResult(db, tx, playerId, runId) != null)
                    return Results.Conflict(new { error = "This run is already completed." });

                long nextRevision = checked(revision + 1);
                await using (var write = Command(db, tx, """
                    INSERT INTO player_checkpoints (player_id, revision, run_id, save_json, updated_at)
                    VALUES (@playerId, @revision, @runId, @json, UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE
                        revision = @revision, run_id = @runId,
                        save_json = @json, updated_at = UTC_TIMESTAMP(6);
                    """, ("@playerId", playerId), ("@revision", nextRevision),
                    ("@runId", runId), ("@json", JsonSerializer.Serialize(new
                    { operationId, saveData = request.SaveData }))))
                {
                    await write.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
                return Results.Ok(new { revision = nextRevision, operationId });
            }
            catch (Exception exception) when (exception is MySqlException or JsonException)
            {
                app.Logger.LogError(exception, "Unable to save checkpoint for {PlayerId}.", playerId);
                return Results.Problem("Unable to save checkpoint.", statusCode: 500);
            }
        });

        // REPLACES the old /api/scores mapping in Program.cs. Do not register both.
        app.MapPost("/api/scores", async Task<IResult> (ScoreEntry score) =>
        {
            if (score.PlayerId <= 0 || score.RunId == Guid.Empty ||
                score.Level < 1 || score.Level > 99 || score.Score < 0)
                return Results.BadRequest(new { error = "Invalid score data." });
            try
            {
                await using var db = new MySqlConnection(connectionString);
                await db.OpenAsync();
                // Preserve UTC behavior when achieved_at is a TIMESTAMP column.
                await using (var utc = Command(db, null, "SET time_zone = '+00:00';"))
                    await utc.ExecuteNonQueryAsync();

                await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                if (!await LockPlayer(db, tx, score.PlayerId))
                    return Results.NotFound(new { error = "Player does not exist." });

                string runId = score.RunId.ToString("D");
                var previous = await FindResult(db, tx, score.PlayerId, runId);
                if (previous.HasValue)
                {
                    if (previous.Value.Level != score.Level || previous.Value.Score != score.Score)
                        return Results.Conflict(new { error = "This run has a different result." });
                    await tx.CommitAsync();
                    // Retrying the identical result succeeds, allowing Unity to clear its outbox.
                    return Results.Ok(new { message = "Score already saved" });
                }

                await using (var insert = Command(db, tx, """
                    INSERT INTO game_results (player_id, run_id, level, score, achieved_at)
                    VALUES (@playerId, @runId, @level, @score, UTC_TIMESTAMP());
                    """, ("@playerId", score.PlayerId), ("@runId", runId),
                    ("@level", score.Level), ("@score", score.Score)))
                {
                    await insert.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
                // GET derives isCompleted from game_results, so no second table update is needed.
                return Results.Json(new { message = "Score saved" }, statusCode: 201);
            }
            catch (MySqlException exception) when (exception.Number == 1062)
            {
                return Results.Conflict(new { error = "Result conflicts with an existing record." });
            }
            catch (MySqlException exception) when (exception.Number == 1452)
            {
                return Results.NotFound(new { error = "Player does not exist." });
            }
            catch (MySqlException exception)
            {
                app.Logger.LogError(exception, "Unable to save score.");
                return Results.Problem("Unable to save score.", statusCode: 500);
            }
        });
    }

    private static MySqlCommand Command(MySqlConnection db, MySqlTransaction? tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        var command = new MySqlCommand(sql, db, tx);
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command;
    }

    // Legacy save_json rows contain SaveData directly. New rows wrap the same
    // payload with an operation ID; no destructive database migration is required.
    internal static (JsonElement Data, string? OperationId) ReadStoredCheckpoint(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("saveData", out var data) &&
            root.TryGetProperty("operationId", out var operation) && operation.ValueKind == JsonValueKind.String)
            return (data.Clone(), operation.GetString());
        return (root.Clone(), null);
    }

    private static async Task<bool> LockPlayer(MySqlConnection db, MySqlTransaction tx, long playerId)
    {
        await using var command = Command(db, tx,
            "SELECT id FROM players WHERE id = @playerId FOR UPDATE;", ("@playerId", playerId));
        return await command.ExecuteScalarAsync() is not null;
    }

    private static async Task<(int Level, int Score)?> FindResult(
        MySqlConnection db, MySqlTransaction tx, long playerId, string runId)
    {
        await using var command = Command(db, tx,
            "SELECT level, score FROM game_results WHERE player_id = @playerId AND run_id = @runId;",
            ("@playerId", playerId), ("@runId", runId));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? (reader.GetInt32(0), reader.GetInt32(1)) : null;
    }

    internal static bool ValidateSave(JsonElement data, out string runId)
    {
        runId = "";
        if (data.ValueKind != JsonValueKind.Object || data.GetRawText().Length > 262144 ||
            !data.TryGetProperty("runId", out var id) || id.ValueKind != JsonValueKind.String ||
            !Guid.TryParseExact(id.GetString(), "D", out Guid parsed) || parsed == Guid.Empty)
            return false;
        runId = parsed.ToString("D");

        if (!Number(data, "playerX", -float.MaxValue) || !Number(data, "playerY", -float.MaxValue) ||
            !Number(data, "health", 0) || !Integer(data, "deathCount", 0, int.MaxValue) ||
            !Number(data, "respawnSecondsRemaining", 0) || !Integer(data, "score", 0, int.MaxValue) ||
            !Integer(data, "nextWaveNumber", 1, 71) ||
            !Integer(data, "totalXPHundredths", 0, long.MaxValue) ||
            !Integer(data, "bonusXPPercent", 0, int.MaxValue) || !Number(data, "coreHealth", 0, true) ||
            !data.TryGetProperty("turrets", out var turrets) || turrets.ValueKind != JsonValueKind.Array ||
            turrets.GetArrayLength() > 128)
            return false;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turret in turrets.EnumerateArray())
        {
            if (turret.ValueKind != JsonValueKind.Object ||
                !turret.TryGetProperty("turretId", out var name) || name.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(name.GetString()) || !ids.Add(name.GetString()!) ||
                !Number(turret, "currentHealth", 0) || !Number(turret, "damagePerTick", 0) ||
                !Number(turret, "attackRange", 0, true) || !Number(turret, "attackSpeedPoints", 0))
                return false;
        }
        return true;
    }

    private static bool Number(JsonElement data, string name, float minimum, bool exclusive = false) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetSingle(out float number) && float.IsFinite(number) &&
        (exclusive ? number > minimum : number >= minimum);

    private static bool Integer(JsonElement data, string name, long minimum, long maximum) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long number) && number >= minimum && number <= maximum;
}

public sealed class CheckpointWriteRequest
{
    public Guid OperationId { get; set; }
    public int SchemaVersion { get; set; }
    public long ExpectedRevision { get; set; } = -1;
    public JsonElement SaveData { get; set; }
}
