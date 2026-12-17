using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>Today's (UTC) soft quota totals: CPU milliseconds and bytes sent.</summary>
public sealed record QuotaTotals(long CpuMs, long BytesOut)
{
    public static readonly QuotaTotals Zero = new(0, 0);
}

/// <summary>
/// What the API keeps under /home between restarts (plan 4.6), so the daily cap and the counters survive a restart
/// without waking the database. Counts only: no question, answer, visitor address or key.
/// </summary>
/// <param name="Day">The UTC day <paramref name="ModelCostUsd"/>, <paramref name="Quota"/> and <paramref name="Rejections"/> are for.</param>
/// <param name="Pending">Finished answers' rows not yet written to the database. Kept across a new day until flushed.</param>
/// <param name="LastDatabaseTouch">The last time the API reached the database, for the write-through and the weekly touch.</param>
/// <param name="CheckedLogin">
/// A fingerprint (a hash of user, host, port and database; never the password) of the login last checked to be
/// unprivileged. A start with any other login checks it again before serving, even from the snapshot.
/// </param>
/// <param name="LastFlush">The last flush (or recovery check) that could wake the database: flushes are 30 minutes apart.</param>
/// <param name="UnflushedSince">When the oldest quota or rejection change not yet in the database was made; null when none.</param>
/// <param name="EarlierDays">Earlier UTC days' quota and rejection totals not yet flushed (after a restart past midnight).</param>
/// <param name="NeonWakes">The database wakes counted on one UTC day, across restarts (the admin page's figure).</param>
public sealed record DemoState(
    int Format,
    DateOnly Day,
    decimal ModelCostUsd,
    QuotaTotals Quota,
    IReadOnlyDictionary<string, int> Rejections,
    IReadOnlyList<AnswerUsageRecord> Pending,
    DateTimeOffset? LastDatabaseTouch,
    string? CheckedLogin = null,
    DateTimeOffset? LastFlush = null,
    DateTimeOffset? UnflushedSince = null,
    IReadOnlyList<DayCounters>? EarlierDays = null,
    DayCount? NeonWakes = null)
{
    public const int CurrentFormat = 1;
}

/// <summary>One earlier UTC day's quota and rejection totals, kept in the state file until they are flushed.</summary>
public sealed record DayCounters(DateOnly Day, QuotaTotals Quota, IReadOnlyDictionary<string, int> Rejections);

/// <summary>A count for one UTC day.</summary>
public sealed record DayCount(DateOnly Day, int Count);

/// <summary>
/// Reads and writes state.json. One writer (the <see cref="UsageLedger"/>, behind a semaphore), and no file locks,
/// which don't work on App Service's /home share. A write is atomic enough on a network share: the new content goes to
/// state.json.tmp and is flushed to disk, the current file becomes state.json.prev, and the .tmp file is moved into
/// place. A read takes the first of state.json and state.json.prev whose SHA-256 matches its content.
/// </summary>
public static class StateFile
{
    public const string FileName = "state.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>The state, or null when neither copy is there or neither passes its hash and format checks.</summary>
    public static async Task<DemoState?> ReadAsync(string dir)
    {
        foreach (var name in new[] { FileName, FileName + ".prev" })
        {
            if (await TryReadAsync(Path.Combine(dir, name)) is { } state)
            {
                return state;
            }
        }

        return null;
    }

    /// <summary>Whether either copy exists, readable or not: a missing file is normal, two bad ones are worth a warning.</summary>
    public static bool Exists(string dir) =>
        File.Exists(Path.Combine(dir, FileName)) || File.Exists(Path.Combine(dir, FileName + ".prev"));

    public static async Task WriteAsync(string dir, DemoState state)
    {
        var json = JsonSerializer.SerializeToNode(state, Options)!.AsObject();
        json["sha256"] = Hash(json);
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString(Options));

        var path = Path.Combine(dir, FileName);
        var tmp = path + ".tmp";
        await using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await file.WriteAsync(bytes);
            file.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            File.Move(path, path + ".prev", overwrite: true);
        }

        File.Move(tmp, path, overwrite: true);
    }

    private static async Task<DemoState?> TryReadAsync(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            if (JsonNode.Parse(await File.ReadAllTextAsync(path)) is not JsonObject json
                || json["sha256"]?.GetValue<string>() is not { } stored)
            {
                return null;
            }

            json.Remove("sha256");
            if (!string.Equals(Hash(json), stored, StringComparison.Ordinal))
            {
                return null;
            }

            var state = json.Deserialize<DemoState>(Options);
            return state is { Format: DemoState.CurrentFormat, Quota: not null, Rejections: not null, Pending: not null } ? state : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                                       or FormatException)
        {
            return null;
        }
    }

    // Over the compact JSON of everything but the hash, so whitespace in the file doesn't matter and nothing else can change.
    private static string Hash(JsonObject json) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json.ToJsonString(Options))));
}

/// <summary>
/// Where the state file and the knowledge snapshots live: <c>State:Path</c> (Bicep sets /home/pastfix on App Service).
/// Without it (local runs, tests), a new temporary directory for this host, removed when the host stops, so nothing
/// is carried from one run to the next.
/// </summary>
public sealed class StateDirectory
{
    public const string PathSetting = "State:Path";

    private StateDirectory(string path, bool temporary)
    {
        Path = path;
        Temporary = temporary;
    }

    public string Path { get; }

    /// <summary>True for the per-host temporary directory, which is deleted at shutdown.</summary>
    public bool Temporary { get; }

    public string StateFilePath => System.IO.Path.Combine(Path, StateFile.FileName);

    public string SnapshotPath(Guid loadId) => System.IO.Path.Combine(Path, KnowledgeSnapshot.FileName(loadId));

    public static StateDirectory From(IConfiguration config)
    {
        var configured = config[PathSetting];
        var temporary = string.IsNullOrWhiteSpace(configured);
        var path = temporary
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pastfix-state-{Environment.ProcessId}-{Guid.NewGuid():N}")
            : System.IO.Path.GetFullPath(configured!);
        Directory.CreateDirectory(path);
        return new StateDirectory(path, temporary);
    }

    /// <summary>The snapshot files in the directory, newest first.</summary>
    public IReadOnlyList<(Guid LoadId, string Path)> Snapshots() =>
        Directory.EnumerateFiles(Path, "snapshot-*.bin")
            .Select(p => (Id: KnowledgeSnapshot.LoadIdOf(p), Path: p))
            .Where(s => s.Id is not null)
            .OrderByDescending(s => File.GetLastWriteTimeUtc(s.Path))
            .Select(s => (s.Id!.Value, s.Path))
            .ToList();
}
