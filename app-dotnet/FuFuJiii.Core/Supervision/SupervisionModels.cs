using System.Text;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Supervision;

public sealed record SupervisionRule(
    string Id,
    string Title,
    string Kind,
    string PackageName,
    long StartsAtMs,
    long EndsAtMs,
    bool Enabled,
    int CooldownMinutes)
{
    public string Fingerprint()
    {
        var items = new object[] { Title, Kind, PackageName, StartsAtMs, EndsAtMs, Enabled, CooldownMinutes };
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            var text = item.ToString() ?? string.Empty;
            sb.Append(text.Length).Append(':').Append(text);
        }
        return sb.ToString();
    }

    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["title"] = Title,
        ["kind"] = Kind,
        ["packageName"] = PackageName,
        ["startsAtMs"] = StartsAtMs,
        ["endsAtMs"] = EndsAtMs,
        ["enabled"] = Enabled,
        ["cooldownMinutes"] = CooldownMinutes,
    };
}

public sealed record SupervisionEvent(
    string Id,
    string RuleId,
    long AtMs,
    string Title,
    string Message,
    string PackageName)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["ruleId"] = RuleId,
        ["atMs"] = AtMs,
        ["title"] = Title,
        ["message"] = Message,
        ["packageName"] = PackageName,
    };
}

public sealed record SupervisionObservation(
    string Id,
    long AtMs,
    string PackageName,
    string Kind,
    string? RuleId = null)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["atMs"] = AtMs,
        ["packageName"] = PackageName,
        ["kind"] = Kind,
        ["ruleId"] = RuleId,
    };
}

public sealed record SupervisionFeedback(
    string OperationId,
    string Action,
    string RuleId,
    int? Minutes,
    long AtMs,
    string Status)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["operationId"] = OperationId,
        ["action"] = Action,
        ["ruleId"] = RuleId,
        ["minutes"] = Minutes,
        ["atMs"] = AtMs,
        ["status"] = Status,
    };
}

public sealed record SupervisionDraft(
    string BaseVersion,
    IReadOnlyList<SupervisionRule> Rules,
    IReadOnlyList<string> AddedIds,
    IReadOnlyList<string> UpdatedIds,
    IReadOnlyList<string> RemovedIds)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["baseVersion"] = BaseVersion,
        ["ruleCount"] = Rules.Count,
        ["addedIds"] = AddedIds,
        ["updatedIds"] = UpdatedIds,
        ["removedIds"] = RemovedIds,
    };
}

public sealed record SupervisionSnapshot(
    bool Enabled,
    string RulesVersion,
    IReadOnlyList<SupervisionRule> Rules,
    IReadOnlyList<SupervisionEvent> RecentEvents,
    IReadOnlyList<SupervisionObservation> RecentObservations,
    IReadOnlyList<SupervisionFeedback> RecentFeedback,
    IReadOnlyDictionary<string, long> SnoozedUntilMs,
    string? Error = null)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["schemaVersion"] = 1,
        ["enabled"] = Enabled,
        ["rulesVersion"] = RulesVersion,
        ["rules"] = Rules.Select(static r => r.ToMap()).ToList(),
        ["recentEvents"] = RecentEvents.Select(static e => e.ToMap()).ToList(),
        ["recentObservations"] = RecentObservations.Select(static o => o.ToMap()).ToList(),
        ["recentFeedback"] = RecentFeedback.Select(static f => f.ToMap()).ToList(),
        ["snoozedUntilMs"] = new Dictionary<string, long>(SnoozedUntilMs, StringComparer.Ordinal),
        ["error"] = Error,
    };
}

public static class SupervisionRules
{
    public const int MaxRules = 50;

    public static SupervisionRule ValidateRule(SupervisionRule rule, int index = 0)
    {
        var id = rule.Id?.Trim() ?? string.Empty;
        var title = rule.Title?.Trim() ?? string.Empty;
        var kind = rule.Kind ?? string.Empty;
        var pkg = rule.PackageName ?? string.Empty;

        if (id.Length is 0 or > 80 || id.Any(char.IsControl))
            throw new ArgumentException($"rule[{index}].id is invalid");
        if (title.Length is 0 or > 120 || title.Any(char.IsControl))
            throw new ArgumentException($"rule[{index}].title is invalid");
        if (kind is not ("task" or "avoidApp"))
            throw new ArgumentException($"rule[{index}].kind is invalid");
        if (kind == "avoidApp" && !FuFuJiiiText.IsPackageName(pkg))
            throw new ArgumentException($"rule[{index}].packageName is invalid");
        if (kind == "task" && pkg.Length != 0)
            throw new ArgumentException("task packageName must be empty");
        if (rule.StartsAtMs < 0 || rule.EndsAtMs <= rule.StartsAtMs)
            throw new ArgumentException($"rule[{index}] time range is invalid");
        if (rule.CooldownMinutes is < 1 or > 1440)
            throw new ArgumentException($"rule[{index}].cooldownMinutes is invalid");

        return rule with { Id = id, Title = title, PackageName = pkg };
    }

