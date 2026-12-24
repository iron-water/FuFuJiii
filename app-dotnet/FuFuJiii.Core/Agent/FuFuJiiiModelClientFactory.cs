using System.Net;
using FuFuCode.Core.Backend;

namespace FuFuJiii.Core.Agent;

/// <summary>
/// FuFuJiii 侧模型协议。数值是 Android 连接配置（StoredModelConnection.Protocol）的持久化标识：
/// 只允许在末尾追加，不得重排、复用或删除已占用的值。
/// </summary>
public enum ModelProtocolKind
{
    OpenAiCompatible = 0,
    OpenAiResponses = 1,
    AnthropicMessages = 2,
    GoogleGemini = 3,
}

/// <summary>
/// FuFuJiii 的模型接入面：只做装配与语义转接，不实现自己的传输、解析或重试。
/// - 协议客户端：FUMO 原生的 Chat Completions / Responses / Anthropic Messages / Google Gemini 客户端；
/// - 模型目录：FUMO <see cref="ModelCatalogClient"/>；能力探测：FUMO <see cref="ModelCapabilityProbe"/>；
/// - 429 / 额度耗尽：FUMO <see cref="ModelRetryPolicy"/>（额度耗尽快速失败由内核客户端执行，本类不再重试）。
/// 端点策略由 <see cref="FuFuJiiiModelEndpoint.NormalizeBaseUrl"/> 统一把关（仅 HTTPS，或明确回环的 HTTP）。
/// </summary>
public static class FuFuJiiiModelClientFactory
{
    /// <summary>模型目录响应体上限（诊断与内存保护，与旧实现的 2 MB 保持一致）。</summary>
    public const int MaxCatalogResponseBytes = 2 * 1024 * 1024;

