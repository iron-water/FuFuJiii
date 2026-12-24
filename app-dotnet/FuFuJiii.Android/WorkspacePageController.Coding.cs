using System.Globalization;
using System.Text;
using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Sandbox;

namespace FuFuJiii.Android;

internal sealed partial class WorkspacePageController
{
    private static readonly (SandboxMode Mode, string Label)[] SandboxModes =
    [
        (SandboxMode.Plan, "Plan 规划"),
        (SandboxMode.Manual, "Manual 手动"),
        (SandboxMode.Auto, "Auto 自动"),
        (SandboxMode.Full, "Full 全权"),
    ];

    private sealed record RuntimeInstallInfo(string Version, long DownloadBytes, long RequiredBytes, long? AvailableBytes);

    private AlertDialog? _sandboxInstallDialog;
    private RuntimeInstallInfo? _runtimeInstallInfo;
    private bool _runtimeInstallInfoAttempted;
    private bool _runtimeInstallInfoLoading;
    private Task<RuntimeInstallInfo?>? _runtimeInfoLoadTask;

    private AlertDialog? _codingDialog;
    private TextView _codingBadge = null!;
    private TextView _codingProject = null!;
    private TextView _codingModeHint = null!;
    private readonly Dictionary<SandboxMode, Button> _codingModeButtons = [];
    private TextView _codingHistoryStatus = null!;
    private LinearLayout _codingCheckpointList = null!;
    private Button _codingCheckpointBtn = null!;
    private Button _codingRefreshBtn = null!;
    private bool _codingOpBusy;
    private string? _codingNotice;
    private bool _codingLoadedOnce;
    private string? _codingLoadedContextKey;
    private int _codingLoadVersion;
    private IReadOnlyList<string> _codingCheckpoints = [];
    private string _workspaceContextKey = "";
    private ProjectCodingSession? _workspaceContextCoding;
    private long _workspaceContextVersion;
    private bool _workspaceAgentEventsHooked;
    private volatile bool _workspaceRootDetached;
    private volatile bool _detached;
    private readonly CancellationTokenSource _pageCts = new();
    private int _workspaceRefreshQueued;

