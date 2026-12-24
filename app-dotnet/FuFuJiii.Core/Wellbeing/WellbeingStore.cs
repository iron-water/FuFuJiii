using System.Text.Json;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Wellbeing;

public sealed class WellbeingException : Exception
{
    public string Code { get; }
    public WellbeingException(string code, string? message = null) : base(message ?? code) => Code = code;
}

public sealed record AppRestriction(
    string PackageName,
    int DailyTimerMinutes,
    bool BlockShorts,
    bool BlockInternet,
    bool Enabled)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["packageName"] = PackageName,
        ["dailyTimerMinutes"] = DailyTimerMinutes,
        ["blockShorts"] = BlockShorts,
        ["blockInternet"] = BlockInternet,
        ["enabled"] = Enabled,
    };
}

public sealed record FocusSession(
    string Id,
    string Label,
    long StartedAtMs,
    long EndsAtMs,
    IReadOnlyList<string> BlockedPackages,
    bool Active)
{
    public long RemainingMs(long nowMs) => Active ? Math.Max(0L, EndsAtMs - nowMs) : 0L;

    public Dictionary<string, object?> ToMap(long nowMs) => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["label"] = Label,
        ["startedAtMs"] = StartedAtMs,
        ["endsAtMs"] = EndsAtMs,
        ["remainingMs"] = RemainingMs(nowMs),
        ["blockedPackages"] = BlockedPackages,
        ["active"] = Active && nowMs < EndsAtMs,
    };
}

public sealed record BedtimeSchedule(
    bool Enabled,
    int StartMinuteOfDay,
    int EndMinuteOfDay,
    bool EnableDnd)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["enabled"] = Enabled,
        ["startMinuteOfDay"] = StartMinuteOfDay,
        ["endMinuteOfDay"] = EndMinuteOfDay,
        ["enableDnd"] = EnableDnd,
    };
}

public sealed record WellbeingSnapshot(
    IReadOnlyList<AppRestriction> Restrictions,
    FocusSession? ActiveFocusSession,
    BedtimeSchedule Bedtime,
    IReadOnlyList<string> ExcludedPackages);

public sealed class WellbeingStore
{
    public const string PrefsName = "fufujiii_wellbeing_v1";
    private const string KeyRestrictions = "restrictions";
    private const string KeyFocus = "focus_session";
    private const string KeyBedtime = "bedtime";
    private const string KeyExcluded = "excluded_packages";
    private const int MaxRestrictions = 200;

    private readonly IKeyValueStore _store;
    private readonly Func<long> _clock;
    private readonly object _gate = new();

