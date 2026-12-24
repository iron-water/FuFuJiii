using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Notifications;

public sealed class ReminderException : Exception
{
    public string Code { get; }
    public ReminderException(string code, string? message = null) : base(message ?? code) => Code = code;
}

/// <summary>单次本地提醒。Id 形如 r1（单调不重用）；NotificationId 即序号，创建时确定（宿主用 Android 通知 tag 与监督通知区分）。</summary>
public sealed record ReminderItem(string Id, string Text, long DueAtMs, int NotificationId);

/// <summary>持久化文档（IKeyValueStore 单键 <see cref="ReminderStore.StateKey"/>）。</summary>
public sealed record ReminderDocument(int SchemaVersion, long NextSequence, List<ReminderItem> Items);

/// <summary>
/// 最小定时提醒存储：仅由用户输入 /remind、/reminders、/cancel-reminder 驱动（不作模型工具）。
/// 单键 JSON + 锁内原子 Commit；损坏抛 store_corrupt 且绝不覆盖原值；
/// 墙钟按注入的 <see cref="TimeZoneInfo"/>（默认 Local）解释，拒绝夏令时不存在/歧义时间；
/// DeliverDue 成功才移除并落盘，失败保留原样不写盘，下次重试复用同一 NotificationId。
/// </summary>
public sealed class ReminderStore
{
    public const string PrefsName = "fufujiii_reminders_v1";
    public const string StateKey = "reminders";

    private const int CurrentSchemaVersion = 1;
    private const string CreateUsage = "用法：/remind 2026-12-25 09:30 文字 或 /remind +15m 文字";
    private const string CancelUsage = "用法：/cancel-reminder <id>（例如 /cancel-reminder r1）";
    private const string ListUsage = "用法：/reminders";

    private static readonly Regex DurationPattern = new(
        @"^\+([0-9]{1,5})([mhd])$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] WallFormats = { "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss" };
    private static readonly string[] OffsetFormats = { "yyyy-MM-dd HH:mmzzz", "yyyy-MM-dd HH:mm:sszzz" };

    private readonly IKeyValueStore _store;
    private readonly TimeZoneInfo _timeZone;
    private readonly object _gate = new();

    public ReminderStore(IKeyValueStore store, TimeZoneInfo? timeZone = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    /// <summary>按到期时间升序返回待发送提醒；存储损坏抛 <see cref="ReminderException"/>（store_corrupt）。</summary>
    public IReadOnlyList<ReminderItem> ListAll()
    {
        lock (_gate)
            return ReadLocked().Items.OrderBy(static i => i.DueAtMs).ToList();
    }

    /// <summary>处理用户直接输入的提醒命令；返回是否被识别并消费（识别后 response 恒非空）。存储失败转提示，不抛出。</summary>
    public bool TryHandleCommand(string input, DateTimeOffset now, out string response)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            response = string.Empty;
            return false;
        }

        var (verb, rest) = TakeToken(input.Trim());
        if (string.Equals(verb, "/remind", StringComparison.OrdinalIgnoreCase))
        {
            response = HandleCreate(rest, now);
            return true;
        }
        if (string.Equals(verb, "/reminders", StringComparison.OrdinalIgnoreCase))
        {
            response = HandleList(rest);
            return true;
        }
        if (string.Equals(verb, "/cancel-reminder", StringComparison.OrdinalIgnoreCase))
        {
            response = HandleCancel(rest);
            return true;
        }

        response = string.Empty;
        return false;
    }

    /// <summary>
    /// 派发所有到期（DueAtMs &lt;= now）的提醒，返回成功数。deliver 返回 true → 移除并提交；
    /// 返回 false 或抛异常 → 保留原样且不写盘，下次重试。锁内调用 deliver（并发不重复派发；deliver 不得回调本存储）。
    /// 提交失败抛 storage_error，下次以同一 NotificationId 重派。
    /// </summary>
    public int DeliverDue(DateTimeOffset now, Func<ReminderItem, bool> deliver)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        var nowMs = now.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            var document = ReadLocked();
            var due = document.Items.Where(i => i.DueAtMs <= nowMs).OrderBy(static i => i.DueAtMs).ToList();
            if (due.Count == 0)
                return 0;

            var items = new List<ReminderItem>(document.Items);
            var delivered = 0;
            foreach (var item in due)
            {
                var ok = false;
                try
                {
                    ok = deliver(item);
                }
                catch (Exception)
                {
                    ok = false;
                }
                if (ok && items.Remove(item))
                    delivered++;
            }