    public static IReadOnlyList<SupervisionRule> ValidateRules(IEnumerable<SupervisionRule> rules)
    {
        var list = rules.ToList();
        if (list.Count > MaxRules)
            throw new ArgumentException("at most 50 rules are allowed");

        var validated = new List<SupervisionRule>(list.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var r = ValidateRule(list[i], i);
            if (!seen.Add(r.Id))
                throw new ArgumentException("rule ids must be unique");
            validated.Add(r);
        }
        return validated;
    }

    public static bool IsActive(SupervisionRule rule, long nowMs) =>
        rule.Enabled && nowMs >= rule.StartsAtMs && nowMs < rule.EndsAtMs;

    public static bool MatchesAvoidApp(SupervisionRule rule, long nowMs, string? observedPackage) =>
        rule.Kind == "avoidApp" &&
        IsActive(rule, nowMs) &&
        FuFuJiiiText.IsPackageName(observedPackage) &&
        string.Equals(observedPackage, rule.PackageName, StringComparison.Ordinal);

    public static bool ShouldAlertAvoidApp(
        SupervisionRule rule,
        long nowMs,
        string? observedPackage,
        long? lastAlertAtMs,
        long? snoozedUntilMs = null)
    {
        if (!MatchesAvoidApp(rule, nowMs, observedPackage))
            return false;
        if (snoozedUntilMs is long until && until > nowMs)
            return false;
        return lastAlertAtMs is null ||
               lastAlertAtMs > nowMs ||
               nowMs - lastAlertAtMs >= rule.CooldownMinutes * 60_000L;
    }
}

public enum ForegroundEventKind
{
    Resumed,
    Paused,
    Stopped,
    ScreenNonInteractive,
    KeyguardShown,
}

public readonly record struct ForegroundEvent(ForegroundEventKind Kind, string? PackageName, long AtMs);
public readonly record struct ForegroundState(string? PackageName, long? ObservedAtMs);

public sealed class ForegroundReducer
{
    private readonly long _startedAtMs;
    private string? _packageName;
    private long? _observedAtMs;

    public ForegroundReducer(long startedAtMs) => _startedAtMs = startedAtMs;

    public ForegroundState Reduce(IEnumerable<ForegroundEvent>? events, long nowMs)
    {
        if (events is null)
        {
            Clear();
            return new ForegroundState(_packageName, _observedAtMs);
        }

        foreach (var ev in events)
        {
            if (ev.AtMs < _startedAtMs || ev.AtMs > nowMs)
                continue;
            switch (ev.Kind)
            {
                case ForegroundEventKind.Resumed:
                    if (FuFuJiiiText.IsPackageName(ev.PackageName))
                    {
                        _packageName = ev.PackageName;
                        _observedAtMs = ev.AtMs;
                    }
                    break;
                case ForegroundEventKind.Paused:
                case ForegroundEventKind.Stopped:
                    if (ev.PackageName is null || string.Equals(ev.PackageName, _packageName, StringComparison.Ordinal))
                        Clear();
                    break;
                case ForegroundEventKind.ScreenNonInteractive:
                case ForegroundEventKind.KeyguardShown:
                    Clear();
                    break;
            }
        }
        return new ForegroundState(_packageName, _observedAtMs);
    }

    public void Clear()
    {
        _packageName = null;
        _observedAtMs = null;
    }
}

/// <summary>
/// N9 identity &amp; anti-spoofing policy for reminder/reply notifications:
/// ensures pending intents, notification IDs, and channel tags belong to this app and expected rule/publication.
/// </summary>
public static class N9NotificationPolicy
{
    public const string SupervisionChannelId = "fufujiii_supervision_alerts_v1";
    public const string SupervisionServiceChannelId = "fufujiii_supervision_service_v1";
    public const string ReplyInputKey = "fufujiii_reply_text";
    public const int ServiceNotificationId = 41001;
    public const int MaxReplyLength = 1000;

    public static int NotificationIdForRule(string ruleId)
    {
        var hash = 17;
        foreach (var ch in ruleId)
            hash = unchecked(hash * 31 + ch);
        return 42000 + Math.Abs(hash % 10000);
    }

    public static bool ValidateActionIdentity(
        string expectedPackage,
        string? callerPackage,
        string? ruleId,
        string? publicationId) =>
        !string.IsNullOrEmpty(expectedPackage) &&
        string.Equals(expectedPackage, callerPackage, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(ruleId) && ruleId.Length <= 80 &&
        !string.IsNullOrWhiteSpace(publicationId) && publicationId.Length <= 80;

    public static string? SanitizeReplyText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxReplyLength)
            return null;
        if (!FuFuJiiiText.IsValidUnicode(trimmed))
            return null;
        return trimmed;
    }
}
