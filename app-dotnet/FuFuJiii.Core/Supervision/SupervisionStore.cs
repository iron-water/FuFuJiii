using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Supervision;

public sealed class SupervisionException : Exception
{
    public string Code { get; }
    public SupervisionException(string code, string? message = null) : base(message ?? code) => Code = code;
}

public sealed class SupervisionStore
{
    public const string PrefsName = "fufujiii_supervision_v1";
    private const string KeyEnabled = "enabled";
    private const string KeyRules = "rules";
    private const string KeyRulesVersion = "rules_version";
    private const string KeyEvents = "events";
    private const string KeyObservations = "observations";
    private const string KeyFeedback = "feedback";
    private const string KeyLastAlerts = "last_alerts";
    private const string KeySnoozedUntil = "snoozed_until";
    private const int MaxEvents = 100;
    private const int MaxObservations = 200;
    private const int MaxFeedback = 100;

    private readonly IKeyValueStore _store;
    private readonly Func<long> _clock;
    private readonly object _gate = new();

    public SupervisionStore(IKeyValueStore store, Func<long>? clock = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public SupervisionSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return ReadSnapshotLocked();
        }
    }

    public SupervisionDraft PrepareDraft(IEnumerable<SupervisionRule> proposed)
    {
        var validated = SupervisionRules.ValidateRules(proposed);
        lock (_gate)
        {
            var current = ReadSnapshotLocked();
            var oldById = current.Rules.ToDictionary(static r => r.Id, StringComparer.Ordinal);
            var newById = validated.ToDictionary(static r => r.Id, StringComparer.Ordinal);

            var added = validated.Where(r => !oldById.ContainsKey(r.Id)).Select(static r => r.Id).ToList();
            var updated = validated
                .Where(r => oldById.TryGetValue(r.Id, out var prev) && prev.Fingerprint() != r.Fingerprint())
                .Select(static r => r.Id)
                .ToList();
            var removed = current.Rules.Where(r => !newById.ContainsKey(r.Id)).Select(static r => r.Id).ToList();
            return new SupervisionDraft(current.RulesVersion, validated, added, updated, removed);
        }
    }

    public SupervisionSnapshot CommitDraft(IEnumerable<SupervisionRule> proposed, string? expectedVersion = null)
    {
        var validated = SupervisionRules.ValidateRules(proposed);
        lock (_gate)
        {
            var current = ReadSnapshotLocked();
            if (expectedVersion is not null && !string.Equals(expectedVersion, current.RulesVersion, StringComparison.Ordinal))
                throw new SupervisionException("version_conflict", "监督规则已被其他操作更新。");

            var newVersion = ComputeVersion(validated);
            var validIds = validated.Select(static r => r.Id).ToHashSet(StringComparer.Ordinal);
            var lastAlerts = ReadLongMapLocked(KeyLastAlerts)
                .Where(kv => validIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            var snoozed = current.SnoozedUntilMs
                .Where(kv => validIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyRules] = JsonSerializer.Serialize(validated, FuFuJiiiJson.Compact),
                [KeyRulesVersion] = newVersion,
                [KeyLastAlerts] = JsonSerializer.Serialize(lastAlerts, FuFuJiiiJson.Compact),
                [KeySnoozedUntil] = JsonSerializer.Serialize(snoozed, FuFuJiiiJson.Compact),
            });
            return ReadSnapshotLocked();
        }
    }

    public SupervisionSnapshot SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyEnabled] = enabled,
            });
            return ReadSnapshotLocked();
        }
    }

    public SupervisionFeedback ApplyFeedback(string operationId, string action, string ruleId, int? minutes = null)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 80)
            throw new SupervisionException("invalid_argument", "operationId 无效。");
        if (action is not ("acknowledge" or "snooze" or "disable" or "dismiss"))
            throw new SupervisionException("invalid_argument", "action 无效。");
        if (string.IsNullOrWhiteSpace(ruleId) || ruleId.Length > 80)
            throw new SupervisionException("invalid_argument", "ruleId 无效。");
        if (action == "snooze" && (minutes is null || minutes < 1 || minutes > 240))
            throw new SupervisionException("invalid_argument", "snooze minutes 必须在 1..240 之间。");
        if (action != "snooze" && minutes is not null)
            throw new SupervisionException("invalid_argument", "非 snooze 操作不能携带 minutes。");

        lock (_gate)
        {
            var current = ReadSnapshotLocked();
            var existing = current.RecentFeedback.FirstOrDefault(f => string.Equals(f.OperationId, operationId, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (existing.Action != action || existing.RuleId != ruleId || existing.Minutes != minutes)
                    throw new SupervisionException("operation_conflict", "相同 operationId 对应不同参数。");
                return existing;
            }

            var rules = current.Rules.ToList();
            var ruleIndex = rules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));
            if (ruleIndex < 0)
                throw new SupervisionException("rule_not_found", "规则不存在。");

            var now = _clock();
            var snoozed = new Dictionary<string, long>(current.SnoozedUntilMs, StringComparer.Ordinal);
            var updates = new Dictionary<string, object?>(StringComparer.Ordinal);

            switch (action)
            {
                case "snooze":
                    snoozed[ruleId] = now + minutes!.Value * 60_000L;
                    updates[KeySnoozedUntil] = JsonSerializer.Serialize(snoozed, FuFuJiiiJson.Compact);
                    break;
                case "disable":
                    rules[ruleIndex] = rules[ruleIndex] with { Enabled = false };
                    updates[KeyRules] = JsonSerializer.Serialize(rules, FuFuJiiiJson.Compact);
                    updates[KeyRulesVersion] = ComputeVersion(rules);
                    break;
                case "acknowledge":
                case "dismiss":
                    var lastAlerts = ReadLongMapLocked(KeyLastAlerts);
                    lastAlerts[ruleId] = now;
                    updates[KeyLastAlerts] = JsonSerializer.Serialize(lastAlerts, FuFuJiiiJson.Compact);
                    break;
            }

            var feedback = new SupervisionFeedback(operationId, action, ruleId, minutes, now, "applied");
            var list = current.RecentFeedback.ToList();
            list.Add(feedback);
            while (list.Count > MaxFeedback)
                list.RemoveAt(0);
            updates[KeyFeedback] = JsonSerializer.Serialize(list, FuFuJiiiJson.Compact);

            CommitLocked(updates);
            return feedback;
        }
    }

    public IReadOnlyList<SupervisionEvent> EvaluateForeground(string? observedPackage, long? nowMs = null)
    {
        lock (_gate)
        {
            var now = nowMs ?? _clock();
            var current = ReadSnapshotLocked();
            if (!current.Enabled || !FuFuJiiiText.IsPackageName(observedPackage))
                return [];

            var lastAlerts = ReadLongMapLocked(KeyLastAlerts);
            var events = current.RecentEvents.ToList();
            var observations = current.RecentObservations.ToList();
            var fired = new List<SupervisionEvent>();

            foreach (var rule in current.Rules)
            {
                lastAlerts.TryGetValue(rule.Id, out var lastAlertRaw);
                long? lastAlert = lastAlerts.ContainsKey(rule.Id) ? lastAlertRaw : null;
                long? snoozedUntil = current.SnoozedUntilMs.TryGetValue(rule.Id, out var until) ? until : null;

                if (!SupervisionRules.ShouldAlertAvoidApp(rule, now, observedPackage, lastAlert, snoozedUntil))
                    continue;

                var ev = new SupervisionEvent(
                    Guid.NewGuid().ToString(),
                    rule.Id,
                    now,
                    rule.Title,
                    $"检测到受限应用 {observedPackage} 进入前台（规则：{rule.Title}）",
                    observedPackage!);
                fired.Add(ev);
                events.Add(ev);
                observations.Add(new SupervisionObservation(
                    Guid.NewGuid().ToString(), now, observedPackage!, "avoid_app_triggered", rule.Id));
                lastAlerts[rule.Id] = now;
            }

            if (fired.Count == 0)
                return fired;

            while (events.Count > MaxEvents)
                events.RemoveAt(0);
            while (observations.Count > MaxObservations)
                observations.RemoveAt(0);

            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyEvents] = JsonSerializer.Serialize(events, FuFuJiiiJson.Compact),
                [KeyObservations] = JsonSerializer.Serialize(observations, FuFuJiiiJson.Compact),
                [KeyLastAlerts] = JsonSerializer.Serialize(lastAlerts, FuFuJiiiJson.Compact),
            });
            return fired;
        }
    }

    public SupervisionObservation RecordObservation(string packageName, string kind, string? ruleId = null, long? atMs = null)
    {
        if (!FuFuJiiiText.IsPackageName(packageName))
            throw new SupervisionException("invalid_argument", "packageName 无效。");
        lock (_gate)
        {
            var current = ReadSnapshotLocked();
            var obs = new SupervisionObservation(Guid.NewGuid().ToString(), atMs ?? _clock(), packageName, kind, ruleId);
            var list = current.RecentObservations.ToList();
            list.Add(obs);
            while (list.Count > MaxObservations)
                list.RemoveAt(0);
            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyObservations] = JsonSerializer.Serialize(list, FuFuJiiiJson.Compact),
            });
            return obs;
        }
    }

    private SupervisionSnapshot ReadSnapshotLocked()
    {
        var enabled = _store.GetBool(KeyEnabled, false);
        var rules = DeserializeList<SupervisionRule>(_store.GetString(KeyRules));
        var version = _store.GetString(KeyRulesVersion) ?? ComputeVersion(rules);
        var events = DeserializeList<SupervisionEvent>(_store.GetString(KeyEvents));
        var observations = DeserializeList<SupervisionObservation>(_store.GetString(KeyObservations));
        var feedback = DeserializeList<SupervisionFeedback>(_store.GetString(KeyFeedback));
        var snoozed = ReadLongMapLocked(KeySnoozedUntil);
        return new SupervisionSnapshot(enabled, version, rules, events, observations, feedback, snoozed);
    }

    private Dictionary<string, long> ReadLongMapLocked(string key)
    {
        var raw = _store.GetString(key);
        if (string.IsNullOrWhiteSpace(raw))
            return new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, long>>(raw, FuFuJiiiJson.Compact)
                   ?? new Dictionary<string, long>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, long>(StringComparer.Ordinal);
        }
    }

    private static List<T> DeserializeList<T>(string? raw)
    {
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

    private static string ComputeVersion(IReadOnlyList<SupervisionRule> rules)
    {
        var payload = string.Join("|", rules.Select(static r => $"{r.Id}:{r.Fingerprint()}"));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    private void CommitLocked(Dictionary<string, object?> updates)
    {
        if (!_store.Commit(updates))
            throw new SupervisionException("storage_error", "监督状态持久化失败。");
    }
}
