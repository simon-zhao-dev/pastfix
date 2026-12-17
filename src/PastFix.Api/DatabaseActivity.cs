using System.Security.Cryptography;
using System.Text;
using Npgsql;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>
/// Every database call the API makes goes through here, so it knows when it last reached the database (Neon suspends
/// its compute after 5 idle minutes, and each wake costs compute time, plan 6.7). From that it decides whether a
/// finished answer's row is written straight through (the database was touched in the last 4 minutes, so it is still
/// awake) or waits for the next flush; it counts wakes, and it runs the weekly touch. Health, search and lookups never
/// come here.
/// </summary>
public sealed class DatabaseActivity(
    NpgsqlDataSource dataSource, IConfiguration config, TimeProvider time, ILogger<DatabaseActivity> logger,
    IHostApplicationLifetime? lifetime = null)
{
    /// <summary>Touched more recently than this, the database is taken to be awake: well inside Neon's 5 idle minutes.</summary>
    public static readonly TimeSpan AwakeWindow = TimeSpan.FromMinutes(4);

    /// <summary>A call after this long without one wakes the database: Neon's idle timeout.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The weekly touch: with no call for this long, startup runs one select 1 (Neon's inactivity rule, plan 6.7).</summary>
    public static readonly TimeSpan WeeklyTouchAfter = TimeSpan.FromDays(7);

    private readonly Lock _lock = new();
    private DateTimeOffset? _lastTouch;
    private int _wakes;
    private DateOnly _wakesDay;
    private int _wakesOnDay;
    private readonly bool _privilegedAllowed = config.GetValue<bool>(KnowledgeBaseStartup.AllowPrivilegedLoginSetting);
    private volatile bool _loginChecked;
    private volatile bool _loginRecorded;
    private volatile bool _paused;

    /// <summary>The last time a call reached the database (an error from the server counts: it was awake to send it).</summary>
    public DateTimeOffset? LastTouch
    {
        get
        {
            lock (_lock)
            {
                return _lastTouch;
            }
        }
    }

    /// <summary>Calls that found the database idle for over <see cref="IdleTimeout"/>, since this process started (see <see cref="WakesToday"/>).</summary>
    public int Wakes => Volatile.Read(ref _wakes);

    /// <summary>
    /// Wakes counted today (UTC), including those an earlier process recorded in the state file: the admin page's figure.
    /// </summary>
    public int WakesToday
    {
        get
        {
            lock (_lock)
            {
                return _wakesDay == Today() ? _wakesOnDay : 0;
            }
        }
    }

    /// <summary>The day's wake count for the state file; null before the first wake.</summary>
    public DayCount? WakesRecord
    {
        get
        {
            lock (_lock)
            {
                return _wakesOnDay > 0 ? new DayCount(_wakesDay, _wakesOnDay) : null;
            }
        }
    }

    public bool IsAwake => LastTouch is { } last && time.GetUtcNow() - last < AwakeWindow;

    /// <summary>
    /// Startup needed the database and couldn't reach it: answers are paused (<c>database-paused</c>) until the ledger's
    /// recovery reaches it (<see cref="UsageLedger.TryRecoverAsync"/>). Search keeps working from the snapshot.
    /// </summary>
    public bool Paused => _paused;

    public bool NeedsWeeklyTouch => LastTouch is not { } last || time.GetUtcNow() - last >= WeeklyTouchAfter;

    /// <summary>This process's login, as the state file records it once the check has passed.</summary>
    public string Login { get; } = Fingerprint(dataSource.ConnectionString);

    /// <summary>
    /// Whether startup may serve without checking the login: checked in this process, or recorded as checked in the
    /// state file (or the opt-in for tests). The first database call of every process still checks it, on the connection
    /// it opens anyway, so a recorded check only saves waking the database at startup.
    /// </summary>
    public bool LoginChecked => _loginChecked || _loginRecorded || _privilegedAllowed;

    /// <summary>
    /// The login a state file records as checked, or null: <see cref="Login"/> once the check has passed, so the next
    /// start with the same login needn't wake the database to check it again.
    /// </summary>
    public string? CheckedLogin => _loginChecked || _loginRecorded ? Login : null;

    /// <summary>A hash of the login's user, host, port and database. Never the password.</summary>
    public static string Fingerprint(string connectionString)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        var text = $"{b.Username}@{b.Host}:{b.Port}/{b.Database}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    /// <summary>
    /// Checks the login now, if neither this process nor the state file has: before serving, so a privileged login is
    /// refused at startup even when the knowledge base comes from the snapshot.
    /// </summary>
    public Task EnsureLoginCheckedAsync(CancellationToken cancellationToken = default) =>
        LoginChecked ? Task.CompletedTask : RunAsync((_, _) => Task.CompletedTask, cancellationToken);

    /// <summary>
    /// The last touch, the checked login and today's wakes that the state file remembers from an earlier process. Wakes
    /// from another day are left behind; this process's own wakes are added to today's.
    /// </summary>
    public void Restore(DateTimeOffset? lastTouch, string? checkedLogin = null, DayCount? wakes = null)
    {
        if (checkedLogin is not null && string.Equals(checkedLogin, Login, StringComparison.Ordinal))
        {
            _loginRecorded = true;
        }

        lock (_lock)
        {
            if (lastTouch > _lastTouch || _lastTouch is null)
            {
                _lastTouch = lastTouch;
            }

            var today = Today();
            if (wakes is { } recorded && recorded.Day == today)
            {
                if (_wakesDay != today)
                {
                    (_wakesDay, _wakesOnDay) = (today, 0);
                }

                _wakesOnDay += recorded.Count;
            }
        }
    }

    /// <summary>
    /// Whether an error means "the database can't be reached right now" (search goes on from the snapshot, answers
    /// pause, plan 6.5) rather than a setup mistake that must stop startup. No answer from the server at all (refused,
    /// unknown host, timed out) counts, and so do the errors Neon sends when its compute is suspended or over a limit:
    /// SQLSTATE class 08 (connection exception), class 53 (insufficient resources), 57P01 to 57P03 (shutting down,
    /// can't connect now) and XX000 (Neon's "exceeded the compute time quota" and "endpoint is disabled"). A missing
    /// database, a bad password, missing tables or privileges stay fatal.
    /// </summary>
    public static bool IsUnreachable(Exception ex) => ex switch
    {
        PostgresException pg => pg.SqlState.StartsWith("08", StringComparison.Ordinal)
                                || pg.SqlState.StartsWith("53", StringComparison.Ordinal)
                                || pg.SqlState is "57P01" or "57P02" or "57P03" or "XX000",
        NpgsqlException or TimeoutException => true,
        _ => false
    };

    public void Pause() => _paused = true;

    public void Resume() => _paused = false;

    /// <summary>
    /// Runs <paramref name="work"/> against the database and records the touch. The first call of the process checks
    /// that the login is not privileged (row-level security would not apply), unless that was explicitly allowed.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<NpgsqlDataSource, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_loginChecked && !_privilegedAllowed)
            {
                await RequireUnprivilegedLoginAsync(cancellationToken);
                _loginChecked = true;
            }

            var result = await work(dataSource, cancellationToken);
            Touched();
            return result;
        }
        catch (PostgresException ex) when (!IsUnreachable(ex))
        {
            // The server answered, so it is awake, even though the call failed. A refusal for a limit or a suspended
            // compute (IsUnreachable) is not a touch: nothing ran, and it must not count as a wake.
            Touched();
            throw;
        }
    }

    public Task RunAsync(Func<NpgsqlDataSource, CancellationToken, Task> work, CancellationToken cancellationToken = default) =>
        RunAsync(async (source, ct) =>
        {
            await work(source, ct);
            return true;
        }, cancellationToken);

    /// <summary>One select 1, so the database counts as active (the weekly touch, and the check after a pause).</summary>
    public Task TouchAsync(CancellationToken cancellationToken = default) =>
        RunAsync(async (source, ct) =>
        {
            await using var command = source.CreateCommand("select 1");
            await command.ExecuteScalarAsync(ct);
        }, cancellationToken);

    private void Touched()
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_lastTouch is not { } last || now - last > IdleTimeout)
            {
                _wakes++;
                var today = DateOnly.FromDateTime(now.UtcDateTime);
                if (_wakesDay != today)
                {
                    (_wakesDay, _wakesOnDay) = (today, 0);
                }

                _wakesOnDay++;
                logger.LogInformation("Database call after {Idle} idle: counted as wake {Wakes}.",
                    _lastTouch is { } l ? (now - l).ToString(@"d\.hh\:mm\:ss") : "an unknown time", _wakes);
            }

            _lastTouch = now;
        }
    }

    private DateOnly Today() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    /// <summary>
    /// Row-level security does not apply to a superuser, a BYPASSRLS role or a table's owner, so serving as one would
    /// silently turn client isolation off in the database. One wrong connection string is all it takes.
    /// </summary>
    private async Task RequireUnprivilegedLoginAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            select r.rolsuper or r.rolbypassrls,
                   exists (select from pg_tables t where t.schemaname = 'public' and t.tableowner = current_user)
            from pg_roles r where r.rolname = current_user
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken) && (reader.GetBoolean(0) || reader.GetBoolean(1)))
        {
            var username = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Username;
            var ex = new PrivilegedLoginException(
                $"ConnectionStrings:{Database.ConnectionStringName} connects as '{username}', which is a superuser, bypasses row-level "
                + "security or owns the PastFix tables, so client isolation in the database would not apply. Serve as the app login "
                + $"(pastfix_api) and keep the owner in ConnectionStrings:{Database.OwnerConnectionStringName}.");

            // Found after startup (at a flush or write-through): nothing may keep running as this login.
            logger.LogCritical("{Message} Stopping the app.", ex.Message);
            lifetime?.StopApplication();
            throw ex;
        }
    }
}

/// <summary>
/// The API's database login would bypass row-level security. Never caught by the retry and flush paths: startup fails,
/// and found later, the app stops.
/// </summary>
public sealed class PrivilegedLoginException(string message) : Exception(message);
