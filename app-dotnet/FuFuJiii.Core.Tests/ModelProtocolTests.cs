using System.Net;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Agent;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class ModelProtocolTests
{
    // ───────────────────────── 端点策略 ─────────────────────────

    [Theory]
    [InlineData("https://api.example.test/v1", "https://api.example.test/v1")]
    [InlineData("https://api.example.test/base/", "https://api.example.test/base")]
    [InlineData("http://localhost:3425", "http://localhost:3425")]
    [InlineData("http://127.0.0.1:3425/", "http://127.0.0.1:3425")]
    [InlineData("http://[::1]:3425/v1", "http://[::1]:3425/v1")]
    public void NormalizeBaseUrl_AllowsHttpsOrExplicitLoopbackHttp(string input, string expected) =>
        Assert.Equal(expected, FuFuJiiiModelEndpoint.NormalizeBaseUrl(input));

    [Theory]
    [InlineData("http://models.example.test:3425/v1")]  // 非回环明文：旧样例，新策略拒绝
    [InlineData("http://192.168.1.20:8080/v1")]         // 私有网段明文也不行
    [InlineData("http://localhost.evil.test/v1")]       // 近似主机名
    [InlineData("http://127.0.0.2:3425")]               // 明确只放行 127.0.0.1
    [InlineData("https://user:pw@api.example.test/v1")] // userinfo 里夹凭据
    [InlineData("https://api.example.test/v1?x=1")]     // 查询串（URL 里夹密钥）
    [InlineData("https://api.example.test/v1#frag")]    // 片段
    [InlineData("ftp://api.example.test/v1")]           // 非 HTTP(S)
    [InlineData("api.example.test/v1")]                 // 不是绝对地址
    [InlineData("")]
    public void NormalizeBaseUrl_RejectsUnsafeEndpoints(string input) =>
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl(input));

    [Fact]
    public void NormalizeBaseUrl_AppendsV1OnlyWhenUnversioned()
    {
        Assert.Equal("http://127.0.0.1:3425/v1",
            FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://127.0.0.1:3425", appendV1Suffix: true));
        Assert.Equal("http://127.0.0.1:3425/v1",
            FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://127.0.0.1:3425/v1/", appendV1Suffix: true));
        Assert.Equal("https://api.example.test/v1",
            FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://api.example.test", appendV1Suffix: true));
        // Gemini 的 /v1beta 已是版本根，不得再被拼上 /v1。
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta",
            FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://generativelanguage.googleapis.com/v1beta", appendV1Suffix: true));
        Assert.Equal("https://api.example.test/v1",
            FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://api.example.test/v1", appendV1Suffix: false));
    }

    [Fact]
    public void IsLoopbackHost_AcceptsOnlyTheThreeExplicitLoopbacks()
    {
        Assert.True(FuFuJiiiModelEndpoint.IsLoopbackHost(new Uri("http://localhost:3425")));
        Assert.True(FuFuJiiiModelEndpoint.IsLoopbackHost(new Uri("http://127.0.0.1:3425")));
        Assert.True(FuFuJiiiModelEndpoint.IsLoopbackHost(new Uri("http://[::1]:3425")));
        Assert.False(FuFuJiiiModelEndpoint.IsLoopbackHost(new Uri("http://127.0.0.2:3425")));
        Assert.False(FuFuJiiiModelEndpoint.IsLoopbackHost(new Uri("http://localhost.example.test:3425")));
        Assert.False(FuFuJiiiModelEndpoint.IsLoopbackHost(new Uri("http://localhost.:3425")));       // 尾点写法不视为明确回环
        Assert.False(FuFuJiiiModelEndpoint.IsLoopbackHost(new Uri("http://[::ffff:127.0.0.1]:3425"))); // IPv4 映射地址不算 ::1
    }

    // ───────────────────────── 目录基址 ─────────────────────────

    [Theory]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:generateContent", "https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:streamGenerateContent", "https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com", "https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://gemini.example.test/v1beta/models", "https://gemini.example.test/v1beta")]
    [InlineData("https://gemini.example.test/v1/models", "https://gemini.example.test/v1")]
    public void CatalogBaseUrl_HandlesGeminiRoots(string input, string expected) =>
        Assert.Equal(expected, FuFuJiiiModelEndpoint.CatalogBaseUrl(input, ModelProtocolKind.GoogleGemini));

    [Fact]
    public void CatalogBaseUrl_KeepsExistingProtocolBehavior()
    {
        Assert.Equal("http://example.test/v1", FuFuJiiiModelEndpoint.CatalogBaseUrl(
            "http://example.test/v1/chat/completions", ModelProtocolKind.OpenAiCompatible));
        Assert.Equal("https://api.example.test/v1", FuFuJiiiModelEndpoint.CatalogBaseUrl(
            "https://api.example.test/v1/responses", ModelProtocolKind.OpenAiResponses));
        Assert.Equal("https://api.example.test/v1", FuFuJiiiModelEndpoint.CatalogBaseUrl(
            "https://api.example.test", ModelProtocolKind.AnthropicMessages));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FuFuJiiiModelEndpoint.CatalogBaseUrl("https://api.example.test/v1", (ModelProtocolKind)99));
    }

    // ───────────────────────── Minis 配置：Gemini ─────────────────────────

    [Fact]
    public void MinisConfig_GeminiProvider_DefaultsToV1BetaRoot()
    {
        var config = MinisProviderConfigParser.Parse("""
            {
              "providerType": "gemini",
              "credentialType": "apiKey",
              "appendV1Suffix": true,
              "models": [
                {"modelId":"gemini-2.5-pro","displayName":"Gemini 2.5 Pro","isHidden":false}
              ]
            }
            """);

        Assert.Equal(ModelProtocolKind.GoogleGemini, config.Protocol);
        Assert.False(config.AppendV1Suffix); // Gemini 不适用 Minis 的 /v1 后缀
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta", config.EffectiveBaseUrl);
        Assert.Equal("gemini-2.5-pro", Assert.Single(config.Models).ModelId);
    }

    [Theory]
    [InlineData("gemini")]
    [InlineData("google")]
    [InlineData("googleGemini")]
    [InlineData("google-gemini")]
    public void MinisConfig_MapsGeminiProviderAliases(string providerType)
    {
        var config = MinisProviderConfigParser.Parse($$"""
            {"providerType":"{{providerType}}","customBaseURL":"https://gemini.example.test/v1beta","appendV1Suffix":true}
            """);

        Assert.Equal(ModelProtocolKind.GoogleGemini, config.Protocol);
        Assert.False(config.AppendV1Suffix);
        Assert.Equal("https://gemini.example.test/v1beta", config.EffectiveBaseUrl);
    }

    [Fact]
    public void MinisConfig_GeminiCustomBase_AllowsLoopbackHttpOnly()
    {
        var local = MinisProviderConfigParser.Parse("""
            {"providerType":"gemini","customBaseURL":"http://127.0.0.1:11434"}
            """);
        Assert.Equal("http://127.0.0.1:11434", local.EffectiveBaseUrl);

        Assert.Throws<ArgumentException>(() => MinisProviderConfigParser.Parse("""
            {"providerType":"gemini","customBaseURL":"http://gemini.example.test/v1beta"}
            """));
    }

    [Fact]
    public void MinisConfig_RejectsUnknownProviderType() =>
        Assert.Throws<FormatException>(() => MinisProviderConfigParser.Parse("""{"providerType":"mystery"}"""));

    // ───────────────────────── 工厂装配与内核语义转接 ─────────────────────────

    [Fact]
    public void ProtocolKind_NumericValues_AreStableForPersistedConnections()
    {
        Assert.Equal(0, (int)ModelProtocolKind.OpenAiCompatible);
        Assert.Equal(1, (int)ModelProtocolKind.OpenAiResponses);
        Assert.Equal(2, (int)ModelProtocolKind.AnthropicMessages);
        Assert.Equal(3, (int)ModelProtocolKind.GoogleGemini);
    }

    [Fact]
    public void Create_WiresEveryProtocol_ToItsKernelClient()
    {
        var cases = new (ModelProtocolKind Protocol, Type Expected, string Endpoint)[]
        {
            (ModelProtocolKind.OpenAiCompatible, typeof(OpenAiCompatibleModelClient), "https://api.example.test/v1"),
            (ModelProtocolKind.OpenAiResponses, typeof(OpenAiResponsesModelClient), "https://api.example.test/v1"),
            (ModelProtocolKind.AnthropicMessages, typeof(AnthropicMessagesModelClient), "https://api.example.test/v1"),
            (ModelProtocolKind.GoogleGemini, typeof(GoogleGeminiModelClient), "https://generativelanguage.googleapis.com/v1beta"),
        };

        foreach (var (protocol, expected, endpoint) in cases)
        {
            var (client, http) = FuFuJiiiModelClientFactory.Create(protocol, endpoint, "test-key", "demo-model");
            using (http)
            using (client as IDisposable)
                Assert.IsType(expected, client);
        }
    }

    [Fact]
    public void Create_BuildsGeminiGenerateContentEndpoint()
    {
        var (client, http) = FuFuJiiiModelClientFactory.Create(
            ModelProtocolKind.GoogleGemini,
            "https://generativelanguage.googleapis.com/v1beta",
            "test-key",
            "gemini-2.5-pro");

        using (http)
        using (var gemini = Assert.IsType<GoogleGeminiModelClient>(client))
            Assert.Equal(
                "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:generateContent",
                gemini.Endpoint);
    }

    [Fact]
    public void Create_RejectsPlainHttpRemoteEndpoints_ButAllowsLoopback()
    {
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelClientFactory.Create(
            ModelProtocolKind.OpenAiCompatible, "http://api.example.test/v1", "test-key", "demo-model"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelClientFactory.Create(
            ModelProtocolKind.GoogleGemini, "http://gemini.example.test/v1beta", "test-key", "demo-model"));

        var (client, http) = FuFuJiiiModelClientFactory.Create(
            ModelProtocolKind.OpenAiCompatible, "http://127.0.0.1:3425/v1", null, "local-model");
        using (http)
        using (client as IDisposable)
            Assert.IsType<OpenAiCompatibleModelClient>(client);
    }

    [Fact]
    public void Create_RejectsUnknownProtocol_WithoutLeakingHttpClient() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FuFuJiiiModelClientFactory.Create(
            (ModelProtocolKind)99, "https://api.example.test/v1", "test-key", "demo-model"));

    [Fact]
    public void ProtocolApiId_AndFeatures_FollowKernelModelApiCatalog()
    {
        foreach (var protocol in Enum.GetValues<ModelProtocolKind>())
        {
            var kind = ModelApi.Find(FuFuJiiiModelClientFactory.ProtocolApiId(protocol));
            Assert.NotNull(kind);
            Assert.Equal(kind!.Features, FuFuJiiiModelClientFactory.ProtocolFeatures(protocol));
        }

        Assert.Equal(ModelApi.GoogleGenerativeAi, FuFuJiiiModelClientFactory.ProtocolApiId(ModelProtocolKind.GoogleGemini));
        Assert.Equal(
            DriverFeatures.Images | DriverFeatures.Reasoning | DriverFeatures.PromptCache,
            FuFuJiiiModelClientFactory.ProtocolFeatures(ModelProtocolKind.GoogleGemini));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FuFuJiiiModelClientFactory.ProtocolApiId((ModelProtocolKind)99));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FuFuJiiiModelClientFactory.ProtocolFeatures((ModelProtocolKind)99));
    }

    [Fact]
    public async Task CatalogAndProbe_RejectPlainHttpRemoteEndpoints_BeforeAnyRequest()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => FuFuJiiiModelClientFactory.FetchModelsAsync(
            ModelProtocolKind.OpenAiCompatible, "http://api.example.test/v1", "test-key"));
        await Assert.ThrowsAsync<ArgumentException>(() => FuFuJiiiModelClientFactory.FetchModelCatalogAsync(
            ModelProtocolKind.GoogleGemini, "http://gemini.example.test/v1beta", "test-key"));

        await Assert.ThrowsAsync<ArgumentException>(() => FuFuJiiiModelClientFactory.ProbeImageInputAsync(
            ModelProtocolKind.GoogleGemini, "http://gemini.example.test/v1beta", "test-key", "gemini-2.5-pro"));
    }

    // ───────────────────────── 目录能力字段与上下文窗口解析 ─────────────────────────

    [Fact]
    public void MinisModelEntry_CatalogHints_AreOptionalAndDefaultToNull()
    {
        var legacyShape = new MinisModelEntry("model-a", "Model A", false);
        Assert.Null(legacyShape.ContextLength);
        Assert.Null(legacyShape.SupportsImages);

        var hinted = new MinisModelEntry("model-b", "Model B", false, 128_000, true);
        Assert.Equal(128_000L, hinted.ContextLength);
        Assert.True(hinted.SupportsImages);
    }

    [Fact]
    public void MinisModelEntry_LegacyJsonWithoutHints_StillDeserializes()
    {
        // StoredModelConnection.Models 已按旧 3 字段形态落盘：新可选字段缺省必须是 null（未知）。
        var legacy = JsonSerializer.Deserialize<MinisModelEntry>(
            """{"ModelId":"m","DisplayName":"M","IsHidden":true}""");
        Assert.NotNull(legacy);
        Assert.Equal("m", legacy!.ModelId);
        Assert.True(legacy.IsHidden);
        Assert.Null(legacy.ContextLength);
        Assert.Null(legacy.SupportsImages);

        var original = new MinisModelEntry("m2", "M2", false, 32_000, false);
        Assert.Equal(original, JsonSerializer.Deserialize<MinisModelEntry>(JsonSerializer.Serialize(original)));
    }

    [Fact]
    public void ToMinisModelEntry_CarriesCatalogContextAndImageHints()
    {
        var entry = new ModelEntry("gemini-2.5-pro", "gemini-2.5-pro", 1_048_576,
            ["low", "high"], "google", ["text", "image"], "high");
        var minis = FuFuJiiiModelClientFactory.ToMinisModelEntry(entry);

        Assert.Equal("gemini-2.5-pro", minis.ModelId);
        Assert.Equal("gemini-2.5-pro", minis.DisplayName);
        Assert.False(minis.IsHidden);
        Assert.Equal(1_048_576L, minis.ContextLength);
        Assert.True(minis.SupportsImages);

        var noHints = FuFuJiiiModelClientFactory.ToMinisModelEntry(new ModelEntry("m", "", null, []));
        Assert.Equal("m", noHints.DisplayName); // DisplayName 空时回退 Id
        Assert.Null(noHints.ContextLength);      // 目录未给出 → 未知
        Assert.Null(noHints.SupportsImages);     // 目录未声明输入模态 → 未知

        var nonPositive = FuFuJiiiModelClientFactory.ToMinisModelEntry(new ModelEntry("z", "Z", 0, []));
        Assert.Null(nonPositive.ContextLength);  // 非正窗口按未知，不喂给压缩阈值
    }

    [Fact]
    public async Task ContextLengthResolver_FromMinisCatalog_IsPureLookup_WithoutNetwork()
    {
        var models = new[]
        {
            new MinisModelEntry("gemini-2.5-pro", "Gemini 2.5 Pro", false, 1_048_576, true),
            new MinisModelEntry("no-window", "No Window", false),
            new MinisModelEntry("zero-window", "Zero Window", false, 0),
        };
        var resolve = FuFuJiiiModelClientFactory.CreateContextLengthResolver(models);

        Assert.Equal(1_048_576L, await resolve("gemini-2.5-pro", CancellationToken.None));
        Assert.Equal(1_048_576L, await resolve("GEMINI-2.5-PRO", CancellationToken.None));          // 大小写兜底
        Assert.Equal(1_048_576L, await resolve("models/gemini-2.5-pro", CancellationToken.None)); // Gemini 资源前缀
        Assert.Null(await resolve("no-window", CancellationToken.None));   // 目录未声明 → 未知
        Assert.Null(await resolve("zero-window", CancellationToken.None)); // 非正长度 → 未知
        Assert.Null(await resolve("unknown-model", CancellationToken.None));
        Assert.Null(await resolve(null, CancellationToken.None));
        Assert.Null(await resolve("  ", CancellationToken.None));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolve("gemini-2.5-pro", cts.Token));
    }

    [Fact]
    public async Task ContextLengthResolver_FromRichCatalog_MatchesKernelModelEntry()
    {
        var catalog = new[]
        {
            new ModelEntry("gpt-x", "GPT X", 128_000, ["high"], "openai", ["text", "image"], "medium"),
            new ModelEntry("no-hint", "No Hint", null, []),
        };
        var resolve = FuFuJiiiModelClientFactory.CreateContextLengthResolver(catalog);

        Assert.Equal(128_000L, await resolve("gpt-x", CancellationToken.None));
        Assert.Null(await resolve("no-hint", CancellationToken.None));
        Assert.Null(await resolve("unknown", CancellationToken.None));
    }

    // ───────────────────────── 429 / 额度耗尽快速失败 ─────────────────────────

    [Fact]
    public void QuotaExhausted429_IsDetected_AndKernelPolicyDoesNotRetry()
    {
        var error = ModelClientErrorMapper.FromStatus(
            HttpStatusCode.TooManyRequests,
            """{"error":{"code":"insufficient_quota","message":"You exceeded your current quota, please check your plan."}}""");

        Assert.Equal(ModelClientErrorKind.RateLimited, error.Kind);
        Assert.Equal(429, error.StatusCode);
        Assert.True(FuFuJiiiModelClientFactory.IsQuotaExhausted(error));
        Assert.True(FuFuJiiiModelClientFactory.IsRateLimited(error));
        // 额度耗尽：内核重试策略判定不可重试 → 客户端直接失败，不空转。
        Assert.False(ModelRetryPolicy.IsRetryable(error));
    }

    [Fact]
    public void Transient429_IsRateLimited_ButOnlyKernelMayRetry()
    {
        var error = ModelClientErrorMapper.FromStatus(
            HttpStatusCode.TooManyRequests,
            """{"error":{"message":"Too many requests, please slow down."}}""");

        Assert.True(FuFuJiiiModelClientFactory.IsRateLimited(error));
        Assert.False(FuFuJiiiModelClientFactory.IsQuotaExhausted(error));
        // 普通限流由内核客户端按退避自行重试；工厂/UI 不得叠加第二次重试。
        Assert.True(ModelRetryPolicy.IsRetryable(error));
    }

    [Fact]
    public void RateLimitHelpers_TolerateNoError()
    {
        Assert.False(FuFuJiiiModelClientFactory.IsQuotaExhausted(null));
        Assert.False(FuFuJiiiModelClientFactory.IsRateLimited(null));
        Assert.False(FuFuJiiiModelClientFactory.IsQuotaExhausted(new InvalidOperationException("boom")));
        Assert.False(FuFuJiiiModelClientFactory.IsRateLimited(new InvalidOperationException("boom")));
    }
}
