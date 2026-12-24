using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Storage;
using FuFuJiii.Core.Supervision;

namespace FuFuJiii.Core.Agent;

public sealed class AgentToolDefinition
{
    public string Name { get; }
    public AgentToolRisk Risk { get; }
    public string Description { get; }
    public string ParametersJsonSchema { get; }
    public IReadOnlySet<string> ArgumentKeys { get; }
    public IReadOnlySet<string> RequiredKeys { get; }
    private readonly Func<IReadOnlyDictionary<string, object?>, Dictionary<string, object?>> _validate;

    public AgentToolDefinition(
        string name,
        AgentToolRisk risk,
        string description,
        string parametersJsonSchema,
        IEnumerable<string> argumentKeys,
        Func<IReadOnlyDictionary<string, object?>, Dictionary<string, object?>> validate,
        IEnumerable<string>? requiredKeys = null)
    {
        Name = name;
        Risk = risk;
        Description = description;
        ParametersJsonSchema = parametersJsonSchema;
        ArgumentKeys = new HashSet<string>(argumentKeys, StringComparer.Ordinal);
        RequiredKeys = requiredKeys is null
            ? ArgumentKeys
            : new HashSet<string>(requiredKeys, StringComparer.Ordinal);
        _validate = validate;
    }

    public Dictionary<string, object?> Validate(IReadOnlyDictionary<string, object?> args) => _validate(args);

    public PureToolDefinition ToPureToolDefinition() => new(Name, Description, ParametersJsonSchema);
}

public sealed class AgentToolRegistry
{
    public const int MaxArgumentsJsonChars = 16 * 1024;
    private static readonly HashSet<string> AllowedCapabilities =
        ["usageAccess", "notifications", "overlay", "exactAlarms", "shizuku"];
    private static readonly HashSet<string> AllowedFeedbackActions =
        ["acknowledge", "snooze", "disable", "dismiss"];
    private static readonly HashSet<string> AllowedVerifications = ["observable", "selfReport"];
    private static readonly HashSet<string> AllowedVerdictSources = ["observation", "selfReport", "manual"];
    private static readonly HashSet<string> AllowedOutcomes = ["violation", "precedent"];

    private readonly Dictionary<string, AgentToolDefinition> _definitions;

    public AgentToolRegistry(IEnumerable<AgentToolDefinition>? definitions = null)
    {
        _definitions = (definitions ?? CreateDefaultDefinitions())
            .ToDictionary(static d => d.Name, StringComparer.Ordinal);
    }

    public IReadOnlyCollection<AgentToolDefinition> Definitions => _definitions.Values;
    public IReadOnlyList<string> ToolNames => _definitions.Keys.ToList();
    public IReadOnlyList<PureToolDefinition> PureDefinitions =>
        _definitions.Values.Select(static d => d.ToPureToolDefinition()).ToList();

    public AgentToolDefinition GetDefinition(string name) =>
        _definitions.TryGetValue(name, out var def)
            ? def
            : throw new AgentProtocolException("unknown_tool", $"工具未注册：{name}");

