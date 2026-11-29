using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MySqlConnector;

var builder = WebApplication.CreateBuilder(args);

// Cấu hình kết nối MySQL.
// Thay YOUR_MYSQL_PASSWORD bằng mật khẩu MySQL của bạn.
string connectionString =
    "Server=localhost;" +
    "Port=3306;" +
    "Database=eternal_siege;" +
    "User ID=root;" +
    "Password=120901;" +
    "Connection Timeout=5;";

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// ======================================================
// GET /api/leaderboard
// Đọc bảng xếp hạng từ view v_leaderboard.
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
            SELECT `rank`, `name`, level, score
            FROM v_leaderboard
            ORDER BY `rank`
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
                score = reader.GetInt32(3)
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
app.Run("http://localhost:9999");

// Model dùng cho endpoint POST /api/scores.
public record ScoreEntry(
    long PlayerId,
    Guid RunId,
    int Level,
    int Score
);