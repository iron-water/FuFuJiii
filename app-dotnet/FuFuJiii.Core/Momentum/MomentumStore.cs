using System.Text.Json;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Momentum;

public sealed class MomentumException : Exception
{
    public string Code { get; }
    public MomentumException(string code, string? message = null) : base(message ?? code) => Code = code;
}

public sealed record Commitment(
    string Id,
    string Title,
    string RuleText,
    string Verification,
    IReadOnlyList<string> LinkedRuleIds,
    long CreatedAtMs,
    long ActivatedAtMs,
    string Status)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["title"] = Title,
        ["ruleText"] = RuleText,
        ["verification"] = Verification,
        ["linkedRuleIds"] = LinkedRuleIds,
        ["createdAtMs"] = CreatedAtMs,
        ["activatedAtMs"] = ActivatedAtMs,
        ["status"] = Status,
    };
}

public sealed record PendingVerdict(
    string Id,
    string CommitmentId,
    string Source,
    IReadOnlyList<string> EvidenceIds,
    long CreatedAtMs,
    string Status,
    long? DecidedAtMs,
    string? PrecedentId)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["commitmentId"] = CommitmentId,
        ["source"] = Source,
        ["evidenceIds"] = EvidenceIds,
        ["createdAtMs"] = CreatedAtMs,
        ["status"] = Status,
        ["decidedAtMs"] = DecidedAtMs,
        ["precedentId"] = PrecedentId,
    };
}

public sealed record Precedent(
    string Id,
    string CommitmentId,
    string Description,
    string Scope,
    string SourceVerdictId,
    long CreatedAtMs)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["commitmentId"] = CommitmentId,
        ["description"] = Description,
        ["scope"] = Scope,
        ["sourceVerdictId"] = SourceVerdictId,
        ["createdAtMs"] = CreatedAtMs,
    };
}

public sealed record Verdict(
    string Id,
    string PendingVerdictId,
    string CommitmentId,
    string Outcome,
    long DecidedAtMs,
    string? PrecedentId)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["pendingVerdictId"] = PendingVerdictId,
        ["commitmentId"] = CommitmentId,
        ["outcome"] = Outcome,
        ["decidedAtMs"] = DecidedAtMs,
        ["precedentId"] = PrecedentId,
    };
}

public sealed record MomentumSnapshot(
    IReadOnlyList<Commitment> Commitments,
    IReadOnlyList<PendingVerdict> PendingVerdicts,
    IReadOnlyList<Precedent> Precedents,
    IReadOnlyList<Verdict> Verdicts,
    string? Error = null)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["schemaVersion"] = 1,
        ["commitments"] = Commitments.Select(static c => c.ToMap()).ToList(),
        ["pendingVerdicts"] = PendingVerdicts.Select(static p => p.ToMap()).ToList(),
        ["precedents"] = Precedents.Select(static p => p.ToMap()).ToList(),
        ["verdicts"] = Verdicts.Select(static v => v.ToMap()).ToList(),
        ["error"] = Error,
    };
}

internal sealed record OperationReceipt(string OperationId, string Kind, string Fingerprint, string ResultId);

public sealed class MomentumStore
{
    public const string PrefsName = "fufujiii_momentum_v1";
    public const int MaxCommitments = 50;
    public const int MaxHistory = 200;
    public const int MaxOperations = 100;

    private const string KeyCommitments = "commitments";
    private const string KeyPendingVerdicts = "pending_verdicts";
    private const string KeyPrecedents = "precedents";
    private const string KeyVerdicts = "verdicts";
    private const string KeyOperations = "operations";

    private readonly IKeyValueStore _store;
    private readonly Func<long> _clock;
    private readonly object _gate = new();

