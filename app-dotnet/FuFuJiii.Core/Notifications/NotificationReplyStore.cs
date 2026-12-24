using System.Text.Json;
using FuFuJiii.Core.Storage;
using FuFuJiii.Core.Supervision;

namespace FuFuJiii.Core.Notifications;

public sealed class NotificationReplyException : Exception
{
    public string Code { get; }
    public NotificationReplyException(string code, string? message = null) : base(message ?? code) => Code = code;
}

public sealed record NotificationReplyItem(
    string Id,
    string PublicationId,
    string RuleId,
    string RuleTitle,
    string Text,
    long ReceivedAtMs,
    bool Reviewed,
    long? ReviewedAtMs)
{
    /// <summary>Local-only map containing message text; NEVER expose text to model facts.</summary>
    public Dictionary<string, object?> ToLocalMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["publicationId"] = PublicationId,
        ["ruleId"] = RuleId,
        ["ruleTitle"] = RuleTitle,
        ["text"] = Text,
        ["receivedAtMs"] = ReceivedAtMs,
        ["reviewed"] = Reviewed,
        ["reviewedAtMs"] = ReviewedAtMs,
    };

    /// <summary>Metadata-only projection safe to return to an agent/model.</summary>
    public Dictionary<string, object?> ToMetadataMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["ruleId"] = RuleId,
        ["receivedAtMs"] = ReceivedAtMs,
        ["reviewed"] = Reviewed,
        ["reviewedAtMs"] = ReviewedAtMs,
    };
}

public sealed record NotificationReplySummary(
    int TotalCount,
    int UnreviewedCount,
    int ReviewedCount,
    long? LatestReceivedAtMs,
    IReadOnlyList<string> UnreviewedIds)
{
    /// <summary>Strictly counts and IDs only — never notification reply text.</summary>
    public Dictionary<string, object?> ToModelFacts() => new(StringComparer.Ordinal)
    {
        ["totalCount"] = TotalCount,
        ["unreviewedCount"] = UnreviewedCount,
        ["reviewedCount"] = ReviewedCount,
        ["latestReceivedAtMs"] = LatestReceivedAtMs,
        ["unreviewedIds"] = UnreviewedIds,
    };
}

public sealed class NotificationReplyStore
{
    public const string PrefsName = "fufujiii_notification_replies_v1";
    public const int MaxItems = 50;
    private const string KeyItems = "items";

    private readonly IKeyValueStore _store;
    private readonly Func<long> _clock;
    private readonly object _gate = new();

    public NotificationReplyStore(IKeyValueStore store, Func<long>? clock = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public IReadOnlyList<NotificationReplyItem> ListAll()
    {
        lock (_gate)
            return ReadItemsLocked();
    }

    public NotificationReplySummary GetSummary()
    {
        lock (_gate)
        {
            var items = ReadItemsLocked();
            var unreviewed = items.Where(static i => !i.Reviewed).ToList();
            long? latest = items.Count == 0 ? null : items.Max(static i => i.ReceivedAtMs);
            return new NotificationReplySummary(
                items.Count,
                unreviewed.Count,
                items.Count - unreviewed.Count,
                latest,
                unreviewed.Select(static i => i.Id).ToList());
        }
    }

    public NotificationReplyItem RecordReply(
        string publicationId,
        string ruleId,
        string ruleTitle,
        string rawText,
        long? receivedAtMs = null)
    {
        if (string.IsNullOrWhiteSpace(publicationId) || publicationId.Length > 80)
            throw new NotificationReplyException("invalid_publication", "publicationId 无效。");
        if (string.IsNullOrWhiteSpace(ruleId) || ruleId.Length > 80)
            throw new NotificationReplyException("invalid_rule", "ruleId 无效。");
        var text = N9NotificationPolicy.SanitizeReplyText(rawText)
            ?? throw new NotificationReplyException("invalid_reply_text", "回复内容无效或超长。");
        var safeTitle = (ruleTitle ?? string.Empty).Trim();
        if (safeTitle.Length > 120)
            safeTitle = safeTitle[..120];

        lock (_gate)
        {
            var items = ReadItemsLocked();
            var existing = items.FirstOrDefault(i => string.Equals(i.PublicationId, publicationId, StringComparison.Ordinal));
            if (existing is not null)
                return existing;

            if (items.Count >= MaxItems)
            {
                var oldestReviewed = items
                    .Select((item, idx) => (item, idx))
                    .Where(static x => x.item.Reviewed)
                    .OrderBy(static x => x.item.ReviewedAtMs ?? x.item.ReceivedAtMs)
                    .FirstOrDefault();

                if (oldestReviewed.item is null)
                    throw new NotificationReplyException("inbox_full", "未读通知回复已达上限（50 条），请先审阅。");
                items.RemoveAt(oldestReviewed.idx);
            }

            var item = new NotificationReplyItem(
                Guid.NewGuid().ToString(),
                publicationId,
                ruleId,
                safeTitle,
                text,
                receivedAtMs ?? _clock(),
                Reviewed: false,
                ReviewedAtMs: null);
            items.Add(item);
            CommitLocked(items);
            return item;
        }
    }

    public NotificationReplyItem MarkReviewed(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 80)
            throw new NotificationReplyException("invalid_id", "回复 ID 无效。");

        lock (_gate)
        {
            var items = ReadItemsLocked();
            var idx = items.FindIndex(i => string.Equals(i.Id, id, StringComparison.Ordinal));
            if (idx < 0)
                throw new NotificationReplyException("not_found", "未找到该通知回复。");

            if (items[idx].Reviewed)
                return items[idx];

            items[idx] = items[idx] with { Reviewed = true, ReviewedAtMs = _clock() };
            CommitLocked(items);
            return items[idx];
        }
    }

    private List<NotificationReplyItem> ReadItemsLocked()
    {
        var raw = _store.GetString(KeyItems);
        if (string.IsNullOrWhiteSpace(raw))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<NotificationReplyItem>>(raw, FuFuJiiiJson.Compact) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void CommitLocked(List<NotificationReplyItem> items)
    {
        if (!_store.Commit(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyItems] = JsonSerializer.Serialize(items, FuFuJiiiJson.Compact),
            }))
        {
            throw new NotificationReplyException("storage_error", "通知回复持久化失败。");
        }
    }
}
