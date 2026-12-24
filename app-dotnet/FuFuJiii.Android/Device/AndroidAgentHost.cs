using FuFuCode.Core.Backend;
using FuFuJiii.Android.Storage;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Remote;

namespace FuFuJiii.Android.Device;

// One process owner shared by the foreground service and short-lived views.
// The selected journal is a navigation cursor. Nothing here replays an interrupted action.
internal sealed class AndroidAgentHost(AndroidAppHost host)
{
    private const string OfflineId = "fufujiii-offline-demo";
    private readonly SemaphoreSlim _changing = new(1, 1);
    private readonly object _startupGate = new();
    private Task? _startup;
    private IPureModelClient _model = new FuFuJiiiOfflineDemoModel();
    private HttpClient? _http;
    private Func<string?, CancellationToken, Task<long?>>? _resolve;
    private sealed record Selection(FuFuJiiiAgentSession Session, SessionProject Project, ManagerSandboxPort Sandbox, ProjectCodingSession Coding);
    private volatile Selection? _selected;
    private FuFuJiiiAgentSession? Current => _selected?.Session;
    public string? SessionId => Current?.SessionId;
    public SessionProject? Project => _selected?.Project;
    public ManagerSandboxPort? Sandbox => _selected?.Sandbox;
    public ProjectCodingSession? Coding => _selected?.Coding;
    private int _viewCount;
    public AgentTurnHost Turn { get; } = new();
    public ProposalInbox Approvals { get; } = new();
    public string ModelId { get; private set; } = OfflineId;
    public string Mode => ModelId == OfflineId ? "离线验证" : ModelId;
    public string? Notice { get; private set; }
    public bool UsesTailscale { get; private set; }
    public bool Foreground => Volatile.Read(ref _viewCount) > 0;
    public bool Ready => Current is not null && _changing.CurrentCount != 0;
    public IReadOnlyList<PureAgentMessage> Messages => Current?.Messages ?? [];
    public event Action? Changed;
    public event Action? VisibilityChanged;

    public void ViewVisible(bool visible)
    {
        if (visible) Interlocked.Increment(ref _viewCount);
        else Interlocked.Decrement(ref _viewCount);
        VisibilityChanged?.Invoke();
    }

    public Task InitializeAsync()
    {
        lock (_startupGate) return _startup ??= Task.Run(InitializeCoreAsync);
    }