            if (delivered > 0)
                CommitLocked(new ReminderDocument(CurrentSchemaVersion, document.NextSequence, items));
            return delivered;
        }
    }

    private string HandleCreate(string rest, DateTimeOffset now)
    {
        if (rest.Length == 0)
            return CreateUsage;
        if (!TryParseRemindSpec(rest, now, out var due, out var text, out var error))
            return error;

        lock (_gate)
        {
            try
            {
                var document = ReadLocked();
                var sequence = document.NextSequence;
                var item = new ReminderItem($"r{sequence}", text, due.ToUnixTimeMilliseconds(), (int)sequence);
                var items = new List<ReminderItem>(document.Items) { item };
                CommitLocked(new ReminderDocument(CurrentSchemaVersion, sequence + 1, items));
                return $"已创建提醒 {item.Id}：{FormatDue(due)} {text}";
            }
            catch (ReminderException ex)
            {
                return DescribeFailure(ex);
            }
        }
    }

    private string HandleList(string rest)
    {
        if (rest.Length > 0)
            return ListUsage;

        lock (_gate)
        {
            try
            {
                var document = ReadLocked();
                if (document.Items.Count == 0)
                    return "当前没有待发送的提醒。";

                var ordered = document.Items.OrderBy(static i => i.DueAtMs).ToList();
                var sb = new StringBuilder();
                sb.Append("待发送提醒（").Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append(" 条）：");
                foreach (var item in ordered)
                {
                    var shown = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(item.DueAtMs), _timeZone);
                    sb.Append('\n')
                        .Append(item.Id)
                        .Append(" · ")
                        .Append(FormatDue(shown))
                        .Append(" · ")
                        .Append(item.Text);
                }
                return sb.ToString();
            }
            catch (ReminderException ex)
            {
                return DescribeFailure(ex);
            }
        }
    }

    private string HandleCancel(string rest)
    {
        var (id, tail) = TakeToken(rest);
        if (id.Length == 0 || tail.Length > 0 || !TryParseSequence(id, out _))
            return CancelUsage;

        lock (_gate)
        {
            try
            {
                var document = ReadLocked();
                var index = document.Items.FindIndex(i => string.Equals(i.Id, id, StringComparison.Ordinal));
                if (index < 0)
                    return $"未找到提醒 {id}（可能已发送或已取消）。";

                var items = new List<ReminderItem>(document.Items);
                items.RemoveAt(index);
                CommitLocked(new ReminderDocument(CurrentSchemaVersion, document.NextSequence, items));
                return $"已取消提醒 {id}。";
            }
            catch (ReminderException ex)
            {
                return DescribeFailure(ex);
            }
        }
    }

    private ReminderDocument ReadLocked()
    {
        if (!_store.ContainsKey(StateKey))
            return new ReminderDocument(CurrentSchemaVersion, 1, []);

        ReminderDocument? document;
        try
        {
            var raw = _store.GetString(StateKey);
            document = raw is null ? null : JsonSerializer.Deserialize<ReminderDocument>(raw, FuFuJiiiJson.Compact);
        }
        catch (JsonException)
        {
            throw Corrupt();
        }
        if (document is null || document.Items is null || document.SchemaVersion != CurrentSchemaVersion || document.NextSequence < 1)
            throw Corrupt();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.Items)
        {
            if (item is null || item.Id is null || !TryParseSequence(item.Id, out var sequence) || sequence >= document.NextSequence)
                throw Corrupt();
            if (!ids.Add(item.Id))
                throw Corrupt();
            if (item.Text is null || NormalizeText(item.Text, out _) is not null)
                throw Corrupt();
            if (item.DueAtMs <= 0 || item.NotificationId != (int)sequence)
                throw Corrupt();
        }
        return document;
    }

    private void CommitLocked(ReminderDocument document)
    {
        var json = JsonSerializer.Serialize(document, FuFuJiiiJson.Compact);
        if (!_store.Commit(new Dictionary<string, object?>(StringComparer.Ordinal) { [StateKey] = json }))
            throw new ReminderException("storage_error", "提醒数据保存失败。");
    }

    private static ReminderException Corrupt() =>
        new("store_corrupt", "提醒数据损坏；保留原数据，未覆盖。");

    private static string DescribeFailure(ReminderException ex) => ex.Code switch
    {
        "store_corrupt" => "提醒数据损坏：已保留原数据未覆盖，请先检查或备份后再试。",
        "storage_error" => "提醒保存失败，请稍后重试。",
        _ => ex.Message,
    };

    private static (string Token, string Remainder) TakeToken(string input)
    {
        var text = input.TrimStart();
        var index = 0;
        while (index < text.Length && !char.IsWhiteSpace(text[index]))
            index++;
        return (text[..index], text[index..].Trim());
    }

    private bool TryParseRemindSpec(
        string rest, DateTimeOffset now, out DateTimeOffset due, out string text, out string error)
    {
        due = default;
        text = string.Empty;
        error = string.Empty;

        var (first, afterFirst) = TakeToken(rest);
        if (first.Length == 0)
        {
            error = CreateUsage;
            return false;
        }

        string rawText;
        if (first.StartsWith('+'))
        {
            if (!TryParseDuration(first, now, out due, out error))
                return false;
            rawText = afterFirst;
        }
        else
        {
            string whenText;
            if (first.Length > 11 && first[10] == 'T')
            {
                whenText = first[..10] + " " + first[11..];
                rawText = afterFirst;
            }
            else
            {
                var (timeToken, afterTime) = TakeToken(afterFirst);
                if (timeToken.Length == 0)
                {
                    error = "缺少具体时间：请在日期后写 HH:mm（例如 /remind 2026-12-25 09:30 文字）。";
                    return false;
                }
                whenText = first + " " + timeToken;
                rawText = afterTime;
            }
            if (!TryParseWhen(whenText, now, out due, out error))
                return false;
        }

        var textError = NormalizeText(rawText, out text);
        if (textError is not null)
        {
            error = textError;
            return false;
        }
        return true;
    }

    private static bool TryParseDuration(string token, DateTimeOffset now, out DateTimeOffset due, out string error)
    {
        due = default;
        error = string.Empty;
        var match = DurationPattern.Match(token);
        if (!match.Success)
        {
            error = $"无法识别提醒时长：{token}。请使用 +15m、+2h 或 +1d。";
            return false;
        }

        var value = int.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        var span = match.Groups[2].Value switch
        {
            "m" => TimeSpan.FromMinutes(value),
            "h" => TimeSpan.FromHours(value),
            _ => TimeSpan.FromDays(value),
        };
        if (span <= TimeSpan.Zero)
        {
            error = "提醒时长必须大于 0。";
            return false;
        }

        due = now.Add(span);
        return true;
    }

    private bool TryParseWhen(string whenText, DateTimeOffset now, out DateTimeOffset due, out string error)
    {
        due = default;
        error = string.Empty;

        // 显式偏移（含 Z）＝固定时刻，不经时区/夏令时；否则按注入时区的墙钟解释。
        var withOffset = whenText.EndsWith('Z') ? whenText[..^1] + "+00:00" : whenText;
        if (DateTimeOffset.TryParseExact(withOffset, OffsetFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            due = exact;
        }
        else if (DateTime.TryParseExact(whenText, WallFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
        {
            if (_timeZone.IsInvalidTime(wall))
            {
                error = "该时间在本地时区不存在（夏令时跳变），请换一个时间。";
                return false;
            }
            if (_timeZone.IsAmbiguousTime(wall))
            {
                error = "该时间在本地时区有歧义（夏令时回拨），请指定偏移（如 09:30+08:00）。";
                return false;
            }
            due = new DateTimeOffset(wall, _timeZone.GetUtcOffset(wall));
        }
        else
        {
            error = $"无法识别提醒时间：{whenText}。请使用 2026-12-25 09:30、2026-12-25T09:30+08:00 或 +15m（单位 m/h/d）。";
            return false;
        }

        if (due <= now)
        {
            error = "提醒时间必须在未来。";
            due = default;
            return false;
        }
        return true;
    }

    private static string? NormalizeText(string raw, out string text)
    {
        text = raw.Trim();
        if (text.Length == 0)
            return "缺少提醒内容。" + CreateUsage;
        if (!FuFuJiiiText.IsValidUnicode(text))
            return "提醒内容包含无效字符。";
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsControl(text[i]))
                return "提醒内容不能包含换行或控制字符。";
        }
        return null;
    }

    private static bool TryParseSequence(string? id, out long sequence)
    {
        sequence = 0;
        if (id is null || id.Length < 2 || id[0] != 'r' || id[1] < '1' || id[1] > '9')
            return false;
        for (var i = 2; i < id.Length; i++)
        {
            if (id[i] < '0' || id[i] > '9')
                return false;
        }
        return long.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
    }

    private static string FormatDue(DateTimeOffset due)
    {
        var pattern = due.Second == 0 ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd HH:mm:ss";
        return due.ToString(pattern, CultureInfo.InvariantCulture) + due.ToString("zzz", CultureInfo.InvariantCulture);
    }
}
