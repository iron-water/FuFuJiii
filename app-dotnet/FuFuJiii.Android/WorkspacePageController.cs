using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using FuFuJiii.Android.Device;
using FuFuJiii.Android.Supervision;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Shizuku;
using FuFuJiii.Core.Supervision;

namespace FuFuJiii.Android;

/// <summary>
/// Full multi-domain Workspace tab controlling all ported C# modules:
/// 1. Debian glibc arm64 Sandbox (on-demand install + cancel + SHA-256/health probes + project Shell execution)
/// 2. Supervision (live foreground service toggle + add/snooze/disable/delete rules)
/// 3. Momentum (commitments + pending verdicts + precedent/violation decisions)
/// 4. Focus &amp; Wellbeing (25m focus session + SQLite atomic backup export)
/// 5. Notification Replies Inbox (local-only replies + mark reviewed)
/// 6. Permissions, Shizuku v13 &amp; Today Screen Usage
/// </summary>
internal sealed partial class WorkspacePageController
{
    private readonly Activity _activity;
    private readonly UiKit _ui;
    private readonly AndroidAppHost _host;

    private TextView _sandboxBadge = null!;
    private TextView _sandboxMeta = null!;
    private TextView _sandboxInfo = null!;
    private EditText _sandboxCmd = null!;
    private Button _sandboxInstallBtn = null!;
    private Button _sandboxCancelBtn = null!;
    private Button _sandboxRunBtn = null!;
    private TextView _sandboxOutput = null!;
    private bool _sandboxInstalling;
    private bool _sandboxCancelRequested;
    private bool _sandboxInstallPreparing;
    private bool _sandboxRunning;
    private CancellationTokenSource? _sandboxInstallCts;
    private CancellationTokenSource? _sandboxRunCts;

    private TextView _supBadge = null!;
    private Button _supToggleBtn = null!;
    private EditText _supTitleInput = null!;
    private EditText _supPkgInput = null!;
    private LinearLayout _supList = null!;

    private TextView _momBadge = null!;
    private EditText _momTitleInput = null!;
    private EditText _momRuleInput = null!;
    private LinearLayout _momList = null!;

    private TextView _focusStatus = null!;
    private Button _focusToggleBtn = null!;
    private TextView _backupStatus = null!;
    private Button _backupBtn = null!;
    private bool _backupBusy;

    private TextView _replyBadge = null!;
    private LinearLayout _replyList = null!;

    private TextView _permSummary = null!;
    private TextView _shizukuSummary = null!;
    private TextView _usageSummary = null!;
    private Button _shizukuAuthBtn = null!;
    private bool _shizukuBusy;

    public ScrollView RootView { get; }

    public WorkspacePageController(Activity activity, UiKit ui, AndroidAppHost host)
    {
        _activity = activity;
        _ui = ui;
        _host = host;
        RootView = BuildView();
        HookWorkspaceAgentEvents();
    }

    private ScrollView BuildView()
    {
        var scroll = new ScrollView(_activity) { FillViewport = true, VerticalScrollBarEnabled = false };
        var body = _ui.Column();
        body.SetPadding(0, _ui.Dp(4), 0, _ui.Dp(12));

        var title = _ui.Label("工作台", 22, _ui.Colors.Ink, TypefaceStyle.Bold);
        var subtitle = _ui.Label("纯 C#/.NET 11 原生宿主 · 沙盒、监督、Momentum、通知回复与 Shizuku", 12.5f, _ui.Colors.Muted);
        body.AddView(title, _ui.FillWidth(0, 2));
        body.AddView(subtitle, _ui.FillWidth(0, 12));

        body.AddView(BuildSandboxCard());
        body.AddView(BuildCodingCard());
        body.AddView(BuildSupervisionCard());
        body.AddView(BuildMomentumCard());
        body.AddView(BuildFocusAndBackupCard());
        body.AddView(BuildNotificationReplyCard());
        body.AddView(BuildPermissionsShizukuUsageCard());

        scroll.AddView(body, new FrameLayout.LayoutParams(-1, -2));
        return scroll;
    }

