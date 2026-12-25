using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SentinelRecorder.Data;

public sealed class SqliteRecordingDao : IRecordingDao
{
    private readonly string databasePath;
    private readonly string connectionString;

    public SqliteRecordingDao(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("A database path is required.", nameof(databasePath));

        this.databasePath = databasePath;
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    public static string DefaultDatabasePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SentinelRecorder",
        "recordings.db");

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        await using var connection = await OpenAsync(cancellationToken);

        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS recordings (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                file_path   TEXT    NOT NULL,
                fps         INTEGER NOT NULL,
                started_utc TEXT    NOT NULL,
                ended_utc   TEXT    NULL,
                status      TEXT    NOT NULL
            )
            """, cancellationToken);

        await ExecuteAsync(connection,
            "CREATE INDEX IF NOT EXISTS ix_recordings_started_utc ON recordings(started_utc)",
            cancellationToken);
    }

    public async Task<long> InsertAsync(string filePath, int fps, DateTime startedUtc, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("A file path is required.", nameof(filePath));
        if (fps <= 0)
            throw new ArgumentOutOfRangeException(nameof(fps), "FPS must be positive.");

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO recordings (file_path, fps, started_utc, status)
            VALUES ($filePath, $fps, $startedUtc, $status)
            RETURNING id
            """;
        command.Parameters.AddWithValue("$filePath", filePath);
        command.Parameters.AddWithValue("$fps", fps);
        command.Parameters.AddWithValue("$startedUtc", ToDbText(startedUtc));
        command.Parameters.AddWithValue("$status", RecordingStatus.Recording);

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    public async Task<bool> CompleteAsync(long id, DateTime endedUtc, string status, CancellationToken cancellationToken = default)
    {
        if (status is not (RecordingStatus.Completed or RecordingStatus.Failed))
            throw new ArgumentException($"Unsupported final status '{status}'.", nameof(status));

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE recordings SET ended_utc = $endedUtc, status = $status WHERE id = $id";
        command.Parameters.AddWithValue("$endedUtc", ToDbText(endedUtc));
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$id", id);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<RecordingEntry>> GetRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, file_path, fps, started_utc, ended_utc, status
            FROM recordings
            ORDER BY id DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", limit);

        var results = new List<RecordingEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new RecordingEntry(
                Id: reader.GetInt64(0),
                FilePath: reader.GetString(1),
                Fps: reader.GetInt32(2),
                StartedUtc: FromDbText(reader.GetString(3)),
                EndedUtc: reader.IsDBNull(4) ? null : FromDbText(reader.GetString(4)),
                Status: reader.GetString(5)));
        }
        return results;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Stored as ISO 8601 UTC ("o" format) so values sort correctly as text.
    private static string ToDbText(DateTime value) =>
        value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

    private static DateTime FromDbText(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