    /// <summary>FuFuJiii 协议 → FUMO <see cref="ModelApi"/> 协议 id（目录、能力探测与内核组件共用）。</summary>
    public static string ProtocolApiId(ModelProtocolKind protocol) => protocol switch
    {
        ModelProtocolKind.OpenAiCompatible => ModelApi.OpenAiCompletions,
        ModelProtocolKind.OpenAiResponses => ModelApi.OpenAiResponses,
        ModelProtocolKind.AnthropicMessages => ModelApi.AnthropicMessages,
        ModelProtocolKind.GoogleGemini => ModelApi.GoogleGenerativeAi,
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "未知的模型协议。"),
    };

    /// <summary>协议声明具备的驱动能力（图片 / 思考 / 提示缓存），唯一真源为 FUMO <see cref="ModelApi"/>。</summary>
    public static DriverFeatures ProtocolFeatures(ModelProtocolKind protocol) =>
        ModelApi.Find(ProtocolApiId(protocol))?.Features
        ?? throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "未知的模型协议。");

    /// <summary>
    /// 创建原生模型客户端与它使用的 HttpClient。端点在这里按统一策略校验；
    /// 重试 / 退避 / 429 额度耗尽快速失败全部由内核客户端处理，调用方与工厂都不重复重试。
    /// </summary>
    public static (IPureModelClient Client, HttpClient Http) Create(
        ModelProtocolKind protocol,
        string endpointUrl,
        string? apiKey,
        string modelId,
        TimeSpan? timeout = null,
        IWebProxy? proxy = null)
    {
        var baseUrl = FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpointUrl);
        var http = CreateHttpClient(baseUrl, proxy, timeout ?? TimeSpan.FromSeconds(90));
        IPureModelClient client;
        try
        {
            client = protocol switch
            {
                ModelProtocolKind.OpenAiCompatible => new OpenAiCompatibleModelClient(baseUrl, apiKey, modelId, http),
                ModelProtocolKind.OpenAiResponses => new OpenAiResponsesModelClient(baseUrl, apiKey, modelId, http),
                ModelProtocolKind.AnthropicMessages => new AnthropicMessagesModelClient(baseUrl, apiKey, modelId, http),
                ModelProtocolKind.GoogleGemini => new GoogleGeminiModelClient(baseUrl, apiKey, modelId, http),
                _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "未知的模型协议。"),
            };
        }
        catch
        {
            http.Dispose();
            throw;
        }
        return (client, http);
    }

    /// <summary>
    /// 拉取模型目录（含上下文长度、图片输入、思考档位等能力字段）。
    /// 请求由 FUMO <see cref="ModelCatalogClient"/> 按协议（openai-completions / … / google-generative-ai）发出并解析
    /// data[] / models[] / 顶层数组；4xx/5xx 统一映射为 <see cref="ModelClientException"/>，不重试。
    /// </summary>
    public static async Task<IReadOnlyList<ModelEntry>> FetchModelCatalogAsync(
        ModelProtocolKind protocol,
        string endpointUrl,
        string? apiKey,
        IWebProxy? proxy = null,
        CancellationToken cancellationToken = default)
    {
        var apiId = ProtocolApiId(protocol);
        var baseUrl = FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpointUrl);
        var capture = new StatusCaptureHandler(CreateHandler(baseUrl, proxy));
        using var http = new HttpClient(capture, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = MaxCatalogResponseBytes,
        };
        using var catalog = new ModelCatalogClient(http);
        try
        {
            return await catalog.ListAsync(baseUrl, apiKey, cancellationToken, apiId).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            // 非 2xx 时 ModelCatalogClient 只抛不带状态码的 HttpRequestException；用记录下来的状态码还原语义。
            if (capture.LastStatus is { } status && (int)status >= 300)
                throw CatalogFailure(status, error);
            throw;
        }
    }

    /// <summary>
    /// 模型选择器使用的精简目录：<see cref="MinisModelEntry"/> 尾部新增的 ContextLength / SupportsImages 为可选追加字段
    /// （旧持久化 JSON 缺省读回 null = 未知）；其余契约不变。
    /// </summary>
    public static async Task<IReadOnlyList<MinisModelEntry>> FetchModelsAsync(
        ModelProtocolKind protocol,
        string endpointUrl,
        string? apiKey,
        IWebProxy? proxy = null,
        CancellationToken cancellationToken = default)
    {
        var entries = await FetchModelCatalogAsync(protocol, endpointUrl, apiKey, proxy, cancellationToken)
            .ConfigureAwait(false);
        var result = new List<MinisModelEntry>(entries.Count);
        foreach (var entry in entries)
            result.Add(ToMinisModelEntry(entry));
        return result;
    }

    /// <summary>
    /// 把富目录条目（<see cref="ModelEntry"/>）投影为宿主精简目录条目（<see cref="MinisModelEntry"/>）：
    /// IsHidden=false；ContextLength（非正视为未知→null）与 SupportsImages（目录未声明→null）原样带入。
    /// </summary>
    public static MinisModelEntry ToMinisModelEntry(ModelEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var displayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Id : entry.DisplayName;
        return new MinisModelEntry(
            entry.Id,
            displayName,
            false,
            entry.ContextLength is > 0 ? entry.ContextLength : null,
            entry.SupportsImages);
    }

    /// <summary>
    /// 从已拉取的富目录（<see cref="ModelEntry"/>）构造 #4 会话用的上下文窗口解析器
    /// （<c>PureCSharpAgentEngine.ContextLengthResolver</c> / <c>FuFuJiiiAgentSession</c> 的 contextLengthResolver 参数）。
    /// 纯内存查表，不发起任何网络请求；未知模型、目录未声明或非正长度返回 null（未知，不猜）。
    /// </summary>
    public static Func<string?, CancellationToken, Task<long?>> CreateContextLengthResolver(IEnumerable<ModelEntry> catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var exact = new Dictionary<string, long>(StringComparer.Ordinal);
        var ignoreCase = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in catalog)
        {
            if (entry is not null)
                AddContextLength(exact, ignoreCase, entry.Id, entry.ContextLength);
        }
        return BuildContextLengthResolver(exact, ignoreCase);
    }

    /// <summary>
    /// 从宿主持有的精简目录（<see cref="MinisModelEntry"/>，含目录刷新合并结果）构造同一语义的解析器：
    /// 纯内存查表，不联网；未知或缺失返回 null。
    /// </summary>
    public static Func<string?, CancellationToken, Task<long?>> CreateContextLengthResolver(IEnumerable<MinisModelEntry> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        var exact = new Dictionary<string, long>(StringComparer.Ordinal);
        var ignoreCase = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models)
        {
            if (model is not null)
                AddContextLength(exact, ignoreCase, model.ModelId, model.ContextLength);
        }
        return BuildContextLengthResolver(exact, ignoreCase);
    }

    private static void AddContextLength(
        Dictionary<string, long> exact,
        Dictionary<string, long> ignoreCase,
        string? modelId,
        long? contextLength)
    {
        if (contextLength is not > 0) return;
        var key = NormalizeCatalogModelId(modelId);
        if (key.Length == 0) return;
        exact.TryAdd(key, contextLength.Value);
        ignoreCase.TryAdd(key, contextLength.Value);
    }

    private static Func<string?, CancellationToken, Task<long?>> BuildContextLengthResolver(
        Dictionary<string, long> exact,
        Dictionary<string, long> ignoreCase) =>
        (modelId, cancellationToken) =>
        {
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<long?>(cancellationToken);
            var key = NormalizeCatalogModelId(modelId);
            if (key.Length == 0)
                return Task.FromResult<long?>(null);
            if (exact.TryGetValue(key, out var length) || ignoreCase.TryGetValue(key, out length))
                return Task.FromResult<long?>(length);
            return Task.FromResult<long?>(null);
        };

    /// <summary>目录 id 归一：去空白与前导斜杠，剥掉 Gemini 风格的 "models/" 资源前缀。</summary>
    private static string NormalizeCatalogModelId(string? modelId)
    {
        var trimmed = modelId?.Trim().TrimStart('/') ?? string.Empty;
        return trimmed.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? trimmed["models/".Length..]
            : trimmed;
    }

    /// <summary>
    /// 图片输入能力探测：true / false 表示目录声明；null 表示未知（不可达、未声明或超时）。
    /// 走 FUMO <see cref="ModelCapabilityProbe"/>：2 秒超时、5 分钟进程内缓存。未知时调用方应保持原有行为而不是猜。
    /// </summary>
    public static Task<bool?> ProbeImageInputAsync(
        ModelProtocolKind protocol,
        string endpointUrl,
        string? apiKey,
        string modelId,
        CancellationToken cancellationToken = default)
    {
        var apiId = ProtocolApiId(protocol);
        var baseUrl = FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpointUrl);
        return ModelCapabilityProbe.SupportsImageInputAsync(baseUrl, apiKey, modelId, cancellationToken, apiId);
    }

    /// <summary>
    /// 周期配额 / 余额 / 套餐额度耗尽（HTTP 429 的长窗硬限制）。命中时内核客户端已经按快速失败处理，
    /// 调用方不得再自动重试，直接向机主说明额度问题即可。
    /// </summary>
    public static bool IsQuotaExhausted(Exception? error) => ModelRetryPolicy.IsQuotaOrAllowanceExhausted(error);

    /// <summary>限流判定（HTTP 429 或流内包装的 429）；非额度耗尽的限流由内核客户端按退避策略自行重试。</summary>
    public static bool IsRateLimited(Exception? error) => ModelRetryPolicy.IsRateLimited(error);

    private static ModelClientException CatalogFailure(HttpStatusCode status, HttpRequestException error)
    {
        var code = (int)status;
        var kind = ModelClientErrorMapper.KindFromStatus(code);
        var message = kind switch
        {
            ModelClientErrorKind.Authentication => $"模型目录请求失败：HTTP {code}，请检查网关 API 密钥。",
            ModelClientErrorKind.RateLimited => $"模型目录请求失败：HTTP {code}，网关限流或额度受限。",
            _ => $"模型目录请求失败：HTTP {code}。",
        };
        return new ModelClientException(kind, message, code, innerException: error);
    }

    private static SocketsHttpHandler CreateHandler(string baseUrl, IWebProxy? proxy) => new()
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        UseProxy = proxy is not null || baseUrl.StartsWith("https://", StringComparison.Ordinal),
        Proxy = proxy,
    };

    private static HttpClient CreateHttpClient(string baseUrl, IWebProxy? proxy, TimeSpan timeout) =>
        new(CreateHandler(baseUrl, proxy)) { Timeout = timeout };

    /// <summary>记录模型目录请求的 HTTP 状态码：FUMO ModelCatalogClient 在非 2xx 时只抛不带状态码的 HttpRequestException。</summary>
    private sealed class StatusCaptureHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public HttpStatusCode? LastStatus { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            LastStatus = response.StatusCode;
            return response;
        }
    }
}