    private async Task InitializeCoreAsync()
    {
        string? restoreError = null;
        try
        {
            if (host.SecretStore.ReadConnection() is { Active: true } stored)
            {
                var key = host.SecretStore.ReadApiKey() ?? "";
                if (stored.RequiresKey && key.Length == 0)
                    restoreError = "未保存模型密钥，已进入离线模式。请重新连接模型。";
                else await ConnectAsync(stored, key, save: false, rememberKey: false).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { restoreError = $"模型连接未恢复（{ex.GetType().Name}），当前为离线模式。"; }

        try
        {
            await SelectAsync(host.Projects.StartupSession).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Keep the original selection and file. Opening a different session is an explicit action.
#if DEBUG
            // Log method names only. Exception text may include the journal path or conversation data.
            var methods = new System.Diagnostics.StackTrace(ex, false).GetFrames().Take(6)
                .Select(frame => frame.GetMethod()).Select(method => $"{method?.DeclaringType?.Name}.{method?.Name}");
            global::Android.Util.Log.Warn("AgentInit", $"{ex.GetType().Name} {string.Join(" > ", methods)}");
#endif
            Notice = $"无法打开启动会话（{ex.GetType().Name}），原件保留。请从「项目」选择其他对话或新建。";
        }
        if (restoreError is not null) Notice = string.Join("\n", new[] { Notice, restoreError }.Where(s => s != null));
        Changed?.Invoke();
    }

    public Task SelectAsync(string? sessionId, string? newProjectName = null) =>
        SelectCoreAsync(sessionId, newProjectName, null, false, CancellationToken.None);

    public Task ForkAsync(SessionMirror snapshot, bool trustConfirmed, CancellationToken ct) =>
        SelectCoreAsync(null, "交接到手机", snapshot, trustConfirmed, ct);

    private async Task SelectCoreAsync(string? sessionId, string? newProjectName, SessionMirror? mirror,
        bool trustConfirmed, CancellationToken ct)
    {
        await _changing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureIdle();
            var next = await Task.Run(() =>
            {
                var id = mirror is not null ? host.SessionStore.ForkIntoNewProject(mirror, trustConfirmed, ct)
                    : sessionId ?? Guid.NewGuid().ToString("N");
                var project = sessionId is not null ? host.Projects.ForSession(id)
                    : newProjectName is not null ? SessionProjects.Create(newProjectName)
                    : Project ?? host.Projects.Default;
                var path = sessionId is null && mirror is null ? host.SessionStore.CreateLog(id) : host.SessionStore.GetLogPath(id);
                if (!File.Exists(path)) throw new FileNotFoundException("未找到所选会话的日志。", path);
                var sandbox = new ManagerSandboxPort(host.SandboxManager, Guid.ParseExact(id, "N").ToString("D"), project.Id);
                var coding = new ProjectCodingSession(host.GetWorkspace(sandbox), sandbox, Approvals.ConfirmAsync);
                var session = new FuFuJiiiAgentSession(_model, ModelId, host.CreateToolRunner(sandbox), Approvals.ConfirmAsync,
                    sessionId: id, eventLogPath: path, contextLengthResolver: _resolve, coding: coding);
                host.Projects.Select(id, project);
                return new Selection(session, project, sandbox, coding);
            }).ConfigureAwait(false);
            _selected = next;
            host.Remote.ReleaseInactiveShares();
            Turn.ClearNotice();
            Notice = next.Session.RecoveryNotice;
        }
        finally { _changing.Release(); Changed?.Invoke(); }
    }

    public PhoneSessionPeer Share(string expectedId, PhoneShareOptions options)
    {
        var selected = _selected;
        if (selected is null || selected.Session.SessionId != expectedId || !Ready)
            throw new InvalidOperationException("本机会话已变更，请重新选择。");
        return new PhoneSessionPeer(host.LocalHostId, options, selected.Session, selected.Project,
            host.SessionStore, host.DeviceStatus, () => ReferenceEquals(selected, _selected), () => Turn.Running,
            async (text, ct) =>
            {
                await _changing.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(selected, _selected)) throw new UnauthorizedAccessException();
                    if (text is null) { Turn.Stop(); return; }
                    EnsureIdle();
                    Notice = null;
                    // Acknowledgement means accepted. The foreground service owns the turn after this point.
                    _ = Turn.RunAsync(selected.Session, text);
                }
                finally { _changing.Release(); Changed?.Invoke(); }
            });
    }

    public async Task SendAsync(string input)
    {
        Task? work = null;
        await _changing.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureIdle();
            if (host.Reminders.TryHandleCommand(input, DateTimeOffset.Now, out var answer))
            {
                Turn.ClearNotice();
                Notice = answer + (host.Permissions.HasNotifications() ? "" : "\n通知尚未授权。开启通知后可补发到期提醒。");
                return;
            }
            if (Current is null) throw new InvalidOperationException("请先打开或新建会话。");
            Notice = null;
            work = Turn.RunAsync(Current, input);
        }
        finally { _changing.Release(); Changed?.Invoke(); }
        await work.ConfigureAwait(false);
    }

    public async Task ConnectAsync(StoredModelConnection? connection, string key, bool save, bool rememberKey)
    {
        await _changing.WaitAsync().ConfigureAwait(false);
        HttpClient? http = null;
        IPureModelClient? candidate = null;
        try
        {
            EnsureIdle();
            var id = connection?.ModelId ?? OfflineId;
            Func<string?, CancellationToken, Task<long?>>? resolver = null;
            if (connection is null) candidate = new FuFuJiiiOfflineDemoModel();
            else
            {
                var url = FuFuJiiiModelEndpoint.NormalizeBaseUrl(connection.Endpoint, connection.AppendV1Suffix);
                var proxy = connection.RouteThroughTailscale ? await host.Tailscale.CreateModelProxyAsync().ConfigureAwait(false) : null;
                (candidate, http) = FuFuJiiiModelClientFactory.Create(connection.Protocol, url, key, id, proxy: proxy);
                // Use the selected endpoint's catalog only. Do not probe another provider on a chat turn.
                resolver = FuFuJiiiModelClientFactory.CreateContextLengthResolver(connection.Models ?? []);
            }
            if (Current is not null) await Current.UpdateModelClientAsync(candidate, id, resolver).ConfigureAwait(false);
            try
            {
                if (save && connection is null) host.SecretStore.DeactivateConnection();
                if (save && connection is not null) host.SecretStore.SaveConnection(connection, rememberKey ? key : null);
            }
            catch
            {
                if (Current is not null) await Current.UpdateModelClientAsync(_model, ModelId, _resolve).ConfigureAwait(false);
                throw;
            }
            var old = _model;
            var oldHttp = _http;
            (_model, _http, ModelId, _resolve, UsesTailscale) = (candidate, http, id, resolver, connection?.RouteThroughTailscale == true);
            candidate = null;
            http = null;
            (old as IDisposable)?.Dispose();
            oldHttp?.Dispose();
        }
        finally
        {
            (candidate as IDisposable)?.Dispose();
            http?.Dispose();
            _changing.Release();
            Changed?.Invoke();
        }
    }

    private void EnsureIdle()
    {
        if (Turn.Running) throw new InvalidOperationException("请先停止本轮生成或等待回合结束。");
    }
}
