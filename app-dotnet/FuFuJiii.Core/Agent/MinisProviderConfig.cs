using System.Text.Json;

namespace FuFuJiii.Core.Agent;

/// <summary>
/// The provider wire format exported by Minis/OpenMinis.
/// Secrets are kept in memory only until the Android secret store explicitly persists them.
/// ContextLength / SupportsImages are catalog-derived hints: null = 目录尚未拉取或未声明（未知，不得猜测）。
/// </summary>
public sealed record MinisModelEntry(
    string ModelId,
    string DisplayName,
    bool IsHidden,
    long? ContextLength = null,
    bool? SupportsImages = null);

public sealed record MinisProviderConfig(
    string Label,
    string ProviderType,
    string CredentialType,
    string? ApiKey,
    string? CustomBaseUrl,
    bool AppendV1Suffix,
    IReadOnlyList<MinisModelEntry> Models)
{
    public ModelProtocolKind Protocol => ProviderType.Trim().ToLowerInvariant() switch
    {
        "openai" or "openrouter" or "xai" => ModelProtocolKind.OpenAiCompatible,
        "anthropic" => ModelProtocolKind.AnthropicMessages,
        "gemini" or "google" or "googlegemini" or "google-gemini" => ModelProtocolKind.GoogleGemini,
        _ => throw new FormatException($"暂不支持 Minis 提供商类型「{ProviderType}」。"),
    };

    public string EffectiveBaseUrl
    {
        get
        {
            var protocol = Protocol;
            var raw = CustomBaseUrl;
            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = protocol switch
                {
                    ModelProtocolKind.AnthropicMessages => "https://api.anthropic.com/v1",
                    ModelProtocolKind.GoogleGemini => "https://generativelanguage.googleapis.com/v1beta",
                    _ => ProviderType.Trim().ToLowerInvariant() switch
                    {
                        "openrouter" => "https://openrouter.ai/api/v1",
                        "xai" => "https://api.x.ai/v1",
                        _ => "https://api.openai.com/v1",
                    },
                };
            }

            // Gemini 的版本根是 /v1beta（缺省时由内核客户端补齐），Minis 的 appendV1Suffix 对 Gemini 不适用。
            return FuFuJiiiModelEndpoint.NormalizeBaseUrl(raw, AppendV1Suffix && protocol != ModelProtocolKind.GoogleGemini);
        }
    }

    public override string ToString() => Label;
}

public static class MinisProviderConfigParser
{
    public const int MaxConfigBytes = 2 * 1024 * 1024;
    private const int MaxModels = 512;

    public static MinisProviderConfig Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("Minis 配置为空。");
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxConfigBytes)
            throw new FormatException("Minis 配置超过 2 MB，已拒绝导入。");

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("Minis 配置根节点必须是 JSON 对象。");

            var providerType = RequiredString(root, "providerType");
            var label = OptionalString(root, "label") ?? providerType;
            var credentialType = OptionalString(root, "credentialType") ?? "apiKey";
            if (!credentialType.Equals("apiKey", StringComparison.OrdinalIgnoreCase))
                throw new FormatException("此导入入口支持使用 API 密钥的 Minis 提供商。");

            var appendV1 = OptionalBool(root, "appendV1Suffix") ?? true;
            var apiKey = OptionalString(root, "apiKey");
            var customBaseUrl = OptionalString(root, "customBaseURL");
            var models = ReadModels(root);

            var result = new MinisProviderConfig(
                label.Trim(),
                providerType.Trim(),
                credentialType.Trim(),
                string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim(),
                string.IsNullOrWhiteSpace(customBaseUrl) ? null : customBaseUrl.Trim(),
                appendV1,
                models);

            _ = result.Protocol;
            // Gemini 的版本根是 /v1beta，不叠加 Minis 的 /v1 后缀（否则会拼成 …/v1beta/v1 或 …/v1）。
            if (result.AppendV1Suffix && result.Protocol == ModelProtocolKind.GoogleGemini)
                result = result with { AppendV1Suffix = false };
            _ = result.EffectiveBaseUrl;
            return result;
        }
        catch (JsonException ex)
        {
            throw new FormatException("Minis 配置不是有效 JSON。", ex);
        }
    }

    private static IReadOnlyList<MinisModelEntry> ReadModels(JsonElement root)
    {
        if (!root.TryGetProperty("models", out var models) || models.ValueKind == JsonValueKind.Null)
            return [];
        if (models.ValueKind != JsonValueKind.Array)
            throw new FormatException("Minis 配置的 models 必须是数组。");
        if (models.GetArrayLength() > MaxModels)
            throw new FormatException($"Minis 配置模型数量超过 {MaxModels}。");

        var result = new List<MinisModelEntry>(models.GetArrayLength());
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in models.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new FormatException("Minis 配置中的模型条目必须是对象。");
            var id = RequiredString(item, "modelId").Trim();
            if (!ids.Add(id))
                continue;
            var displayName = OptionalString(item, "displayName")?.Trim();
            result.Add(new MinisModelEntry(id, string.IsNullOrWhiteSpace(displayName) ? id : displayName, OptionalBool(item, "isHidden") ?? false));
        }
        return result;
    }

    private static string RequiredString(JsonElement parent, string property)
    {
        var value = OptionalString(parent, property);
        if (string.IsNullOrWhiteSpace(value))
            throw new FormatException($"Minis 配置缺少必填字段「{property}」。");
        return value;
    }

    private static string? OptionalString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new FormatException($"Minis 配置字段「{property}」必须是字符串。");
        return value.GetString();
    }

    private static bool? OptionalBool(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new FormatException($"Minis 配置字段「{property}」必须是布尔值。");
        return value.GetBoolean();
    }
}