    private View BuildSandboxCard()
    {
        var card = _ui.Card();
        var header = _ui.Row();
        header.SetGravity(GravityFlags.CenterVertical);
        header.AddView(_ui.Label("Debian / glibc 沙盒（arm64）", 16, _ui.Colors.Ink, TypefaceStyle.Bold),
            new LinearLayout.LayoutParams(0, -2, 1));
        _sandboxBadge = _ui.Badge("检测中");
        header.AddView(_sandboxBadge);
        card.AddView(header, _ui.FillWidth(0, 6));

        _sandboxMeta = _ui.Label("Debian glibc arm64 运行时（按需下载，显式安装）", 12.5f, _ui.Colors.Muted);
        card.AddView(_sandboxMeta, _ui.FillWidth(0, 6));
        _sandboxInfo = _ui.Label("安装前会告知下载与空间需求；运行时不会自动下载。", 12f, _ui.Colors.Muted);
        card.AddView(_sandboxInfo, _ui.FillWidth(0, 10));

        var installRow = _ui.Row();
        _sandboxInstallBtn = _ui.ActionButton("下载并安装运行时", primary: true, onClick: OnInstallSandbox);
        _sandboxInstallBtn.Enabled = false;
        _sandboxCancelBtn = _ui.ActionButton("取消安装", danger: true, onClick: OnCancelSandboxInstall);
        _sandboxCancelBtn.Visibility = ViewStates.Gone;
        installRow.AddView(_sandboxInstallBtn, _ui.Wrap(8));
        installRow.AddView(_sandboxCancelBtn, _ui.Wrap(0));
        card.AddView(installRow, _ui.FillWidth(0, 10));

        _sandboxCmd = _ui.InputBox("项目沙盒内 /bin/sh 命令（需先打开会话并安装运行时）",
            "python3 -c \"import platform,sys; print(sys.version.split()[0], platform.machine())\"");
        card.AddView(_sandboxCmd, _ui.FillWidth(0, 8));

        _sandboxRunBtn = _ui.ActionButton("运行命令", onClick: OnRunSandboxCommand);
        _sandboxRunBtn.Enabled = false;
        card.AddView(_sandboxRunBtn, _ui.Wrap(0));
        card.AddView(_ui.Label("命令在项目工作区中执行，受四档沙盒模式约束。", 12f, _ui.Colors.Muted), _ui.FillWidth(4, 8));

        _sandboxOutput = _ui.Label("尚未执行沙盒命令。", 12.5f, _ui.Colors.Mint);
        _sandboxOutput.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        _sandboxOutput.Background = _ui.Pill(_ui.Colors.Background, 12, _ui.Colors.Hairline);
        _sandboxOutput.SetPadding(_ui.Dp(12), _ui.Dp(10), _ui.Dp(12), _ui.Dp(10));
        card.AddView(_sandboxOutput, _ui.FillWidth());
        return card;
    }

    private View BuildSupervisionCard()
    {
        var card = _ui.Card();
        var header = _ui.Row();
        header.SetGravity(GravityFlags.CenterVertical);
        header.AddView(_ui.Label("本机监督", 16, _ui.Colors.Ink, TypefaceStyle.Bold),
            new LinearLayout.LayoutParams(0, -2, 1));
        _supBadge = _ui.Badge("已关闭");
        header.AddView(_supBadge);
        card.AddView(header, _ui.FillWidth(0, 8));

        _supTitleInput = _ui.InputBox("规则标题（例如：晚上不刷短视频）");
        _supPkgInput = _ui.InputBox("可选受限包名（留空则为任务提醒，例如 com.ss.android.ugc.aweme）");
        card.AddView(_supTitleInput, _ui.FillWidth(0, 6));
        card.AddView(_supPkgInput, _ui.FillWidth(0, 8));

        var actions = _ui.Row();
        _supToggleBtn = _ui.ActionButton("开启监督", primary: true, onClick: OnToggleSupervision);
        var addBtn = _ui.ActionButton("添加规则", onClick: OnAddSupervisionRule);
        actions.AddView(_supToggleBtn, _ui.Wrap(8));
        actions.AddView(addBtn, _ui.Wrap(0));
        card.AddView(actions, _ui.FillWidth(0, 10));

        _supList = _ui.Column();
        card.AddView(_supList, _ui.FillWidth());
        return card;
    }

    private View BuildMomentumCard()
    {
        var card = _ui.Card();
        var header = _ui.Row();
        header.SetGravity(GravityFlags.CenterVertical);
        header.AddView(_ui.Label("Momentum 承诺与判例", 16, _ui.Colors.Ink, TypefaceStyle.Bold),
            new LinearLayout.LayoutParams(0, -2, 1));
        _momBadge = _ui.Badge("0 活跃");
        header.AddView(_momBadge);
        card.AddView(header, _ui.FillWidth(0, 8));

        _momTitleInput = _ui.InputBox("承诺标题（例如：23 点前放下手机）");
        _momRuleInput = _ui.InputBox("承诺规则描述");
        card.AddView(_momTitleInput, _ui.FillWidth(0, 6));
        card.AddView(_momRuleInput, _ui.FillWidth(0, 8));

        var createBtn = _ui.ActionButton("创建自我报告承诺", primary: true, onClick: OnCreateCommitment);
        card.AddView(createBtn, _ui.Wrap(0, 0));

        _momList = _ui.Column();
        card.AddView(_momList, _ui.FillWidth(10, 0));
        return card;
    }