    public WellbeingStore(IKeyValueStore store, Func<long>? clock = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public WellbeingSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var now = _clock();
            var focus = ReadObject<FocusSession>(KeyFocus);
            if (focus is not null && focus.Active && now >= focus.EndsAtMs)
            {
                focus = focus with { Active = false };
                CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [KeyFocus] = JsonSerializer.Serialize(focus, FuFuJiiiJson.Compact),
                });
            }

            var bedtime = ReadObject<BedtimeSchedule>(KeyBedtime)
                ?? new BedtimeSchedule(false, 23 * 60, 7 * 60, false);
            return new WellbeingSnapshot(
                ReadList<AppRestriction>(KeyRestrictions),
                focus is { Active: true } ? focus : null,
                bedtime,
                ReadList<string>(KeyExcluded));
        }
    }

    public AppRestriction UpsertRestriction(AppRestriction restriction)
    {
        if (!FuFuJiiiText.IsPackageName(restriction.PackageName))
            throw new WellbeingException("invalid_package", "包名格式无效。");
        if (restriction.DailyTimerMinutes is < 0 or > 1440)
            throw new WellbeingException("invalid_timer", "每日限额必须在 0..1440 分钟之间。");

        lock (_gate)
        {
            var list = ReadList<AppRestriction>(KeyRestrictions);
            var idx = list.FindIndex(r => string.Equals(r.PackageName, restriction.PackageName, StringComparison.Ordinal));
            if (idx >= 0)
                list[idx] = restriction;
            else
            {
                if (list.Count >= MaxRestrictions)
                    throw new WellbeingException("limit_reached", "应用限制数量已达上限。");
                list.Add(restriction);
            }
            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyRestrictions] = JsonSerializer.Serialize(list, FuFuJiiiJson.Compact),
            });
            return restriction;
        }
    }

    public bool RemoveRestriction(string packageName)
    {
        lock (_gate)
        {
            var list = ReadList<AppRestriction>(KeyRestrictions);
            var removed = list.RemoveAll(r => string.Equals(r.PackageName, packageName, StringComparison.Ordinal)) > 0;
            if (removed)
            {
                CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [KeyRestrictions] = JsonSerializer.Serialize(list, FuFuJiiiJson.Compact),
                });
            }
            return removed;
        }
    }

    public FocusSession StartFocusSession(string label, int durationMinutes, IReadOnlyList<string> blockedPackages)
    {
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? "专注时段" : label.Trim();
        if (cleanLabel.Length > 80)
            cleanLabel = cleanLabel[..80];
        if (durationMinutes is < 1 or > 480)
            throw new WellbeingException("invalid_duration", "专注时长必须在 1..480 分钟之间。");
        if (blockedPackages.Any(static p => !FuFuJiiiText.IsPackageName(p)))
            throw new WellbeingException("invalid_package", "屏蔽应用列表中存在非法包名。");

        lock (_gate)
        {
            var now = _clock();
            var session = new FocusSession(
                Guid.NewGuid().ToString(),
                cleanLabel,
                now,
                now + durationMinutes * 60_000L,
                blockedPackages.Distinct(StringComparer.Ordinal).ToList(),
                Active: true);
            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyFocus] = JsonSerializer.Serialize(session, FuFuJiiiJson.Compact),
            });
            return session;
        }
    }

    public FocusSession? StopFocusSession()
    {
        lock (_gate)
        {
            var current = ReadObject<FocusSession>(KeyFocus);
            if (current is null)
                return null;
            var stopped = current with { Active = false };
            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyFocus] = JsonSerializer.Serialize(stopped, FuFuJiiiJson.Compact),
            });
            return stopped;
        }
    }

    public BedtimeSchedule SaveBedtime(BedtimeSchedule schedule)
    {
        if (schedule.StartMinuteOfDay is < 0 or >= 1440 || schedule.EndMinuteOfDay is < 0 or >= 1440)
            throw new WellbeingException("invalid_bedtime", "就寝时间必须在 0..1439 分钟内。");
        lock (_gate)
        {
            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyBedtime] = JsonSerializer.Serialize(schedule, FuFuJiiiJson.Compact),
            });
            return schedule;
        }
    }

    private List<T> ReadList<T>(string key)
    {
        var raw = _store.GetString(key);
        if (string.IsNullOrWhiteSpace(raw))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<T>>(raw, FuFuJiiiJson.Compact) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private T? ReadObject<T>(string key)
    {
        var raw = _store.GetString(key);
        if (string.IsNullOrWhiteSpace(raw))
            return default;
        try
        {
            return JsonSerializer.Deserialize<T>(raw, FuFuJiiiJson.Compact);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private void CommitLocked(Dictionary<string, object?> updates)
    {
        if (!_store.Commit(updates))
            throw new WellbeingException("storage_error", "专注与限制数据保存失败。");
    }
}

/// <summary>
/// Atomic staged backup &amp; rollback coordinator for SQLite / local state files.
/// Never overwrites the live database unless the staged file passes header &amp; validator checks.
/// </summary>
public static class DatabaseBackupCoordinator
{
    private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();
    public const long MaxDatabaseBytes = 64L * 1024 * 1024;

    public static void ExportBackup(string liveDbPath, string destinationPath)
    {
        if (!File.Exists(liveDbPath))
            throw new WellbeingException("db_missing", "主数据库不存在。");
        ValidateSqliteFile(liveDbPath);
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var staging = destinationPath + ".tmp";
        try
        {
            File.Copy(liveDbPath, staging, overwrite: true);
            File.Move(staging, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }

    public static void RestoreBackup(string backupPath, string liveDbPath, Func<string, bool>? integrityCheck = null)
    {
        if (!File.Exists(backupPath))
            throw new WellbeingException("backup_missing", "备份文件不存在。");
        ValidateSqliteFile(backupPath);
        if (integrityCheck is not null && !integrityCheck(backupPath))
            throw new WellbeingException("backup_corrupt", "备份文件完整性校验未通过。");

        var dir = Path.GetDirectoryName(liveDbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var staging = liveDbPath + ".restore-staging";
        var rollback = liveDbPath + ".rollback";
        var hadLive = File.Exists(liveDbPath);
        try
        {
            File.Copy(backupPath, staging, overwrite: true);
            if (hadLive)
                File.Copy(liveDbPath, rollback, overwrite: true);
            File.Move(staging, liveDbPath, overwrite: true);
            if (integrityCheck is not null && !integrityCheck(liveDbPath))
                throw new WellbeingException("restore_verification_failed", "恢复后的数据库校验失败，已回滚。");
        }
        catch
        {
            if (hadLive && File.Exists(rollback))
                File.Move(rollback, liveDbPath, overwrite: true);
            throw;
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
            if (File.Exists(rollback)) File.Delete(rollback);
        }
    }

    public static void ValidateSqliteFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 100 || info.Length > MaxDatabaseBytes)
            throw new WellbeingException("invalid_sqlite", "SQLite 文件大小非法。");
        Span<byte> header = stackalloc byte[16];
        using var stream = File.OpenRead(path);
        if (stream.Read(header) != 16 || !header.SequenceEqual(SqliteHeader))
            throw new WellbeingException("invalid_sqlite", "不是合法的 SQLite 3 文件。");
    }
}