public static class FuFuJiiiModelEndpoint
{
    /// <summary>
    /// 端点策略的唯一判定点：只允许 HTTPS，或「明确回环」主机的 HTTP——
    /// <c>localhost</c> / <c>127.0.0.1</c> / <c>::1</c>（不含 127.0.0.0/8 的其它地址、私有网段与近似主机名）。
    /// </summary>
    public static bool IsLoopbackHost(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.HostNameType switch
        {
            UriHostNameType.IPv4 => string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal),
            UriHostNameType.IPv6 => string.Equals(uri.DnsSafeHost, "::1", StringComparison.Ordinal),
            UriHostNameType.Dns => string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    /// <summary>
    /// 规范化模型端点基址并执行安全策略：HTTPS 任意主机；HTTP 仅限 localhost / 127.0.0.1 / ::1；
    /// 一律拒绝 userinfo、查询串与片段（API 密钥只允许放请求头，不得出现在 URL 里）。
    /// </summary>
    public static string NormalizeBaseUrl(string endpointUrl, bool appendV1Suffix = false)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new ArgumentException("请填写模型端点地址。", nameof(endpointUrl));

        if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException(
                "请填写完整的模型端点（HTTPS；本机回环可用 http://localhost、http://127.0.0.1 或 http://[::1]）。",
                nameof(endpointUrl));

        if (uri.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(uri))
            throw new ArgumentException(
                "模型端点必须使用 HTTPS；仅本机回环地址 localhost / 127.0.0.1 / ::1 允许使用 HTTP。",
                nameof(endpointUrl));

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("端点地址不得包含用户名或密码；API 密钥只放在请求头里。", nameof(endpointUrl));
        if (!string.IsNullOrEmpty(uri.Query))
            throw new ArgumentException("端点地址不得包含查询参数；API 密钥不得出现在 URL 中。", nameof(endpointUrl));
        if (!string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("端点地址不得包含片段（#）。", nameof(endpointUrl));

        var baseUrl = uri.AbsoluteUri.TrimEnd('/');
        if (appendV1Suffix && !HasVersionSuffix(baseUrl))
            baseUrl += "/v1";
        return baseUrl;
    }

    private static bool HasVersionSuffix(string baseUrl) =>
        baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
        || baseUrl.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
        || baseUrl.EndsWith("/v1alpha", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 模型目录基址：按协议剥掉操作段。Gemini 与 FUMO <c>GoogleGeminiModelClient.NormalizeBaseRoot</c> 同规则
    /// （剥掉 …/models/… 操作段、无版本段时补 /v1beta）。这是纯路径变换，不做端点策略校验；
    /// 真正的请求地址必须已经过 <see cref="NormalizeBaseUrl"/>。
    /// </summary>
    public static string CatalogBaseUrl(string baseUrl, ModelProtocolKind protocol)
    {
        if (protocol == ModelProtocolKind.GoogleGemini)
            return GeminiRoot(baseUrl);

        var path = protocol switch
        {
            ModelProtocolKind.OpenAiCompatible => "/chat/completions",
            ModelProtocolKind.OpenAiResponses => "/responses",
            ModelProtocolKind.AnthropicMessages => "/messages",
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "未知的模型协议。"),
        };
        if (baseUrl.EndsWith(path, StringComparison.OrdinalIgnoreCase))
            return baseUrl[..^path.Length];
        if (protocol == ModelProtocolKind.AnthropicMessages && !baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return baseUrl + "/v1";
        return baseUrl;
    }

    private static string GeminiRoot(string baseUrl)
    {
        var trimmed = baseUrl.Trim();
        var queryIndex = trimmed.IndexOf('?');
        if (queryIndex >= 0)
            trimmed = trimmed[..queryIndex];
        trimmed = trimmed.TrimEnd('/');

        var modelsIndex = trimmed.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
        if (modelsIndex >= 0
            && (trimmed.Contains(":generateContent", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)))
            trimmed = trimmed[..modelsIndex].TrimEnd('/');
        else if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/models".Length].TrimEnd('/');

        if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/v1alpha", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return trimmed + "/v1beta";
    }
}

