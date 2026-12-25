namespace SentinelRecorder.Data;

public static class RecordingStatus
{
    public const string Recording = "Recording";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
}

public sealed record RecordingEntry(
    long Id,
    string FilePath,
    int Fps,
    DateTime StartedUtc,
    DateTime? EndedUtc,
    string Status);

public interface IRecordingDao
{
    /// <summary>Creates the database file and schema if they do not exist.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Inserts a new recording with status "Recording" and returns its id.</summary>
    Task<long> InsertAsync(string filePath, int fps, DateTime startedUtc, CancellationToken cancellationToken = default);

    /// <summary>Marks a recording as finished. Returns false if no row has that id.</summary>
    Task<bool> CompleteAsync(long id, DateTime endedUtc, string status, CancellationToken cancellationToken = default);

    /// <summary>Returns the most recent recordings, newest first.</summary>
    Task<IReadOnlyList<RecordingEntry>> GetRecentAsync(int limit, CancellationToken cancellationToken = default);
}