    private View BuildFocusAndBackupCard()
    {
        var card = _ui.Card();
        card.AddView(_ui.Label("专注时段与数据备份", 16, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 6));
        _focusStatus = _ui.Label("当前无活跃专注时段。", 13.5f, _ui.Colors.Muted);
        card.AddView(_focusStatus, _ui.FillWidth(0, 8));

        var row = _ui.Row();
        _focusToggleBtn = _ui.ActionButton("开始 25 分钟专注", primary: true, onClick: OnToggleFocus);
        _backupBtn = _ui.ActionButton("导出 SQLite 备份", onClick: OnExportBackup);
        row.AddView(_focusToggleBtn, _ui.Wrap(8));
        row.AddView(_backupBtn, _ui.Wrap(0));
        card.AddView(row, _ui.FillWidth(0, 6));

        _backupStatus = _ui.Label("数据库：fufujiii_wellbeing.db（支持原子校验备份与失败回滚）", 12f, _ui.Colors.Muted);
        card.AddView(_backupStatus, _ui.FillWidth());
        return card;
    }

    private View BuildNotificationReplyCard()
    {
        var card = _ui.Card();
        var header = _ui.Row();
        header.SetGravity(GravityFlags.CenterVertical);
        header.AddView(_ui.Label("通知回复收件箱（仅存本机）", 16, _ui.Colors.Ink, TypefaceStyle.Bold),
            new LinearLayout.LayoutParams(0, -2, 1));
        _replyBadge = _ui.Badge("0 未审阅");
        header.AddView(_replyBadge);
        card.AddView(header, _ui.FillWidth(0, 6));

        card.AddView(_ui.Label("通知回复正文严格留在机主本机，绝不会发送给模型。", 12f, _ui.Colors.Muted), _ui.FillWidth(0, 8));
        _replyList = _ui.Column();
        card.AddView(_replyList, _ui.FillWidth());
        return card;
    }

    private View BuildPermissionsShizukuUsageCard()
    {
        var card = _ui.Card();
        card.AddView(_ui.Label("设备权限、Shizuku 与今日使用", 16, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 6));
        _permSummary = _ui.Label("加载权限状态中…", 13f, _ui.Colors.Ink);
        _shizukuSummary = _ui.Label("加载 Shizuku 状态中…", 13f, _ui.Colors.Muted);
        _usageSummary = _ui.Label("加载今日屏幕使用中…", 13f, _ui.Colors.Muted);
        card.AddView(_permSummary, _ui.FillWidth(0, 4));
        card.AddView(_shizukuSummary, _ui.FillWidth(0, 4));
        card.AddView(_usageSummary, _ui.FillWidth(0, 10));

        var row1 = _ui.Row();
        row1.AddView(_ui.ActionButton("使用情况权限", onClick: (_, _) => _ = _host.Permissions.OpenCapabilitySettingsAsync("usageAccess")), _ui.Wrap(8));
        row1.AddView(_ui.ActionButton("通知权限", onClick: (_, _) => _ = _host.Permissions.OpenCapabilitySettingsAsync("notifications")), _ui.Wrap(8));
        row1.AddView(_ui.ActionButton("悬浮窗", onClick: (_, _) => _ = _host.Permissions.OpenCapabilitySettingsAsync("overlay")), _ui.Wrap(0));
        card.AddView(row1, _ui.FillWidth(0, 8));

        var row2 = _ui.Row();
        _shizukuAuthBtn = _ui.ActionButton("Shizuku 授权", onClick: OnRequestShizuku);
        row2.AddView(_shizukuAuthBtn, _ui.Wrap(8));
        row2.AddView(_ui.ActionButton("刷新快照", primary: true, onClick: (_, _) => RefreshAll()), _ui.Wrap(0));
        card.AddView(row2, _ui.FillWidth());
        return card;
    }

    public void RefreshAll()
    {
        RefreshCodingUi(forceReloadCheckpoints: true);
        RefreshSandboxUi();
        RefreshSupervisionUi();
        RefreshMomentumUi();
        RefreshFocusUi();
        RefreshRepliesUi();
        RefreshDeviceAndShizukuAsync();
    }