    public AgentToolCall ParseAndValidate(string toolCallId, string toolName, string argumentsJson)
    {
        ValidateId(toolCallId);
        if (argumentsJson.Length > MaxArgumentsJsonChars)
            throw new AgentProtocolException("arguments_too_large", "工具参数超过 16 KiB 上限。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
        catch (JsonException)
        {
            throw new AgentProtocolException("invalid_arguments", "工具参数不是有效 JSON。");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new AgentProtocolException("invalid_arguments", "工具参数必须是 JSON 对象。");

            var raw = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
                raw[prop.Name] = ConvertJsonElement(prop.Value);

            return ValidateCall(new AgentToolCall(toolCallId, toolName, raw));
        }
    }

    public AgentToolCall ValidateCall(AgentToolCall call)
    {
        ValidateId(call.ToolCallId);
        var def = GetDefinition(call.ToolName);

        foreach (var key in call.Arguments.Keys)
        {
            if (!def.ArgumentKeys.Contains(key))
                throw new AgentProtocolException("unexpected_arguments", $"未知参数字段：{key}");
        }
        foreach (var req in def.RequiredKeys)
        {
            if (!call.Arguments.ContainsKey(req))
                throw new AgentProtocolException("unexpected_arguments", $"缺少必需参数：{req}");
        }

        var validated = def.Validate(call.Arguments);
        return new AgentToolCall(call.ToolCallId, call.ToolName, validated);
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl))
            throw new AgentProtocolException("invalid_tool_call_id", "工具调用 ID 无效。");
    }

    private static object? ConvertJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var l) ? (object)l : el.GetDouble(),
        JsonValueKind.Array => el.EnumerateArray().Select(ConvertJsonElement).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => ConvertJsonElement(p.Value), StringComparer.Ordinal),
        _ => null,
    };

    private static Dictionary<string, object?> NoArgs(IReadOnlyDictionary<string, object?> _) => new(StringComparer.Ordinal);

    private static string RequireString(IReadOnlyDictionary<string, object?> args, string key, int maxLen = 128)
    {
        if (!args.TryGetValue(key, out var raw) || raw is not string text)
            throw new AgentProtocolException("invalid_arguments", $"{key} 必须是字符串。");
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > maxLen || !FuFuJiiiText.IsValidUnicode(trimmed))
            throw new AgentProtocolException("invalid_arguments", $"{key} 为空、超长或包含非法字符。");
        return trimmed;
    }

    private static string RequireUuid(object? raw, string key)
    {
        if (raw is not string s || !FuFuJiiiText.IsCanonicalUuid(s))
            throw new AgentProtocolException("invalid_arguments", $"{key} 必须是规范 UUID。");
        return s;
    }

    private static bool RequireBool(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var raw) || raw is not bool b)
            throw new AgentProtocolException("invalid_arguments", $"{key} 必须是布尔值。");
        return b;
    }

    private static long RequireLong(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var raw))
            throw new AgentProtocolException("invalid_arguments", $"{key} 必须是整数。");
        return raw switch
        {
            int i => i,
            long l => l,
            _ => throw new AgentProtocolException("invalid_arguments", $"{key} 必须是整数。"),
        };
    }

    private static string RequireEnum(object? raw, string key, HashSet<string> allowed)
    {
        if (raw is not string s || !allowed.Contains(s))
            throw new AgentProtocolException("invalid_arguments", $"{key} 不在允许枚举内。");
        return s;
    }

    private static List<string> RequireStringList(object? raw, string key, int maxItems, int maxItemLen = 128, bool allowEmpty = true)
    {
        if (raw is not IEnumerable<object?> seq || raw is string)
            throw new AgentProtocolException("invalid_arguments", $"{key} 必须是字符串数组。");
        var list = new List<string>();
        foreach (var item in seq)
        {
            if (item is not string s || s.Length == 0 || s.Length > maxItemLen || !FuFuJiiiText.IsValidUnicode(s) || s.Contains('\0'))
                throw new AgentProtocolException("invalid_arguments", $"{key} 包含非法元素。");
            list.Add(s);
            if (list.Count > maxItems)
                throw new AgentProtocolException("invalid_arguments", $"{key} 数量超限。");
        }
        if (!allowEmpty && list.Count == 0)
            throw new AgentProtocolException("invalid_arguments", $"{key} 不能为空。");
        return list;
    }

    private static List<string> RequireUuidList(object? raw, string key, int maxItems)
    {
        var list = RequireStringList(raw, key, maxItems, 64, allowEmpty: true);
        foreach (var item in list)
        {
            if (!FuFuJiiiText.IsCanonicalUuid(item))
                throw new AgentProtocolException("invalid_arguments", $"{key} 必须全部为规范 UUID。");
        }
        return list;
    }

    private static List<SupervisionRule> ParseRulesArg(IReadOnlyDictionary<string, object?> args)
    {
        if (!args.TryGetValue("rules", out var raw) || raw is not IEnumerable<object?> list || raw is string)
            throw new AgentProtocolException("invalid_arguments", "rules 必须是规则列表。");

        var parsed = new List<SupervisionRule>();
        var allowedKeys = new HashSet<string>(StringComparer.Ordinal)
            { "id", "title", "kind", "packageName", "startsAtMs", "endsAtMs", "enabled", "cooldownMinutes" };

        foreach (var item in list)
        {
            if (item is not IReadOnlyDictionary<string, object?> map)
                throw new AgentProtocolException("invalid_arguments", "规则项必须是对象。");
            if (!map.Keys.All(allowedKeys.Contains))
                throw new AgentProtocolException("invalid_arguments", "规则包含未知字段。");

            var id = RequireString(map, "id", 80);
            var title = RequireString(map, "title", 120);
            var kind = RequireString(map, "kind", 32);
            var packageName = map.TryGetValue("packageName", out var pObj) && pObj is string pStr ? pStr : "";
            var starts = RequireLong(map, "startsAtMs");
            var ends = RequireLong(map, "endsAtMs");
            var enabled = RequireBool(map, "enabled");
            var cooldown = map.ContainsKey("cooldownMinutes") ? (int)RequireLong(map, "cooldownMinutes") : 10;
            parsed.Add(new SupervisionRule(id, title, kind, packageName, starts, ends, enabled, cooldown));
        }

        try
        {
            return SupervisionRules.ValidateRules(parsed).ToList();
        }
        catch (ArgumentException ex)
        {
            throw new AgentProtocolException("invalid_arguments", ex.Message);
        }
    }

    private const string EmptySchema = """{"type":"object","properties":{},"additionalProperties":false}""";

    private static IReadOnlyList<AgentToolDefinition> CreateDefaultDefinitions() =>
    [
        // === Read Tools (8) ===
        new("sandbox.status", AgentToolRisk.Read,
            "查询本机 Linux/Python 沙盒运行时的安装状态、版本、ABI 与已预装包。",
            EmptySchema, [], NoArgs),
        new("device.status", AgentToolRisk.Read,
            "查询本机系统信息与关键权限状态（使用情况权限、通知、悬浮窗、精确闹钟）。",
            EmptySchema, [], NoArgs),
        new("device.shizuku_status", AgentToolRisk.Read,
            "查询本机 Shizuku 服务连接与权限快照。",
            EmptySchema, [], NoArgs),
        new("supervision.snapshot", AgentToolRisk.Read,
            "读取本机监督开关、规则列表、最近提醒事件与观测记录。",
            EmptySchema, [], NoArgs),
        new("notification.summary", AgentToolRisk.Read,
            "读取通知回复收件箱统计计数与未读 ID（不包含任何通知正文）。",
            EmptySchema, [], NoArgs),
        new("usage.today", AgentToolRisk.Read,
            "读取今日屏幕使用时长与主要应用使用汇总。",
            EmptySchema, [], NoArgs),
        new("shizuku.status", AgentToolRisk.Read,
            "读取 Shizuku 特权桥接状态与可授权能力列表。",
            EmptySchema, [], NoArgs),
        new("momentum.snapshot", AgentToolRisk.Read,
            "读取 Momentum 承诺、待判决项、永久判例与裁决历史。",
            EmptySchema, [], NoArgs),

        // === Draft Tool (1) ===
        new("supervision.prepare_rules", AgentToolRisk.Draft,
            "校验并预演监督规则草稿与变更差异，不写入本机存储。",
            """{"type":"object","properties":{"rules":{"type":"array","items":{"type":"object"}}},"required":["rules"],"additionalProperties":false}""",
            ["rules"],
            args => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["rules"] = ParseRulesArg(args).Select(static r => r.ToMap()).ToList(),
            }),

        // === Write Tools (10) ===
        new("sandbox.install", AgentToolRisk.Write,
            "校验并安装内置 Alpine + Python 3.12 沙盒运行时并执行健康探针。需机主确认。",
            EmptySchema, [], NoArgs),
        new("sandbox.execute", AgentToolRisk.Write,
            "在隔离的 Alpine/Python 沙盒工作区中执行指定 argv 命令（非 shell 拼接）。需机主确认。",
            """{"type":"object","properties":{"argv":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":64},"cwd":{"type":"string"},"timeoutMs":{"type":"integer","minimum":1000,"maximum":300000}},"required":["argv"],"additionalProperties":false}""",
            ["argv", "cwd", "timeoutMs"],
            args =>
            {
                var argv = RequireStringList(args["argv"], "argv", 64, 4096, allowEmpty: false);
                var cwd = args.TryGetValue("cwd", out var cwdObj) && cwdObj is not null
                    ? (cwdObj is string cwdStr ? Sandbox.ExecutionRequest.NormalizeCwd(cwdStr) : throw new AgentProtocolException("invalid_arguments", "cwd 必须是字符串。"))
                    : ".";
                var timeoutMs = args.ContainsKey("timeoutMs") ? RequireLong(args, "timeoutMs") : 30_000L;
                if (timeoutMs is < 1_000 or > 300_000)
                    throw new AgentProtocolException("invalid_arguments", "timeoutMs 必须在 1000..300000 之间。");
                return new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["argv"] = argv,
                    ["cwd"] = cwd,
                    ["timeoutMs"] = timeoutMs,
                };
            },
            requiredKeys: ["argv"]),
        new("supervision.commit_draft", AgentToolRisk.Write,
            "将校验后的监督规则提交写入本机监督存储。需机主确认。",
            """{"type":"object","properties":{"rules":{"type":"array","items":{"type":"object"}}},"required":["rules"],"additionalProperties":false}""",
            ["rules"],
            args => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["rules"] = ParseRulesArg(args).Select(static r => r.ToMap()).ToList(),
            }),
        new("supervision.apply_feedback", AgentToolRisk.Write,
            "对监督提醒应用反馈（acknowledge/snooze/disable/dismiss）。需机主确认。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["acknowledge","snooze","disable","dismiss"]},"ruleId":{"type":"string"},"minutes":{"type":"integer","minimum":1,"maximum":240}},"required":["action","ruleId"],"additionalProperties":false}""",
            ["action", "ruleId", "minutes"],
            args =>
            {
                var action = RequireEnum(args["action"], "action", AllowedFeedbackActions);
                var ruleId = RequireString(args, "ruleId", 80);
                int? minutes = null;
                if (args.TryGetValue("minutes", out var mObj) && mObj is not null)
                {
                    var m = RequireLong(args, "minutes");
                    if (m is < 1 or > 240)
                        throw new AgentProtocolException("invalid_arguments", "minutes 必须在 1..240 之间。");
                    minutes = (int)m;
                }
                if (action == "snooze" && minutes is null)
                    throw new AgentProtocolException("invalid_arguments", "snooze 必须提供 minutes。");
                if (action != "snooze" && minutes is not null)
                    throw new AgentProtocolException("invalid_arguments", "仅 snooze 允许提供 minutes。");
                var result = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["action"] = action,
                    ["ruleId"] = ruleId,
                };
                if (minutes is not null)
                    result["minutes"] = minutes.Value;
                return result;
            },
            requiredKeys: ["action", "ruleId"]),
        new("supervision.set_enabled", AgentToolRisk.Write,
            "开启或关闭本机监督服务。需机主确认。",
            """{"type":"object","properties":{"enabled":{"type":"boolean"}},"required":["enabled"],"additionalProperties":false}""",
            ["enabled"],
            args => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["enabled"] = RequireBool(args, "enabled"),
            }),
        new("notification.mark_reviewed", AgentToolRisk.Write,
            "将指定 ID 的通知回复标记为已审阅。需机主确认。",
            """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""",
            ["id"],
            args => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = RequireString(args, "id", 80),
            }),
        new("momentum.create_commitment", AgentToolRisk.Write,
            "创建一条新的 Momentum 承诺。需机主确认。",
            """{"type":"object","properties":{"title":{"type":"string"},"ruleText":{"type":"string"},"verification":{"type":"string","enum":["observable","selfReport"]},"linkedRuleIds":{"type":"array","items":{"type":"string"}}},"required":["title","ruleText","verification","linkedRuleIds"],"additionalProperties":false}""",
            ["title", "ruleText", "verification", "linkedRuleIds"],
            args =>
            {
                var title = RequireString(args, "title", 120);
                var ruleText = RequireString(args, "ruleText", 1000);
                var verification = RequireEnum(args["verification"], "verification", AllowedVerifications);
                var linked = RequireUuidList(args["linkedRuleIds"], "linkedRuleIds", 20);
                if (verification == "observable" && linked.Count == 0)
                    throw new AgentProtocolException("invalid_arguments", "可观察承诺至少需要一个关联规则 UUID。");
                return new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["title"] = title,
                    ["ruleText"] = ruleText,
                    ["verification"] = verification,
                    ["linkedRuleIds"] = linked,
                };
            }),
        new("momentum.raise_verdict", AgentToolRisk.Write,
            "对指定活跃承诺发起待判决项。需机主确认。",
            """{"type":"object","properties":{"commitmentId":{"type":"string"},"source":{"type":"string","enum":["observation","selfReport","manual"]},"evidenceIds":{"type":"array","items":{"type":"string"}}},"required":["commitmentId","source","evidenceIds"],"additionalProperties":false}""",
            ["commitmentId", "source", "evidenceIds"],
            args => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["commitmentId"] = RequireUuid(args["commitmentId"], "commitmentId"),
                ["source"] = RequireEnum(args["source"], "source", AllowedVerdictSources),
                ["evidenceIds"] = RequireStringList(args["evidenceIds"], "evidenceIds", 50, 120),
            }),
        new("momentum.decide_verdict", AgentToolRisk.Write,
            "裁决待判决项（violation 归档承诺，或 precedent 建立永久判例）。需机主确认。",
            """{"type":"object","properties":{"pendingVerdictId":{"type":"string"},"outcome":{"type":"string","enum":["violation","precedent"]},"precedentId":{"type":"string"},"precedentDescription":{"type":"string"}},"required":["pendingVerdictId","outcome"],"additionalProperties":false}""",
            ["pendingVerdictId", "outcome", "precedentId", "precedentDescription"],
            args =>
            {
                var pendingId = RequireUuid(args["pendingVerdictId"], "pendingVerdictId");
                var outcome = RequireEnum(args["outcome"], "outcome", AllowedOutcomes);
                string? precedentId = args.TryGetValue("precedentId", out var pIdObj) && pIdObj is not null
                    ? RequireUuid(pIdObj, "precedentId") : null;
                string? precedentDesc = args.TryGetValue("precedentDescription", out var pDescObj) && pDescObj is not null
                    ? RequireString(args, "precedentDescription", 500) : null;
                if (outcome == "precedent" && (precedentId is null || precedentDesc is null))
                    throw new AgentProtocolException("invalid_arguments", "永久判例必须提供 precedentId 和 precedentDescription。");
                if (outcome == "violation" && (precedentId is not null || precedentDesc is not null))
                    throw new AgentProtocolException("invalid_arguments", "违规裁决不能携带判例字段。");
                var result = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["pendingVerdictId"] = pendingId,
                    ["outcome"] = outcome,
                };
                if (precedentId is not null) result["precedentId"] = precedentId;
                if (precedentDesc is not null) result["precedentDescription"] = precedentDesc;
                return result;
            },
            requiredKeys: ["pendingVerdictId", "outcome"]),
        new("momentum.archive_commitment", AgentToolRisk.Write,
            "归档指定的 Momentum 承诺。需机主确认。",
            """{"type":"object","properties":{"commitmentId":{"type":"string"}},"required":["commitmentId"],"additionalProperties":false}""",
            ["commitmentId"],
            args => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["commitmentId"] = RequireUuid(args["commitmentId"], "commitmentId"),
            }),

        // === Permission Tool (1) ===
        new("permission.open", AgentToolRisk.Permission,
            "打开系统权限设置页面或触发对应权限入口。需机主确认。",
            """{"type":"object","properties":{"capability":{"type":"string","enum":["usageAccess","notifications","overlay","exactAlarms","shizuku"]}},"required":["capability"],"additionalProperties":false}""",
            ["capability"],
            args => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["capability"] = RequireEnum(args["capability"], "capability", AllowedCapabilities),
            }),
    ];
}
