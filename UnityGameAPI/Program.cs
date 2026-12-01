using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MySqlConnector;

var builder = WebApplication.CreateBuilder(args);

// MySQL credentials stay on the API host, outside version control. Prefer the
// project/host configuration, then the copy beside the executable when launched
// from another working directory.
string localSettingsPath = Path.Combine(builder.Environment.ContentRootPath, "appsettings.Local.json");
if (!File.Exists(localSettingsPath))
    localSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.Local.json");
builder.Configuration.AddJsonFile(localSettingsPath, optional: true, reloadOnChange: false);
string connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GameDatabase")
    ?? builder.Configuration.GetConnectionString("GameDatabase")
    ?? throw new InvalidOperationException("Configure ConnectionStrings__GameDatabase or appsettings.Local.json.");

// ASPNETCORE_URLS / --urls can configure LAN or hosted deployment without recompiling.
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:9999");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 524288);

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// ======================================================
// GET /api/leaderboard
// Top 10 người chơi, mỗi người lấy kết quả tốt nhất.
// Unity yêu cầu JSON có thuộc tính "attempts".
// ======================================================
app.MapGet("/api/leaderboard", async () =>
{
    try
    {
        await using var connection =
            new MySqlConnection(connectionString);

        await connection.OpenAsync();

        const string sql = """
            WITH best_results AS (
                SELECT r.id, r.player_id, r.level, r.score,
                       ROW_NUMBER() OVER (
                           PARTITION BY r.player_id
                           ORDER BY r.score DESC, r.level DESC, r.id ASC
                       ) AS player_result_rank
                FROM game_results r
            )
            SELECT ROW_NUMBER() OVER (ORDER BY r.score DESC, r.level DESC, r.id ASC) AS `rank`,
                   p.display_name AS `name`, r.level, r.score, r.player_id
            FROM best_results r
            INNER JOIN players p ON p.id = r.player_id
            WHERE r.player_result_rank = 1
            ORDER BY r.score DESC, r.level DESC, r.id ASC
            LIMIT 10;
            """;

        await using var command =
            new MySqlCommand(sql, connection);

        await using var reader =
            await command.ExecuteReaderAsync();

        var players = new List<object>();

        while (await reader.ReadAsync())
        {
            players.Add(new
            {
                rank = checked((int)reader.GetInt64(0)),
                name = reader.GetString(1),
                level = reader.GetInt32(2),
                score = reader.GetInt32(3),
                playerId = reader.GetInt64(4)
            });
        }

        return Results.Ok(new
        {
            attempts = players
        });
    }
    catch (MySqlException exception)
    {
        app.Logger.LogError(
            exception,
            "Unable to load leaderboard."
        );

        return Results.Problem(
            "Unable to load leaderboard.",
            statusCode: 500
        );
    }
});

// ======================================================
// Đăng ký các endpoint trong GamePersistenceEndpoints.cs:
//
// GET  /api/players/{playerId}/save
// PUT  /api/players/{playerId}/save
// POST /api/scores
//
// Không khai báo thêm endpoint POST /api/scores cũ.
// ======================================================
app.MapGamePersistenceEndpoints(connectionString);

// Địa chỉ phải khớp với ServerConfig.ApiBaseUrl phía Unity:
// http://localhost:9999/api
app.Run();

// Model dùng cho endpoint POST /api/scores.
public record ScoreEntry(
    long PlayerId,
    Guid RunId,
    int Level,
    int Score
);