    private void RefreshSandboxUi()
    {
        var status = _host.SandboxManager.GetStatus();
        EnsureRuntimeInstallInfo();
        var isReady = status.State == "ready";
        var canceled = status.State == "error" && string.Equals(status.Error, "install_cancelled", StringComparison.Ordinal);
        var badgeText = status.State switch
        {
            "ready" => "已就绪",
            "installing" => "安装中",
            "notInstalled" => "未安装",
            "installedUnverified" => "待校验",
            "unsupported" => "不支持",
            "error" when canceled => "已取消",
            "error" => "错误",
            _ => status.State,
        };
        _sandboxBadge.Text = badgeText;
        _sandboxBadge.SetTextColor(isReady ? _ui.Colors.Mint : _ui.Colors.Muted);
        _sandboxBadge.Background = _ui.Pill(isReady ? _ui.Colors.AccentSoft : _ui.Colors.SurfaceElevated, 99);
        var versionPart = string.IsNullOrWhiteSpace(status.RuntimeVersion) ? "未安装" : status.RuntimeVersion;
        var errPart = string.IsNullOrWhiteSpace(status.Error) ? "" : $" · 错误 {status.Error}";
        _sandboxMeta.Text = $"Debian glibc arm64 · {badgeText} · 版本 {versionPart} · ABI {status.Abi} · 包数 {status.Packages.Count}{errPart}";
        _sandboxInfo.Text = FormatRuntimeInstallInfo();
        _sandboxInfo.SetTextColor(IsRuntimeSpaceInsufficient() ? _ui.Colors.DangerText : _ui.Colors.Muted);

        var coding = _host.Agent.Coding;
        var port = _host.Agent.Sandbox;
        var hasProjectPort = coding is not null && port is not null
            && string.Equals(coding.ProjectId, port.ProjectId, StringComparison.Ordinal);
        _sandboxInstallBtn.Text = _sandboxInstalling ? "正在下载并安装…"
            : _sandboxInstallPreparing ? "正在读取运行时清单…"
            : status.State == "ready" ? "运行时已就绪"
            : status.State == "installedUnverified" ? "校验并启用运行时"
            : "下载并安装运行时";
        _sandboxInstallBtn.Enabled = !_sandboxInstalling && !_sandboxInstallPreparing && !_sandboxRunning
            && status.Supported && status.State is not ("ready" or "installing");
        _sandboxCancelBtn.Visibility = _sandboxInstalling ? ViewStates.Visible : ViewStates.Gone;
        _sandboxCancelBtn.Enabled = _sandboxInstalling && !_sandboxCancelRequested;
        _sandboxCancelBtn.Text = _sandboxCancelRequested ? "正在取消…" : "取消安装";
        _sandboxCmd.Enabled = !_sandboxInstalling && !_sandboxRunning;
        _sandboxRunBtn.Text = _sandboxRunning ? "执行中…" : "运行命令";
        _sandboxRunBtn.Enabled = !_sandboxInstalling && !_sandboxRunning && isReady && hasProjectPort
            && coding!.Mode != SandboxMode.Plan;
    }