    private void HookWorkspaceAgentEvents()
    {
        RootView.ViewAttachedToWindow += (_, _) =>
        {
            if (_detached) return;
            _workspaceRootDetached = false;
            SubscribeWorkspaceAgent();
        };
        RootView.ViewDetachedFromWindow += (_, _) =>
        {
            _workspaceRootDetached = true;
            UnsubscribeWorkspaceAgent();
            Interlocked.Exchange(ref _workspaceRefreshQueued, 0);
            CloseCodingDialog();
            CloseSandboxInstallDialog();
        };
        SubscribeWorkspaceAgent();
    }

    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _workspaceRootDetached = true;
        Interlocked.Exchange(ref _workspaceRefreshQueued, 0);
        UnsubscribeWorkspaceAgent();
        try { _sandboxInstallCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _sandboxRunCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _pageCts.Cancel(); } catch (ObjectDisposedException) { }
        _codingLoadVersion++;
        CloseCodingDialog();
        CloseSandboxInstallDialog();
    }

    private void SubscribeWorkspaceAgent()
    {
        if (_detached || _workspaceAgentEventsHooked) return;
        _host.Agent.Changed += OnAgentChangedForWorkspace;
        _workspaceAgentEventsHooked = true;
    }

    private void UnsubscribeWorkspaceAgent()
    {
        if (!_workspaceAgentEventsHooked) return;
        _host.Agent.Changed -= OnAgentChangedForWorkspace;
        _workspaceAgentEventsHooked = false;
    }

    private bool IsPageAlive() => !_detached && IsActivityAlive();

    private void OnAgentChangedForWorkspace()
    {
        if (_detached || _workspaceRootDetached) return;
        if (!IsPageAlive())
        {
            UnsubscribeWorkspaceAgent();
            return;
        }
        if (Interlocked.Exchange(ref _workspaceRefreshQueued, 1) == 1) return;
        _activity.RunOnUiThread(() =>
        {
            Interlocked.Exchange(ref _workspaceRefreshQueued, 0);
            if (!IsPageAlive() || _workspaceRootDetached) return;
            if (RootView.Visibility != ViewStates.Visible) return;
            RefreshCodingUi();
            RefreshSandboxUi();
        });
    }

    private void EnsureWorkspaceContext()
    {
        var coding = _host.Agent.Coding;
        var projectId = coding?.ProjectId ?? _host.Agent.Project?.Id ?? "";
        var sessionId = _host.Agent.SessionId ?? "";
        var contextKey = projectId + "\n" + sessionId;
        if (string.Equals(_workspaceContextKey, contextKey, StringComparison.Ordinal)
            && ReferenceEquals(_workspaceContextCoding, coding)) return;
        _workspaceContextKey = contextKey;
        _workspaceContextCoding = coding;
        _workspaceContextVersion++;
        if (_sandboxRunning)
        {
            try { _sandboxRunCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (_sandboxOutput is not null)
        {
            _sandboxOutput.Text = "尚未执行沙盒命令。";
            _sandboxOutput.SetTextColor(_ui.Colors.Muted);
        }
        _codingCheckpoints = [];
        _codingNotice = null;
        _codingLoadedContextKey = null;
        _codingLoadedOnce = false;
        _codingLoadVersion++;
        CloseCodingDialog();
    }

    private bool IsWorkspaceContextCurrent(long contextVersion, string projectId, string? sessionId)
    {
        if (!IsPageAlive() || contextVersion != _workspaceContextVersion) return false;
        var coding = _host.Agent.Coding;
        return coding is not null
            && string.Equals(coding.ProjectId, projectId, StringComparison.Ordinal)
            && string.Equals(_host.Agent.Project?.Id, projectId, StringComparison.Ordinal)
            && string.Equals(_host.Agent.SessionId, sessionId, StringComparison.Ordinal);
    }

    private void FinishCodingOperation(string projectId, string? sessionId, long contextVersion)
    {
        _codingOpBusy = false;
        if (!IsPageAlive()) return;
        if (IsWorkspaceContextCurrent(contextVersion, projectId, sessionId))
            RefreshCodingUi(forceReloadCheckpoints: true);
        else
            RefreshCodingUi();
    }

    private void ShowStaleSandboxResult()
    {
        if (!IsPageAlive()) return;
        _sandboxOutput.Text = "会话或项目已切换；旧项目的沙盒命令结果已忽略。";
        _sandboxOutput.SetTextColor(_ui.Colors.Muted);
        Toast.MakeText(_activity, "会话或项目已切换，旧项目的沙盒命令结果已忽略。", ToastLength.Short)?.Show();
    }

    private View BuildCodingCard()
    {
        var card = _ui.Card();
        var header = _ui.Row();
        header.SetGravity(GravityFlags.CenterVertical);
        header.AddView(_ui.Label("项目编码权限与检查点", 16, _ui.Colors.Ink, TypefaceStyle.Bold),
            new LinearLayout.LayoutParams(0, -2, 1));
        _codingBadge = _ui.Badge("未选择项目");
        header.AddView(_codingBadge);
        card.AddView(header, _ui.FillWidth(0, 6));

        _codingProject = _ui.Label("加载当前项目…", 13f, _ui.Colors.Ink);
        card.AddView(_codingProject, _ui.FillWidth(0, 4));
        card.AddView(_ui.Label("四档仅管沙箱域（项目文件/命令）；手机系统变更与运行时安装始终由你确认。选档不持久化，模型不能更改。",
            12f, _ui.Colors.Muted), _ui.FillWidth(0, 8));

        var row1 = _ui.Row();
        var row2 = _ui.Row();
        for (var i = 0; i < SandboxModes.Length; i++)
        {
            var (mode, label) = SandboxModes[i];
            var button = _ui.ActionButton(label, onClick: (_, _) => OnSelectMode(mode));
            button.Enabled = false;
            _codingModeButtons[mode] = button;
            if (i < 2) row1.AddView(button, i == 0 ? _ui.Wrap(8) : _ui.Wrap(0));
            else row2.AddView(button, i == 2 ? _ui.Wrap(8) : _ui.Wrap(0));
        }
        card.AddView(row1, _ui.FillWidth());
        card.AddView(row2, _ui.FillWidth(6, 8));

        _codingModeHint = _ui.Label("模式仅对当前会话生效、不持久化，模型无法更改。", 12.5f, _ui.Colors.Muted);
        card.AddView(_codingModeHint, _ui.FillWidth(0, 10));

        _codingHistoryStatus = _ui.Label("检查点：请先打开会话/项目。", 12.5f, _ui.Colors.Muted);
        card.AddView(_codingHistoryStatus, _ui.FillWidth(0, 6));
        var historyRow = _ui.Row();
        _codingCheckpointBtn = _ui.ActionButton("创建检查点", primary: true, onClick: OnCreateCheckpoint);
        _codingCheckpointBtn.Enabled = false;
        _codingRefreshBtn = _ui.ActionButton("刷新列表", onClick: (_, _) =>
        {
            _codingNotice = null;
            RefreshCodingUi(forceReloadCheckpoints: true);
        });
        _codingRefreshBtn.Enabled = false;
        historyRow.AddView(_codingCheckpointBtn, _ui.Wrap(8));
        historyRow.AddView(_codingRefreshBtn, _ui.Wrap(0));
        card.AddView(historyRow, _ui.FillWidth(0, 8));

        _codingCheckpointList = _ui.Column();
        _codingCheckpointList.AddView(_ui.Label("打开会话/项目后加载检查点。", 12.5f, _ui.Colors.Muted));
        card.AddView(_codingCheckpointList, _ui.FillWidth());
        return card;
    }

    private void RefreshCodingUi(bool forceReloadCheckpoints = false)
    {
        if (_codingBadge is null) return;
        EnsureWorkspaceContext();
        var coding = _host.Agent.Coding;
        var project = _host.Agent.Project;
        if (coding is null)
        {
            _codingBadge.Text = "未打开会话";
            _codingBadge.SetTextColor(_ui.Colors.Muted);
            _codingBadge.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 99);
            _codingProject.Text = "请先在聊天页打开或新建会话/项目。";
            _codingModeHint.Text = "四档模式只作用于当前项目会话；默认 Manual，不持久化，模型无法更改。";
            _codingHistoryStatus.Text = "打开会话后可查看项目检查点。";
            foreach (var (modeOption, _) in SandboxModes)
            {
                var button = _codingModeButtons[modeOption];
                button.Enabled = false;
                ApplyModeButtonStyle(button, false);
            }
            _codingCheckpointBtn.Enabled = false;
            _codingRefreshBtn.Enabled = false;
            _codingCheckpoints = [];
            RenderCheckpointList();
            return;
        }

        var mode = coding.Mode;
        var projectName = string.IsNullOrWhiteSpace(project?.Name) ? "当前项目" : project!.Name;
        _codingProject.Text = $"当前项目：{projectName}（{ShortId(coding.ProjectId)}）";
        _codingBadge.Text = ModeTitle(mode);
        _codingBadge.SetTextColor(_ui.Colors.Mint);
        _codingBadge.Background = _ui.Pill(_ui.Colors.AccentSoft, 99);
        foreach (var (modeOption, _) in SandboxModes)
        {
            var button = _codingModeButtons[modeOption];
            button.Enabled = !_codingOpBusy;
            ApplyModeButtonStyle(button, modeOption == mode);
        }
        _codingModeHint.Text = $"{ModeDescription(mode)}\n模式仅对当前会话生效、不持久化，模型无法更改；手机系统变更与运行时安装始终需要你确认。";

        if (!coding.HasHistory)
        {
            _codingHistoryStatus.Text = "当前安装包没有可用的原生 Git 检查点组件。";
            _codingCheckpointBtn.Enabled = false;
            _codingRefreshBtn.Enabled = false;
            _codingCheckpoints = [];
            RenderCheckpointList();
            return;
        }

        _codingHistoryStatus.Text = _codingNotice
            ?? (_codingOpBusy ? "正在执行检查点操作…" : "原生 Git 检查点可用：项目自带 .git 保持不变，检查点保存在应用私有目录。");
        _codingCheckpointBtn.Enabled = !_codingOpBusy;
        _codingRefreshBtn.Enabled = !_codingOpBusy;
        RenderCheckpointList();
        if (_codingOpBusy) return;
        var contextKey = _workspaceContextKey;
        if (forceReloadCheckpoints || !_codingLoadedOnce
            || !string.Equals(_codingLoadedContextKey, contextKey, StringComparison.Ordinal))
        {
            _codingLoadedOnce = true;
            _codingLoadedContextKey = contextKey;
            StartLoadCheckpoints(coding, coding.ProjectId, _host.Agent.SessionId);
        }
    }

    private static string ModeTitle(SandboxMode mode) => mode switch
    {
        SandboxMode.Plan => "Plan 规划",
        SandboxMode.Manual => "Manual 手动",
        SandboxMode.Auto => "Auto 自动",
        SandboxMode.Full => "Full 全权",
        _ => mode.ToString(),
    };

    private static string ModeDescription(SandboxMode mode) => mode switch
    {
        SandboxMode.Plan => "规划模式（Plan）：只读项目，禁止沙箱写文件与运行命令。",
        SandboxMode.Manual => "手动模式（Manual，默认）：文件写入与命令逐次确认。",
        SandboxMode.Auto => "自动模式（Auto）：项目内文件变更直接执行；命令仍需逐次确认。",
        SandboxMode.Full => "全权模式（Full）：沙箱内项目文件变更与命令直接执行；手机系统变更与运行时安装仍需你确认。",
        _ => "",
    };

    private void ApplyModeButtonStyle(Button button, bool selected)
    {
        button.Background = _ui.Pill(selected ? _ui.Colors.Mint : _ui.Colors.AccentSoft, 99);
        button.SetTextColor(selected ? _ui.Colors.MintDark : _ui.Colors.Ink);
    }

    private void OnSelectMode(SandboxMode mode)
    {
        if (_codingOpBusy) return;
        EnsureWorkspaceContext();
        _codingNotice = null;
        var coding = _host.Agent.Coding;
        if (coding is null)
        {
            Toast.MakeText(_activity, "请先打开或新建会话/项目，再选择沙箱模式。", ToastLength.Short)?.Show();
            return;
        }
        if (coding.Mode == mode)
        {
            RefreshCodingUi();
            return;
        }
        if (mode == SandboxMode.Full)
        {
            ShowFullModeWarning(coding);
            return;
        }
        try
        {
            coding.Mode = mode;
        }
        catch (Exception ex)
        {
            Toast.MakeText(_activity, "无法切换沙箱模式：" + CodingFriendlyError(ex), ToastLength.Short)?.Show();
            return;
        }
        RefreshCodingUi();
        RefreshSandboxUi();
        Toast.MakeText(_activity, $"已切换到{ModeTitle(mode)}（仅当前会话，不持久化）。", ToastLength.Short)?.Show();
    }

    private void ShowFullModeWarning(ProjectCodingSession coding)
    {
        EnsureWorkspaceContext();
        var projectId = coding.ProjectId;
        var sessionId = _host.Agent.SessionId;
        var contextVersion = _workspaceContextVersion;
        if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId))
        {
            Toast.MakeText(_activity, "当前会话或项目已切换，请重新选择。", ToastLength.Short)?.Show();
            return;
        }
        CloseCodingDialog();
        var builder = new AlertDialog.Builder(_activity)!;
        builder.SetTitle("切换到 Full 全权模式？");
        builder.SetMessage(
            "Full 模式下，模型可直接修改项目文件并在沙箱内运行命令，无需逐次确认；请确认你信任当前会话。\n\n" +
            "安全提示：PRoot 沙箱与应用共享同一 Android UID 与网络（可联网），不保证强安全隔离；命令输出会回传给模型，且同 UID 可访问的资源不受强隔离保护。\n\n" +
            "手机系统变更（权限、设置等）与运行时安装在任何模式下始终需要你确认。此选择仅对当前会话生效、不持久化，模型无法自行更改。");
        builder.SetNegativeButton("取消", (_, _) => { });
        builder.SetPositiveButton("我已知晓并切换", (_, _) =>
        {
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId))
            {
                Toast.MakeText(_activity, "当前会话或项目已切换，未切换模式。", ToastLength.Short)?.Show();
                return;
            }
            try
            {
                coding.Mode = SandboxMode.Full;
                RefreshCodingUi();
                RefreshSandboxUi();
                Toast.MakeText(_activity, "已切换到 Full 全权模式（仅当前会话，不持久化）。", ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                Toast.MakeText(_activity, "无法切换沙箱模式：" + CodingFriendlyError(ex), ToastLength.Short)?.Show();
            }
        });
        TrackCodingDialog(builder.Create()!);
    }

    private void TrackCodingDialog(AlertDialog dialog)
    {
        CloseCodingDialog();
        _codingDialog = dialog;
        dialog.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(_codingDialog, dialog)) _codingDialog = null;
        };
        dialog.Show();
    }

    private void CloseCodingDialog()
    {
        var dialog = _codingDialog;
        _codingDialog = null;
        if (dialog is null) return;
        dialog.Dismiss();
        dialog.Dispose();
    }

    private void StartLoadCheckpoints(ProjectCodingSession coding, string projectId, string? sessionId)
    {
        var contextVersion = _workspaceContextVersion;
        var loadVersion = ++_codingLoadVersion;
        _ = LoadCheckpointsAsync(coding, projectId, sessionId, contextVersion, loadVersion);
    }

    private async Task LoadCheckpointsAsync(ProjectCodingSession coding, string projectId, string? sessionId,
        long contextVersion, int loadVersion)
    {
        IReadOnlyList<string> items;
        try
        {
            items = await coding.ListCheckpointsAsync(_pageCts.Token);
        }
        catch (Exception ex)
        {
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId) || loadVersion != _codingLoadVersion) return;
            _codingCheckpoints = [];
            _codingNotice = "读取检查点失败：" + CodingFriendlyError(ex);
            _codingHistoryStatus.Text = _codingNotice;
            RenderCheckpointList();
            return;
        }
        if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId) || loadVersion != _codingLoadVersion) return;
        _codingCheckpoints = items;
        RenderCheckpointList();
    }

    private void RenderCheckpointList()
    {
        if (_codingCheckpointList is null) return;
        var list = _codingCheckpointList;
        list.RemoveAllViews();
        var coding = _host.Agent.Coding;
        if (coding is null)
        {
            list.AddView(_ui.Label("请先打开会话/项目。", 12.5f, _ui.Colors.Muted));
            return;
        }
        if (!coding.HasHistory)
        {
            list.AddView(_ui.Label("当前安装包没有可用的原生 Git 检查点组件。", 12.5f, _ui.Colors.Muted));
            return;
        }
        if (_codingCheckpoints.Count == 0)
        {
            list.AddView(_ui.Label("暂无检查点。点击「创建检查点」保存当前项目现场。", 12.5f, _ui.Colors.Muted));
            return;
        }

        const int maxVisible = 6;
        var visible = Math.Min(maxVisible, _codingCheckpoints.Count);
        for (var i = 0; i < visible; i++)
        {
            var checkpointId = _codingCheckpoints[i];
            var row = _ui.Column();
            row.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 12);
            row.SetPadding(_ui.Dp(10), _ui.Dp(8), _ui.Dp(10), _ui.Dp(8));
            row.AddView(_ui.Label($"{(i == 0 ? "最新 · " : "")}检查点 {ShortId(checkpointId)}", 13f, _ui.Colors.Ink, TypefaceStyle.Bold));
            var buttons = _ui.Row();
            var compare = _ui.ActionButton("预览比较", onClick: async (_, _) => await PreviewCompareAsync(checkpointId));
            compare.Enabled = !_codingOpBusy;
            var restore = _ui.ActionButton("还原", danger: true, onClick: (_, _) => ShowRestoreConfirmDialog(checkpointId));
            restore.Enabled = !_codingOpBusy && coding.Mode != SandboxMode.Plan;
            buttons.AddView(compare, _ui.Wrap(8, 6));
            buttons.AddView(restore, _ui.Wrap(0, 6));
            row.AddView(buttons);
            if (coding.Mode == SandboxMode.Plan)
                row.AddView(_ui.Label("规划模式（Plan）禁止还原项目文件。", 11.5f, _ui.Colors.Muted), _ui.FillWidth(4, 0));
            list.AddView(row, _ui.FillWidth(0, 6));
        }
        if (_codingCheckpoints.Count > maxVisible)
            list.AddView(_ui.Label($"…仅显示最近 {maxVisible} 个检查点（共 {_codingCheckpoints.Count} 个）", 11.5f, _ui.Colors.Muted),
                _ui.FillWidth(0, 4));
    }

    private async void OnCreateCheckpoint(object? sender, EventArgs e)
    {
        if (_codingOpBusy) return;
        EnsureWorkspaceContext();
        var coding = _host.Agent.Coding;
        if (coding is null)
        {
            Toast.MakeText(_activity, "请先打开或新建会话/项目。", ToastLength.Short)?.Show();
            return;
        }
        if (!coding.HasHistory)
        {
            Toast.MakeText(_activity, "当前安装包没有可用的原生 Git 检查点组件。", ToastLength.Short)?.Show();
            return;
        }
        var projectId = coding.ProjectId;
        var sessionId = _host.Agent.SessionId;
        var contextVersion = _workspaceContextVersion;
        _codingNotice = null;
        _codingOpBusy = true;
        RefreshCodingUi();
        try
        {
            var id = await coding.CheckpointAsync(_pageCts.Token);
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId)) return;
            var message = $"已创建检查点 {ShortId(id)}。";
            _codingNotice = message;
            _codingHistoryStatus.Text = message;
            Toast.MakeText(_activity, message, ToastLength.Short)?.Show();
        }
        catch (Exception ex)
        {
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId)) return;
            var message = "创建检查点失败：" + CodingFriendlyError(ex);
            _codingNotice = message;
            _codingHistoryStatus.Text = message;
            Toast.MakeText(_activity, message, ToastLength.Long)?.Show();
        }
        finally
        {
            FinishCodingOperation(projectId, sessionId, contextVersion);
        }
    }

    private async Task PreviewCompareAsync(string checkpointId)
    {
        if (_codingOpBusy) return;
        EnsureWorkspaceContext();
        var coding = _host.Agent.Coding;
        if (coding is null || !coding.HasHistory)
        {
            Toast.MakeText(_activity, "当前没有可用的项目检查点组件。", ToastLength.Short)?.Show();
            return;
        }
        if (!_codingCheckpoints.Contains(checkpointId))
        {
            Toast.MakeText(_activity, "检查点列表已变化，请刷新后重试。", ToastLength.Short)?.Show();
            return;
        }
        var projectId = coding.ProjectId;
        var sessionId = _host.Agent.SessionId;
        var contextVersion = _workspaceContextVersion;
        _codingNotice = null;
        _codingOpBusy = true;
        RefreshCodingUi();
        string? currentId = null;
        string? diff = null;
        Exception? error = null;
        try
        {
            currentId = await coding.CheckpointAsync(_pageCts.Token);
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId)) return;
            diff = await coding.DiffAsync(currentId, checkpointId, _pageCts.Token);
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId)) return;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            FinishCodingOperation(projectId, sessionId, contextVersion);
        }
        if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId)) return;
        if (error is not null)
        {
            var message = "预览比较失败：" + CodingFriendlyError(error);
            _codingNotice = message;
            _codingHistoryStatus.Text = message;
            Toast.MakeText(_activity, message, ToastLength.Long)?.Show();
            return;
        }
        ShowCodingDiffDialog(checkpointId, diff ?? "");
    }

    private void ShowCodingDiffDialog(string checkpointId, string diff)
    {
        var content = _ui.Column();
        content.SetPadding(_ui.Dp(4), _ui.Dp(4), _ui.Dp(4), _ui.Dp(4));
        content.AddView(_ui.Label($"当前现场 → 检查点 {ShortId(checkpointId)}（还原将产生的差异）", 12.5f, _ui.Colors.Muted),
            _ui.FillWidth(0, 6));
        const int maxChars = 16000;
        var shown = string.IsNullOrEmpty(diff) ? "（当前现场与该检查点无文件差异）" : diff;
        if (shown.Length > maxChars)
            shown = shown[..maxChars] + $"\n…差异过长，已截断（仅显示前 {maxChars} 个字符）";
        var text = _ui.Label(shown, 11.5f, _ui.Colors.Ink);
        text.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        text.SetTextIsSelectable(true);
        var scroll = new ScrollView(_activity);
        scroll.AddView(text, new FrameLayout.LayoutParams(-1, -2));
        var maxHeight = _ui.Dp(340);
        var metrics = _activity.Resources?.DisplayMetrics;
        if (metrics is not null && metrics.HeightPixels > 0)
            maxHeight = Math.Min(maxHeight, (int)(metrics.HeightPixels * 0.55f));
        scroll.LayoutParameters = new LinearLayout.LayoutParams(-1, maxHeight);
        content.AddView(scroll, _ui.FillWidth());

        var builder = new AlertDialog.Builder(_activity)!;
        builder.SetTitle($"差异预览 · {ShortId(checkpointId)}");
        builder.SetView(content);
        builder.SetNegativeButton("关闭", (_, _) => { });
        TrackCodingDialog(builder.Create()!);
    }

    private void ShowRestoreConfirmDialog(string checkpointId)
    {
        if (_codingOpBusy) return;
        EnsureWorkspaceContext();
        var coding = _host.Agent.Coding;
        if (coding is null || !coding.HasHistory)
        {
            Toast.MakeText(_activity, "当前没有可用的项目检查点组件。", ToastLength.Short)?.Show();
            return;
        }
        if (coding.Mode == SandboxMode.Plan)
        {
            Toast.MakeText(_activity, "规划模式（Plan）禁止还原项目文件。", ToastLength.Short)?.Show();
            return;
        }
        if (!_codingCheckpoints.Contains(checkpointId))
        {
            Toast.MakeText(_activity, "检查点列表已变化，请刷新后重试。", ToastLength.Short)?.Show();
            return;
        }
        var projectId = coding.ProjectId;
        var sessionId = _host.Agent.SessionId;
        var contextVersion = _workspaceContextVersion;
        var builder = new AlertDialog.Builder(_activity)!;
        builder.SetTitle("确认还原项目文件");
        builder.SetMessage($"将把当前项目文件还原到检查点 {ShortId(checkpointId)}。\n\n" +
            "还原前会自动把当前现场保存为新检查点；对话记录保留；不会修改或删除项目自带的真实 .git 仓库。\n\n" +
            "建议先用「预览比较」核对差异。是否继续？");
        builder.SetNegativeButton("取消", (_, _) => { });
        builder.SetPositiveButton("确认还原", (_, _) =>
        {
            _ = PerformRestoreAsync(coding, projectId, sessionId, contextVersion, checkpointId);
        });
        TrackCodingDialog(builder.Create()!);
    }

    private async Task PerformRestoreAsync(ProjectCodingSession coding, string projectId, string? sessionId,
        long contextVersion, string checkpointId)
    {
        if (_codingOpBusy) return;
        if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId))
        {
            Toast.MakeText(_activity, "当前会话或项目已切换，已取消还原。", ToastLength.Short)?.Show();
            return;
        }
        if (!coding.HasHistory || coding.Mode == SandboxMode.Plan) return;
        _codingNotice = null;
        _codingOpBusy = true;
        RefreshCodingUi();
        try
        {
            await coding.RestoreAsync(checkpointId, _pageCts.Token);
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId)) return;
            var message = $"已还原到检查点 {ShortId(checkpointId)}；还原前的现场已自动保存。";
            _codingNotice = message;
            _codingHistoryStatus.Text = message;
            Toast.MakeText(_activity, message, ToastLength.Short)?.Show();
        }
        catch (Exception ex)
        {
            if (!IsWorkspaceContextCurrent(contextVersion, projectId, sessionId)) return;
            var message = "还原失败：" + CodingFriendlyError(ex);
            _codingNotice = message;
            _codingHistoryStatus.Text = message;
            Toast.MakeText(_activity, message, ToastLength.Long)?.Show();
        }
        finally
        {
            FinishCodingOperation(projectId, sessionId, contextVersion);
        }
    }

    private static string ShortId(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "-";
        return value.Length <= 10 ? value : value[..10];
    }

    private void EnsureRuntimeInstallInfo()
    {
        if (_runtimeInstallInfoAttempted || _runtimeInstallInfoLoading) return;
        _ = LoadRuntimeInstallInfoForUiAsync();
    }

    private async Task LoadRuntimeInstallInfoForUiAsync()
    {
        await EnsureRuntimeInstallInfoAsync();
        if (!IsPageAlive()) return;
        _activity.RunOnUiThread(() =>
        {
            if (IsPageAlive()) RefreshSandboxUi();
        });
    }

    private async Task EnsureRuntimeInstallInfoAsync()
    {
        if (_runtimeInstallInfoAttempted) return;
        _runtimeInstallInfoLoading = true;
        try
        {
            var task = _runtimeInfoLoadTask ??= Task.Run(LoadRuntimeInstallInfo);
            _runtimeInstallInfo = await task;
            _runtimeInstallInfoAttempted = true;
        }
        finally
        {
            _runtimeInstallInfoLoading = false;
        }
    }

    private RuntimeInstallInfo? LoadRuntimeInstallInfo()
    {
        try
        {
            using var stream = _activity.Assets?.Open("sandbox/runtime.json");
            if (stream is null) return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var manifest = RuntimeManifest.Parse(Encoding.UTF8.GetString(ms.ToArray()));
            if (manifest.SchemaVersion != 2) return null;
            var download = manifest.Archives.Sum(static archive => archive.CompressedBytes);
            long required;
            long? available = null;
            try
            {
                using var stat = new global::Android.OS.StatFs(_activity.FilesDir!.AbsolutePath);
                required = manifest.RequiredFreeBytes(stat.BlockSizeLong);
                available = stat.AvailableBytes;
            }
            catch
            {
                required = manifest.RequiredFreeBytes(4096);
            }
            return new RuntimeInstallInfo(manifest.Version, download, required, available);
        }
        catch
        {
            return null;
        }
    }

    private string FormatRuntimeInstallInfo()
    {
        if (_runtimeInstallInfo is { } info)
        {
            if (info.DownloadBytes > 0 && info.RequiredBytes > 0)
            {
                var available = info.AvailableBytes is long bytes ? $" · 当前可用约 {FormatBytes(bytes)}" : "";
                return $"按需下载约 {FormatBytes(info.DownloadBytes)} · 安装至少需可用空间约 {FormatBytes(info.RequiredBytes)}{available}";
            }
            return $"运行时版本 {info.Version}：需网络按需下载并校验清单、哈希与空间。";
        }
        if (_runtimeInstallInfoLoading) return "正在读取运行时清单与空间需求…";
        return "运行时按需下载并校验清单、哈希与空间；安装前会告知下载与空间需求。";
    }

    private bool IsRuntimeSpaceInsufficient() =>
        _runtimeInstallInfo is { RequiredBytes: > 0, AvailableBytes: long available } info
        && available < info.RequiredBytes;

    private async void OnInstallSandbox(object? sender, EventArgs e)
    {
        if (_sandboxInstalling || _sandboxInstallPreparing || _sandboxRunning) return;
        var status = _host.SandboxManager.GetStatus();
        if (status.State == "ready")
        {
            _sandboxOutput.Text = $"运行时已就绪：{status.RuntimeVersion ?? "未知版本"}；无需重复安装。";
            _sandboxOutput.SetTextColor(_ui.Colors.Mint);
            return;
        }
        if (status.State == "unsupported" || !status.Supported)
        {
            _sandboxOutput.Text = "当前设备架构或系统版本不支持 Debian arm64 沙盒运行时。";
            _sandboxOutput.SetTextColor(_ui.Colors.DangerText);
            return;
        }
        if (_runtimeInstallInfo is null && !_runtimeInstallInfoAttempted)
        {
            _sandboxInstallPreparing = true;
            RefreshSandboxUi();
            try { await EnsureRuntimeInstallInfoAsync(); }
            finally
            {
                _sandboxInstallPreparing = false;
                if (IsPageAlive()) RefreshSandboxUi();
            }
            if (!IsPageAlive() || _sandboxInstalling) return;
        }
        ShowSandboxInstallConfirmDialog(_host.SandboxManager.GetStatus());
    }

    private void OnCancelSandboxInstall(object? sender, EventArgs e)
    {
        if (!_sandboxInstalling || _sandboxCancelRequested) return;
        var cts = _sandboxInstallCts;
        if (cts is null) return;
        _sandboxCancelRequested = true;
        _sandboxOutput.Text = "正在取消安装…";
        _sandboxOutput.SetTextColor(_ui.Colors.Muted);
        RefreshSandboxUi();
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void ShowSandboxInstallConfirmDialog(SandboxStatus status)
    {
        CloseSandboxInstallDialog();
        var verifying = status.State == "installedUnverified";
        var builder = new AlertDialog.Builder(_activity)!;
        builder.SetTitle(verifying ? "校验并启用沙盒运行时" : "下载并安装沙盒运行时");
        builder.SetMessage(BuildSandboxInstallPrompt(status));
        builder.SetNegativeButton("取消", (_, _) => { });
        builder.SetPositiveButton(verifying ? "开始校验" : "开始下载安装", (_, _) => StartSandboxInstall());
        var dialog = builder.Create()!;
        dialog.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(_sandboxInstallDialog, dialog)) _sandboxInstallDialog = null;
        };
        _sandboxInstallDialog = dialog;
        dialog.Show();
    }

    private void CloseSandboxInstallDialog()
    {
        var dialog = _sandboxInstallDialog;
        _sandboxInstallDialog = null;
        if (dialog is null) return;
        dialog.Dismiss();
        dialog.Dispose();
    }

    private string BuildSandboxInstallPrompt(SandboxStatus status)
    {
        var lines = new List<string>
        {
            status.State == "installedUnverified"
                ? "检测到已下载的运行时，将先执行完整校验与健康探针。"
                : "本页不会在运行时自动下载；需要你确认后才开始按需下载与安装。",
            "",
            "Debian glibc arm64 运行时（安装到应用私有目录，不覆盖项目工作区）：",
        };
        if (_runtimeInstallInfo is { DownloadBytes: > 0, RequiredBytes: > 0 } info)
        {
            lines.Add($"· 需从网络按需下载：约 {FormatBytes(info.DownloadBytes)}（先校验 SHA-256 再解包）");
            lines.Add($"· 安装至少需要可用空间：约 {FormatBytes(info.RequiredBytes)}");
            if (info.AvailableBytes is long available)
            {
                lines.Add($"· 当前内部存储可用：约 {FormatBytes(available)}");
                if (available < info.RequiredBytes)
                    lines.Add("· 当前可用空间低于安装需求，安装可能因空间不足而失败。");
            }
        }
        else
        {
            lines.Add("· 将从网络按需下载 Debian glibc arm64 运行时并校验清单与哈希");
            lines.Add("· 解包需要足够的可用存储空间（安装时会检查磁盘空间）");
        }
        lines.Add("");
        lines.Add("安装期间可随时取消；取消不会保留不完整的运行时。安装属于系统级变更，任何模式下都需要你在此确认。");
        return string.Join("\n", lines);
    }

    private void StartSandboxInstall()
    {
        if (_sandboxInstalling) return;
        var manager = _host.SandboxManager;
        var cts = new CancellationTokenSource();
        _sandboxInstallCts = cts;
        _sandboxInstalling = true;
        _sandboxCancelRequested = false;
        _sandboxOutput.Text = "正在下载并安装 Debian glibc arm64 运行时（可点击「取消安装」）…";
        _sandboxOutput.SetTextColor(_ui.Colors.Muted);
        RefreshSandboxUi();
        _ = RunSandboxInstallAsync(manager, cts);
    }

    private async Task RunSandboxInstallAsync(SandboxManagerCore manager, CancellationTokenSource cts)
    {
        SandboxStatus? installed = null;
        Exception? error = null;
        var canceled = false;
        try
        {
            installed = await Task.Run(() => manager.InstallRuntime(cts.Token), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            if (ReferenceEquals(_sandboxInstallCts, cts))
            {
                _sandboxInstallCts = null;
                _sandboxInstalling = false;
                _sandboxCancelRequested = false;
            }
            cts.Dispose();
        }
        if (!IsPageAlive()) return;
        _activity.RunOnUiThread(() =>
        {
            if (!IsPageAlive()) return;
            if (canceled)
            {
                _sandboxOutput.Text = "已取消安装；未保留不完整的运行时。";
                _sandboxOutput.SetTextColor(_ui.Colors.Muted);
            }
            else if (error is not null)
            {
                _sandboxOutput.Text = "安装失败：" + SandboxFriendlyError(error);
                _sandboxOutput.SetTextColor(_ui.Colors.DangerText);
            }
            else if (installed is not null)
            {
                _sandboxOutput.Text = $"✓ 已安装并校验运行时：{installed.RuntimeVersion ?? "未知版本"}\n{ProbeSummary(installed)}";
                _sandboxOutput.SetTextColor(_ui.Colors.Mint);
            }
            RefreshSandboxUi();
            RefreshCodingUi();
        });
    }

    private static string ProbeSummary(SandboxStatus status)
    {
        var isDebian = status.RuntimeVersion?.StartsWith("debian-", StringComparison.OrdinalIgnoreCase) == true;
        var packages = status.Packages.Count > 0 ? $"{status.Packages.Count} 个软件包" : "未报告软件包";
        return isDebian
            ? $"Debian glibc arm64 健康探针通过（Shell、Python glibc、Git）· {packages}"
            : $"运行时健康探针通过（Shell、Python）· {packages}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        var kib = bytes / 1024.0;
        if (kib < 1024) return kib.ToString("0.#", CultureInfo.InvariantCulture) + " KiB";
        var mib = kib / 1024.0;
        if (mib < 1024) return mib.ToString("0.##", CultureInfo.InvariantCulture) + " MiB";
        return (mib / 1024.0).ToString("0.##", CultureInfo.InvariantCulture) + " GiB";
    }

    private static string SandboxFriendlyError(Exception error)
    {
        if (error is SandboxException sandbox) return SandboxCodeText(sandbox.Code, sandbox.Message);
        if (error is OperationCanceledException) return "操作已取消。";
        return "沙盒操作未完成，请稍后重试。";
    }

    private static string SandboxCodeText(string code, string? message)
    {
        var text = code switch
        {
            "unsupported_abi" or "unsupported_sdk" => "当前设备架构或系统版本不支持 Debian arm64 沙盒运行时。",
            "install_in_progress" => "已有安装正在进行，请等待完成或先取消。",
            "insufficient_storage" => "可用存储空间不足，请清理空间后重试。",
            "install_cancelled" => "安装已取消。",
            "runtime_download_failed" => "下载运行时失败，请检查网络连接后重试。",
            "runtime_download_timeout" => "下载运行时超时，请检查网络后重试。",
            "runtime_redirect_rejected" or "archive_hash_mismatch" or "archive_length_mismatch"
                or "archive_too_many_entries" or "archive_budget_exceeded" or "archive_truncated"
                or "archive_invalid_entry" or "archive_unsafe_link" or "archive_unsafe_path"
                or "archive_unsafe_symlink_ancestor" or "archive_unsupported_entry_type"
                or "asset_too_large" => "运行时下载或解包校验失败，已拒绝不完整或不安全的安装。",
            "runtime_health_failed" => "运行时健康探针未通过，未启用该运行时。",
            "runtime_probe_required" => "运行时必须先通过健康探针才能启用。",
            "runtime_version_conflict" or "runtime_too_large" or "runtime_unsafe_directory"
                or "invalid_runtime_manifest" => "运行时版本、清单或目录约束不符合要求。",
            "missing_runtime_binary_manifest" or "missing_runtime_binary" or "binary_hash_mismatch"
                or "missing_launcher" or "missing_native_dir" or "launcher_hash_mismatch" =>
                "随包运行时清单或原生组件校验失败。",
            "runtime_write_failed" or "storage_error" => "写入本机存储失败，请检查可用空间后重试。",
            "runtime_not_ready" => "沙盒运行时尚未就绪，请先显式安装并校验。",
            "sandbox_busy" => "沙盒任务队列已满，请稍后重试。",
            "invalid_workspace" or "invalid_cwd" => "项目工作区或工作目录无效。",
            "invalid_argv" or "invalid_timeout" or "invalid_execution_id" => "命令参数无效。",
            "execution_id_conflict" or "execution_not_found" => "执行记录不存在或标识冲突。",
            "ledger_corrupt" or "ledger_full" or "ledger_too_large" => "沙盒执行账本异常。",
            "spawn_failed" => "无法启动沙盒进程。",
            _ => "",
        };
        if (text.Length > 0) return text;
        if (!string.IsNullOrWhiteSpace(message) && message != code) return message;
        return string.IsNullOrEmpty(code) ? "沙盒操作未完成。" : $"沙盒操作未完成（{code}）。";
    }

    private static string CodingFriendlyError(Exception error) => error switch
    {
        SandboxException sandbox => SandboxFriendlyError(sandbox),
        OperationCanceledException => "操作已取消。",
        InvalidOperationException or NotSupportedException or ArgumentException => error.Message,
        UnauthorizedAccessException => "无法访问项目或检查点目录，请检查权限。",
        IOException when error.Message.Contains("检查点", StringComparison.Ordinal)
            || error.Message.Contains("工作区", StringComparison.Ordinal) => error.Message,
        IOException => "项目文件或检查点操作未完成，请稍后重试。",
        _ => "操作未完成，请稍后重试。",
    };
}