    public MomentumStore(IKeyValueStore store, Func<long>? clock = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public MomentumSnapshot GetSnapshot()
    {
        lock (_gate)
            return ReadSnapshotLocked();
    }

    public Commitment CreateCommitment(
        string operationId,
        string title,
        string ruleText,
        string verification,
        IReadOnlyList<string> linkedRuleIds)
    {
        ValidateOperationId(operationId);
        var cleanTitle = ValidateText(title, 120, "title");
        var cleanRule = ValidateText(ruleText, 1000, "ruleText");
        if (verification is not ("observable" or "selfReport"))
            throw new MomentumException("invalid_argument", "verification 无效。");
        if (linkedRuleIds.Count > 20 || linkedRuleIds.Any(static id => !FuFuJiiiText.IsCanonicalUuid(id)))
            throw new MomentumException("invalid_argument", "linkedRuleIds 无效。");
        if (verification == "observable" && linkedRuleIds.Count == 0)
            throw new MomentumException("invalid_argument", "可观察承诺必须关联至少一个规则 UUID。");

        var dedupedRules = linkedRuleIds.Distinct(StringComparer.Ordinal).ToList();
        var fp = FuFuJiiiJson.Canonical(new { title = cleanTitle, ruleText = cleanRule, verification, linkedRuleIds = dedupedRules });

        lock (_gate)
        {
            var snap = ReadSnapshotLocked();
            var ops = ReadList<OperationReceipt>(KeyOperations);
            if (TryReplay(ops, operationId, "create", fp, out var replayId))
                return snap.Commitments.First(c => c.Id == replayId);

            if (snap.PendingVerdicts.Any(static p => p.Status == "pending"))
                throw new MomentumException("pending_verdict_exists", "存在未裁决的待判决项，请先完成裁决。");
            if (snap.Commitments.Count(static c => c.Status == "active") >= MaxCommitments)
                throw new MomentumException("commitment_limit_reached", "活跃承诺数量已达上限（50）。");

            var now = _clock();
            var item = new Commitment(
                Guid.NewGuid().ToString(),
                cleanTitle,
                cleanRule,
                verification,
                dedupedRules,
                now,
                now,
                "active");
            var commitments = snap.Commitments.ToList();
            commitments.Add(item);
            TrimArchived(commitments);
            AddOperation(ops, new OperationReceipt(operationId, "create", fp, item.Id));

            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyCommitments] = JsonSerializer.Serialize(commitments, FuFuJiiiJson.Compact),
                [KeyOperations] = JsonSerializer.Serialize(ops, FuFuJiiiJson.Compact),
            });
            return item;
        }
    }

    public PendingVerdict RaiseVerdict(
        string operationId,
        string commitmentId,
        string source,
        IReadOnlyList<string> evidenceIds)
    {
        ValidateOperationId(operationId);
        if (!FuFuJiiiText.IsCanonicalUuid(commitmentId))
            throw new MomentumException("invalid_argument", "commitmentId 必须是规范 UUID。");
        if (source is not ("observation" or "selfReport" or "manual"))
            throw new MomentumException("invalid_argument", "source 无效。");
        if (evidenceIds.Count > 50 || evidenceIds.Any(static e => string.IsNullOrWhiteSpace(e) || e.Length > 120))
            throw new MomentumException("invalid_argument", "evidenceIds 无效。");

        var cleanEvidence = evidenceIds.Select(static e => e.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var fp = FuFuJiiiJson.Canonical(new { commitmentId, source, evidenceIds = cleanEvidence });

        lock (_gate)
        {
            var snap = ReadSnapshotLocked();
            var ops = ReadList<OperationReceipt>(KeyOperations);
            if (TryReplay(ops, operationId, "raise", fp, out var replayId))
                return snap.PendingVerdicts.First(p => p.Id == replayId);

            var commitment = snap.Commitments.FirstOrDefault(c => c.Id == commitmentId)
                ?? throw new MomentumException("commitment_not_found", "未找到该承诺。");
            if (commitment.Status != "active")
                throw new MomentumException("commitment_not_active", "只能对活跃承诺提起判决。");
            if (snap.PendingVerdicts.Any(p => p.CommitmentId == commitmentId && p.Status == "pending"))
                throw new MomentumException("pending_verdict_exists", "该承诺已有待判决项。");

            var pv = new PendingVerdict(
                Guid.NewGuid().ToString(),
                commitmentId,
                source,
                cleanEvidence,
                _clock(),
                "pending",
                null,
                null);
            var pending = snap.PendingVerdicts.ToList();
            pending.Add(pv);
            TrimHistory(pending);
            AddOperation(ops, new OperationReceipt(operationId, "raise", fp, pv.Id));

            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyPendingVerdicts] = JsonSerializer.Serialize(pending, FuFuJiiiJson.Compact),
                [KeyOperations] = JsonSerializer.Serialize(ops, FuFuJiiiJson.Compact),
            });
            return pv;
        }
    }

    public Verdict DecideVerdict(
        string operationId,
        string pendingVerdictId,
        string outcome,
        string? precedentId = null,
        string? precedentDescription = null)
    {
        ValidateOperationId(operationId);
        if (!FuFuJiiiText.IsCanonicalUuid(pendingVerdictId))
            throw new MomentumException("invalid_argument", "pendingVerdictId 必须是规范 UUID。");
        if (outcome is not ("violation" or "precedent"))
            throw new MomentumException("invalid_argument", "outcome 必须是 violation 或 precedent。");

        string? cleanDesc = null;
        if (outcome == "precedent")
        {
            if (precedentId is null || !FuFuJiiiText.IsCanonicalUuid(precedentId))
                throw new MomentumException("invalid_argument", "永久判例必须提供合法 UUID。");
            cleanDesc = ValidateText(precedentDescription, 500, "precedentDescription");
        }
        else if (precedentId is not null || precedentDescription is not null)
        {
            throw new MomentumException("invalid_argument", "违规裁决不能携带判例字段。");
        }

        var fp = FuFuJiiiJson.Canonical(new { pendingVerdictId, outcome, precedentId, precedentDescription = cleanDesc });

        lock (_gate)
        {
            var snap = ReadSnapshotLocked();
            var ops = ReadList<OperationReceipt>(KeyOperations);
            if (TryReplay(ops, operationId, "decide", fp, out var replayId))
                return snap.Verdicts.First(v => v.Id == replayId);

            var pending = snap.PendingVerdicts.ToList();
            var pvIdx = pending.FindIndex(p => p.Id == pendingVerdictId);
            if (pvIdx < 0)
                throw new MomentumException("pending_verdict_not_found", "未找到该待判决项。");
            var pv = pending[pvIdx];
            if (pv.Status != "pending")
                throw new MomentumException("verdict_already_decided", "该待判决项已裁决。");

            var commitments = snap.Commitments.ToList();
            var cIdx = commitments.FindIndex(c => c.Id == pv.CommitmentId);
            if (cIdx < 0)
                throw new MomentumException("commitment_not_found", "关联承诺不存在。");

            var now = _clock();
            var verdict = new Verdict(
                Guid.NewGuid().ToString(),
                pv.Id,
                pv.CommitmentId,
                outcome,
                now,
                precedentId);
            pending[pvIdx] = pv with { Status = outcome, DecidedAtMs = now, PrecedentId = precedentId };

            var precedents = snap.Precedents.ToList();
            if (outcome == "violation")
            {
                commitments[cIdx] = commitments[cIdx] with { Status = "archived" };
            }
            else
            {
                if (precedents.Any(p => p.Id == precedentId))
                    throw new MomentumException("duplicate_precedent_id", "判例 ID 已存在。");
                precedents.Add(new Precedent(
                    precedentId!,
                    pv.CommitmentId,
                    cleanDesc!,
                    "permanent",
                    verdict.Id,
                    now));
                TrimHistory(precedents);
            }

            var verdicts = snap.Verdicts.ToList();
            verdicts.Add(verdict);
            TrimHistory(verdicts);
            AddOperation(ops, new OperationReceipt(operationId, "decide", fp, verdict.Id));

            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyCommitments] = JsonSerializer.Serialize(commitments, FuFuJiiiJson.Compact),
                [KeyPendingVerdicts] = JsonSerializer.Serialize(pending, FuFuJiiiJson.Compact),
                [KeyPrecedents] = JsonSerializer.Serialize(precedents, FuFuJiiiJson.Compact),
                [KeyVerdicts] = JsonSerializer.Serialize(verdicts, FuFuJiiiJson.Compact),
                [KeyOperations] = JsonSerializer.Serialize(ops, FuFuJiiiJson.Compact),
            });
            return verdict;
        }
    }

    public Commitment ArchiveCommitment(string operationId, string commitmentId)
    {
        ValidateOperationId(operationId);
        if (!FuFuJiiiText.IsCanonicalUuid(commitmentId))
            throw new MomentumException("invalid_argument", "commitmentId 必须是规范 UUID。");
        var fp = FuFuJiiiJson.Canonical(new { commitmentId });

        lock (_gate)
        {
            var snap = ReadSnapshotLocked();
            var ops = ReadList<OperationReceipt>(KeyOperations);
            if (TryReplay(ops, operationId, "archive", fp, out var replayId))
                return snap.Commitments.First(c => c.Id == replayId);

            var commitments = snap.Commitments.ToList();
            var idx = commitments.FindIndex(c => c.Id == commitmentId);
            if (idx < 0)
                throw new MomentumException("commitment_not_found", "未找到该承诺。");
            if (snap.PendingVerdicts.Any(p => p.CommitmentId == commitmentId && p.Status == "pending"))
                throw new MomentumException("pending_verdict_exists", "该承诺仍有未裁决项，不能归档。");

            commitments[idx] = commitments[idx] with { Status = "archived" };
            AddOperation(ops, new OperationReceipt(operationId, "archive", fp, commitmentId));
            CommitLocked(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyCommitments] = JsonSerializer.Serialize(commitments, FuFuJiiiJson.Compact),
                [KeyOperations] = JsonSerializer.Serialize(ops, FuFuJiiiJson.Compact),
            });
            return commitments[idx];
        }
    }

    private MomentumSnapshot ReadSnapshotLocked() => new(
        ReadList<Commitment>(KeyCommitments),
        ReadList<PendingVerdict>(KeyPendingVerdicts),
        ReadList<Precedent>(KeyPrecedents),
        ReadList<Verdict>(KeyVerdicts));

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

    private static void ValidateOperationId(string operationId)
    {
        if (!FuFuJiiiText.IsCanonicalUuid(operationId))
            throw new MomentumException("invalid_argument", "operationId 必须是规范 UUID。");
    }

    private static string ValidateText(string? value, int maxLen, string field)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLen || !FuFuJiiiText.IsValidUnicode(trimmed))
            throw new MomentumException("invalid_argument", $"{field} 无效或超长。");
        return trimmed;
    }

    private static bool TryReplay(
        List<OperationReceipt> ops,
        string operationId,
        string kind,
        string fp,
        out string resultId)
    {
        var found = ops.FirstOrDefault(o => string.Equals(o.OperationId, operationId, StringComparison.Ordinal));
        if (found is null)
        {
            resultId = string.Empty;
            return false;
        }
        if (found.Kind != kind || found.Fingerprint != fp)
            throw new MomentumException("operation_conflict", "相同 operationId 对应不同请求内容。");
        resultId = found.ResultId;
        return true;
    }

    private static void AddOperation(List<OperationReceipt> ops, OperationReceipt receipt)
    {
        ops.Add(receipt);
        while (ops.Count > MaxOperations)
            ops.RemoveAt(0);
    }

    private static void TrimArchived(List<Commitment> commitments)
    {
        while (commitments.Count > MaxHistory)
        {
            var idx = commitments.FindIndex(static c => c.Status == "archived");
            if (idx < 0)
                break;
            commitments.RemoveAt(idx);
        }
    }

    private static void TrimHistory<T>(List<T> items)
    {
        while (items.Count > MaxHistory)
            items.RemoveAt(0);
    }

    private void CommitLocked(Dictionary<string, object?> updates)
    {
        if (!_store.Commit(updates))
            throw new MomentumException("storage_error", "Momentum 状态持久化失败。");
    }
}