    private async void OnRunSandboxCommand(object? sender, EventArgs e)
    {
        if (_sandboxRunning || _sandboxInstalling) return;
        var status = _host.SandboxManager.GetStatus();
        if (status.State != "ready")
        {
            _sandboxOutput.Text = "运行时尚未就绪：请先点击「下载并安装运行时」。本页不会在执行命令时隐式下载。";
            _sandboxOutput.SetTextColor(_ui.Colors.DangerText);
            return;
        }
        var cmdText = _sandboxCmd.Text?.Trim() ?? "";
        if (cmdText.Length == 0) return;

        // UI 线程捕获当前项目、会话与沙盒端口。
        RefreshCodingUi();
        var coding = _host.Agent.Coding;
        var port = _host.Agent.Sandbox;
        var project = _host.Agent.Project;
        var projectId = project?.Id ?? port?.ProjectId;
        var sessionId = _host.Agent.SessionId;
        if (coding is null || port is null || string.IsNullOrEmpty(projectId)
            || !string.Equals(coding.ProjectId, projectId, StringComparison.Ordinal)
            || !string.Equals(port.ProjectId, projectId, StringComparison.Ordinal))
        {
            _sandboxOutput.Text = "请先打开或新建会话/项目，再运行项目沙盒命令。";
            _sandboxOutput.SetTextColor(_ui.Colors.DangerText);
            return;
        }
        if (coding.Mode == SandboxMode.Plan)
        {
            _sandboxOutput.Text = "规划模式（Plan）禁止运行沙箱命令；请先切换模式。";
            _sandboxOutput.SetTextColor(_ui.Colors.DangerText);
            return;
        }

        var contextVersion = _workspaceContextVersion;
        var cts = new CancellationTokenSource();
        _sandboxRunCts?.Dispose();
        _sandboxRunCts = cts;
        _sandboxRunning = true;
        var projectLabel = string.IsNullOrWhiteSpace(project?.Name) ? "当前项目" : project!.Name;
        _sandboxOutput.Text = $"正在项目沙盒中执行（{projectLabel}）…";
        _sandboxOutput.SetTextColor(_ui.Colors.Muted);
        RefreshSandboxUi();
        try
        {
            var entry = await coding.RunManualAsync(cmdText, cts.Token);
            if (!IsActivityAlive()) return;
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId))
            {
                ShowStaleSandboxResult();
                return;
            }
            var outText = string.IsNullOrEmpty(entry.Output.Text) ? "(无输出)" : entry.Output.Text.TrimEnd();
            var detail = entry.Error is null ? "" : $", error={entry.Error}";
            _sandboxOutput.Text = $"[state={entry.State}, exit={entry.ExitCode?.ToString() ?? "-"}, cleanup={entry.Cleanup}{detail}]\n{outText}";
            _sandboxOutput.SetTextColor(entry.State == "exited" && entry.ExitCode == 0 && entry.Error is null
                ? _ui.Colors.Mint : _ui.Colors.Ink);
        }
        catch (OperationCanceledException)
        {
            if (!IsActivityAlive()) return;
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId))
            {
                ShowStaleSandboxResult();
                return;
            }
            _sandboxOutput.Text = "沙盒命令已取消。";
            _sandboxOutput.SetTextColor(_ui.Colors.Muted);
        }
        catch (Exception ex)
        {
            if (!IsActivityAlive()) return;
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId))
            {
                ShowStaleSandboxResult();
                return;
            }
            _sandboxOutput.Text = "执行失败：" + CodingFriendlyError(ex);
            _sandboxOutput.SetTextColor(_ui.Colors.DangerText);
        }
        finally
        {
            if (ReferenceEquals(_sandboxRunCts, cts))
            {
                _sandboxRunCts = null;
                _sandboxRunning = false;
            }
            cts.Dispose();
            if (IsActivityAlive()) RefreshSandboxUi();
        }
    }

    private void RefreshSupervisionUi()
    {
        var snap = _host.SupervisionStore.GetSnapshot();
        _supBadge.Text = snap.Enabled ? $"运行中 · {snap.Rules.Count} 条" : $"已关闭 · {snap.Rules.Count} 条";
        _supBadge.SetTextColor(snap.Enabled ? _ui.Colors.Mint : _ui.Colors.Muted);
        _supToggleBtn.Text = snap.Enabled ? "关闭监督" : "开启监督";

        _supList.RemoveAllViews();
        if (snap.Rules.Count == 0)
        {
            _supList.AddView(_ui.Label("暂无监督规则，可在上方添加或通过对话由 Agent 提案。", 12.5f, _ui.Colors.Muted));
            return;
        }
        foreach (var rule in snap.Rules)
        {
            var row = _ui.Column();
            row.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 14);
            row.SetPadding(_ui.Dp(12), _ui.Dp(10), _ui.Dp(12), _ui.Dp(10));
            var tag = rule.Kind == "avoidApp" ? $"受限应用 {rule.PackageName}" : "任务提醒";
            var state = rule.Enabled ? "启用" : "停用";
            row.AddView(_ui.Label($"{rule.Title}  [{state}]", 14, _ui.Colors.Ink, TypefaceStyle.Bold));
            row.AddView(_ui.Label($"{tag} · 冷却 {rule.CooldownMinutes} 分钟", 12, _ui.Colors.Muted), _ui.FillWidth(2, 6));

            var btns = _ui.Row();
            btns.AddView(_ui.ActionButton("稍后 15m", onClick: (_, _) =>
            {
                _host.SupervisionStore.ApplyFeedback(Guid.NewGuid().ToString(), "snooze", rule.Id, 15);
                RefreshSupervisionUi();
            }), _ui.Wrap(6));
            btns.AddView(_ui.ActionButton("停用", onClick: (_, _) =>
            {
                _host.SupervisionStore.ApplyFeedback(Guid.NewGuid().ToString(), "disable", rule.Id, null);
                RefreshSupervisionUi();
            }), _ui.Wrap(6));
            btns.AddView(_ui.ActionButton("删除", danger: true, onClick: (_, _) =>
            {
                var next = _host.SupervisionStore.GetSnapshot().Rules.Where(r => r.Id != rule.Id).ToList();
                _host.SupervisionStore.CommitDraft(next);
                RefreshSupervisionUi();
            }), _ui.Wrap(0));
            row.AddView(btns);
            _supList.AddView(row, _ui.FillWidth(0, 8));
        }
    }

    private void OnToggleSupervision(object? sender, EventArgs e)
    {
        var next = !_host.SupervisionStore.GetSnapshot().Enabled;
        try
        {
            _host.SupervisionStore.SetEnabled(next);
            // This switch only syncs supervision state; it must never stop the host's persistent service.
            AndroidSupervisionService.SyncServiceState(_activity, next);
        }
        catch (Exception ex)
        {
            Toast.MakeText(_activity, $"无法更新监督开关：{ex.Message}", ToastLength.Short)?.Show();
        }
        RefreshSupervisionUi();
    }

    private void OnAddSupervisionRule(object? sender, EventArgs e)
    {
        var title = _supTitleInput.Text?.Trim() ?? "";
        var pkg = _supPkgInput.Text?.Trim() ?? "";
        if (title.Length == 0) return;
        try
        {
            var snap = _host.SupervisionStore.GetSnapshot();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var kind = pkg.Length > 0 ? "avoidApp" : "task";
            var rule = new SupervisionRule(Guid.NewGuid().ToString(), title, kind, pkg, now, now + 24L * 3600 * 1000, true, 10);
            var next = snap.Rules.Append(rule).ToList();
            _host.SupervisionStore.CommitDraft(next, snap.RulesVersion);
            _supTitleInput.Text = "";
            _supPkgInput.Text = "";
            RefreshSupervisionUi();
        }
        catch (Exception ex)
        {
            Toast.MakeText(_activity, ex.Message, ToastLength.Short)?.Show();
        }
    }

    private void RefreshMomentumUi()
    {
        var snap = _host.MomentumStore.GetSnapshot();
        var active = snap.Commitments.Where(static c => c.Status == "active").ToList();
        var pending = snap.PendingVerdicts.Where(static p => p.Status == "pending").ToList();
        _momBadge.Text = $"{active.Count} 活跃 · {pending.Count} 待裁决 · {snap.Precedents.Count} 判例";
        _momList.RemoveAllViews();

        foreach (var pv in pending)
        {
            var c = snap.Commitments.FirstOrDefault(x => x.Id == pv.CommitmentId);
            var box = _ui.Column();
            box.Background = _ui.Pill(_ui.Colors.DangerSoft, 14);
            box.SetPadding(_ui.Dp(12), _ui.Dp(10), _ui.Dp(12), _ui.Dp(10));
            box.AddView(_ui.Label($"待裁决：{c?.Title ?? pv.CommitmentId}", 14, _ui.Colors.DangerText, TypefaceStyle.Bold));
            box.AddView(_ui.Label($"来源：{pv.Source}", 12, _ui.Colors.Ink), _ui.FillWidth(2, 6));
            var row = _ui.Row();
            row.AddView(_ui.ActionButton("确立永久判例", primary: true, onClick: (_, _) =>
            {
                _host.MomentumStore.DecideVerdict(Guid.NewGuid().ToString(), pv.Id, "precedent", Guid.NewGuid().ToString(), "机主确认的特殊例外判例");
                RefreshMomentumUi();
            }), _ui.Wrap(8));
            row.AddView(_ui.ActionButton("判定违规并归档", danger: true, onClick: (_, _) =>
            {
                _host.MomentumStore.DecideVerdict(Guid.NewGuid().ToString(), pv.Id, "violation");
                RefreshMomentumUi();
            }), _ui.Wrap(0));
            box.AddView(row);
            _momList.AddView(box, _ui.FillWidth(0, 8));
        }

        if (active.Count == 0 && pending.Count == 0)
        {
            _momList.AddView(_ui.Label("暂无活跃 Momentum 承诺。", 12.5f, _ui.Colors.Muted));
            return;
        }
        foreach (var item in active)
        {
            var box = _ui.Column();
            box.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 14);
            box.SetPadding(_ui.Dp(12), _ui.Dp(10), _ui.Dp(12), _ui.Dp(10));
            box.AddView(_ui.Label(item.Title, 14, _ui.Colors.Ink, TypefaceStyle.Bold));
            box.AddView(_ui.Label(item.RuleText, 12.5f, _ui.Colors.Muted), _ui.FillWidth(2, 6));
            var row = _ui.Row();
            row.AddView(_ui.ActionButton("发起待裁决", onClick: (_, _) =>
            {
                try
                {
                    _host.MomentumStore.RaiseVerdict(Guid.NewGuid().ToString(), item.Id, "manual", ["manual-check"]);
                    RefreshMomentumUi();
                }
                catch (Exception ex) { Toast.MakeText(_activity, ex.Message, ToastLength.Short)?.Show(); }
            }), _ui.Wrap(8));
            row.AddView(_ui.ActionButton("归档", danger: true, onClick: (_, _) =>
            {
                try
                {
                    _host.MomentumStore.ArchiveCommitment(Guid.NewGuid().ToString(), item.Id);
                    RefreshMomentumUi();
                }
                catch (Exception ex) { Toast.MakeText(_activity, ex.Message, ToastLength.Short)?.Show(); }
            }), _ui.Wrap(0));
            box.AddView(row);
            _momList.AddView(box, _ui.FillWidth(0, 8));
        }
    }

    private void OnCreateCommitment(object? sender, EventArgs e)
    {
        var title = _momTitleInput.Text?.Trim() ?? "";
        var rule = _momRuleInput.Text?.Trim() ?? "";
        if (title.Length == 0 || rule.Length == 0)
        {
            Toast.MakeText(_activity, "请输入承诺标题和规则描述。", ToastLength.Short)?.Show();
            return;
        }
        try
        {
            _host.MomentumStore.CreateCommitment(Guid.NewGuid().ToString(), title, rule, "selfReport", []);
            _momTitleInput.Text = "";
            _momRuleInput.Text = "";
            RefreshMomentumUi();
        }
        catch (Exception ex)
        {
            Toast.MakeText(_activity, ex.Message, ToastLength.Short)?.Show();
        }
    }

    private void RefreshFocusUi()
    {
        var snap = _host.WellbeingStore.GetSnapshot();
        if (snap.ActiveFocusSession is { } active)
        {
            var remMin = Math.Max(1, (int)Math.Ceiling(active.RemainingMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 60_000.0));
            _focusStatus.Text = $"专注中：{active.Label}（剩余约 {remMin} 分钟）";
            _focusStatus.SetTextColor(_ui.Colors.Mint);
            _focusToggleBtn.Text = "结束专注";
        }
        else
        {
            _focusStatus.Text = $"当前无活跃专注时段 · 应用限制 {snap.Restrictions.Count} 条";
            _focusStatus.SetTextColor(_ui.Colors.Muted);
            _focusToggleBtn.Text = "开始 25 分钟专注";
        }
    }

    private void OnToggleFocus(object? sender, EventArgs e)
    {
        try
        {
            var snap = _host.WellbeingStore.GetSnapshot();
            if (snap.ActiveFocusSession is not null)
            {
                var stopped = _host.WellbeingStore.StopFocusSession();
                if (stopped is not null) _host.WellbeingDatabase.RecordFocusEvent(stopped, "stopped");
            }
            else
            {
                var started = _host.WellbeingStore.StartFocusSession("深度专注", 25, []);
                _host.WellbeingDatabase.RecordFocusEvent(started, "started");
            }
        }
        catch (Exception ex)
        {
            Toast.MakeText(_activity, $"更新专注时段失败：{ex.Message}", ToastLength.Short)?.Show();
        }
        RefreshFocusUi();
    }

    private async void OnExportBackup(object? sender, EventArgs e)
    {
        if (_backupBusy) return;
        _backupBusy = true;
        _backupBtn.Enabled = false;
        _backupStatus.Text = "正在创建 SQLite 备份…";
        _backupStatus.SetTextColor(_ui.Colors.Muted);
        try
        {
            var dest = await Task.Run(() => _host.WellbeingDatabase.ExportSnapshotBackup());
            if (!IsActivityAlive()) return;
            _backupStatus.Text = $"✓ 已原子导出 SQLite 备份：{System.IO.Path.GetFileName(dest)}";
            _backupStatus.SetTextColor(_ui.Colors.Mint);
        }
        catch (Exception ex)
        {
            if (!IsActivityAlive()) return;
            _backupStatus.Text = $"备份失败：{ex.Message}";
            _backupStatus.SetTextColor(_ui.Colors.DangerText);
        }
        finally
        {
            _backupBusy = false;
            if (IsActivityAlive()) _backupBtn.Enabled = true;
        }
    }

    private void RefreshRepliesUi()
    {
        var items = _host.NotificationReplyStore.ListAll();
        var unreviewed = items.Count(static i => !i.Reviewed);
        _replyBadge.Text = $"{unreviewed} 未审阅 / {items.Count}";
        _replyList.RemoveAllViews();
        if (items.Count == 0)
        {
            _replyList.AddView(_ui.Label("暂无通知快捷回复。", 12.5f, _ui.Colors.Muted));
            return;
        }
        foreach (var item in items.OrderByDescending(static x => x.ReceivedAtMs).Take(10))
        {
            var row = _ui.Row();
            row.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 12);
            row.SetPadding(_ui.Dp(10), _ui.Dp(8), _ui.Dp(10), _ui.Dp(8));
            row.SetGravity(GravityFlags.CenterVertical);
            var col = _ui.Column();
            col.AddView(_ui.Label(item.Text, 13.5f, _ui.Colors.Ink));
            col.AddView(_ui.Label($"{item.RuleTitle} · {(item.Reviewed ? "已审阅" : "未审阅")}", 11.5f, _ui.Colors.Muted));
            row.AddView(col, new LinearLayout.LayoutParams(0, -2, 1));
            if (!item.Reviewed)
            {
                row.AddView(_ui.ActionButton("已阅", onClick: (_, _) =>
                {
                    _host.NotificationReplyStore.MarkReviewed(item.Id);
                    RefreshRepliesUi();
                }));
            }
            _replyList.AddView(row, _ui.FillWidth(0, 6));
        }
    }

    private async void OnRequestShizuku(object? sender, EventArgs e)
    {
        if (_shizukuBusy) return;
        _shizukuBusy = true;
        _shizukuAuthBtn.Enabled = false;
        try
        {
            var snapshot = await _host.Shizuku.RequestPermissionAsync(_activity, CancellationToken.None);
            if (!IsActivityAlive()) return;
            ApplyShizukuSummary(snapshot);
            var message = snapshot.PermissionGranted == true
                ? "Shizuku 授权已允许。"
                : snapshot.State switch
                {
                    "permissionRequired" => "尚未获得 Shizuku 授权，请检查管理器中的授权状态。",
                    "unsupported" => "当前 Shizuku 服务版本不受支持。",
                    "notInstalled" => "未安装 Shizuku 管理器。",
                    "notRunning" => "未检测到运行中的 Shizuku 服务。",
                    "error" => "Shizuku 服务状态异常。",
                    _ => "尚未检测到可用的 Shizuku 授权。",
                };
            Toast.MakeText(_activity, message, ToastLength.Short)?.Show();
        }
        catch (Exception ex)
        {
            if (!IsActivityAlive()) return;
            var reason = ex.Message switch
            {
                "busy" => "Shizuku 正忙，请稍后再试。",
                "timeout" => "等待 Shizuku 确认超时。",
                "unavailable" => "Shizuku 服务暂不可用。",
                _ => ex.Message,
            };
            _shizukuSummary.Text = $"Shizuku 授权请求失败：{reason}";
            Toast.MakeText(_activity, $"Shizuku 授权请求失败：{reason}", ToastLength.Short)?.Show();
        }
        finally
        {
            _shizukuBusy = false;
            if (IsActivityAlive()) _shizukuAuthBtn.Enabled = true;
            RefreshDeviceAndShizukuAsync();
        }
    }

    private void ApplyShizukuSummary(ShizukuSnapshot shz)
    {
        var permission = shz.PermissionGranted switch { true => "已授权", false => "未授权", _ => "未知" };
        _shizukuSummary.Text = $"Shizuku：{shz.State}（管理器={(shz.ManagerInstalled ? "已装" : "未装")}，版本={shz.BackendVersion?.ToString() ?? "-"}，UID={shz.BackendUid?.ToString() ?? "-"}，授权={permission}）";
    }

    private bool IsActivityAlive() => !_activity.IsFinishing && !_activity.IsDestroyed;

    private void RefreshDeviceAndShizukuAsync()
    {
        _ = Task.Run(async () =>
        {
            DeviceStatusSnapshot? dev = null;
            string? devError = null;
            ShizukuSnapshot? shz = null;
            string? shzError = null;
            UsageTodaySnapshot? usage = null;
            string? usageError = null;
            try { dev = await _host.DeviceStatus.GetDeviceStatusAsync().ConfigureAwait(false); }
            catch (Exception ex) { devError = ex.Message; }
            try { shz = await _host.Shizuku.GetStatusAsync().ConfigureAwait(false); }
            catch (Exception ex) { shzError = ex.Message; }
            try { usage = await _host.UsageStats.GetTodayUsageAsync().ConfigureAwait(false); }
            catch (Exception ex) { usageError = ex.Message; }

            if (!IsActivityAlive()) return;
            _activity.RunOnUiThread(() =>
            {
                if (!IsActivityAlive()) return;
                static string Flag(bool v) => v ? "✓" : "✗";
                if (dev is not null)
                    _permSummary.Text = $"权限：使用情况 {Flag(dev.UsageAccessGranted)} · 通知 {Flag(dev.NotificationsGranted)} · 悬浮窗 {Flag(dev.OverlayGranted)} · 精确闹钟 {Flag(dev.ExactAlarmsGranted)}";
                else if (devError is not null)
                    _permSummary.Text = $"权限状态读取失败：{devError}";
                if (shz is not null)
                    ApplyShizukuSummary(shz);
                else if (shzError is not null)
                    _shizukuSummary.Text = $"Shizuku 状态读取失败：{shzError}";
                if (usage is not null)
                {
                    if (!usage.PermissionGranted)
                        _usageSummary.Text = "今日使用：需先授予「使用情况访问权限」。";
                    else
                    {
                        var mins = usage.TotalScreenTimeMs / 60_000;
                        var topStr = string.Join("、", usage.TopApps.Take(3).Select(a => $"{a.Label} {a.ScreenTimeMs / 60_000}m"));
                        _usageSummary.Text = $"今日屏幕使用：{mins} 分钟" + (topStr.Length > 0 ? $"（{topStr}）" : "");
                    }
                }
                else if (usageError is not null)
                    _usageSummary.Text = $"今日使用读取失败：{usageError}";
            });
        });
    }
}
