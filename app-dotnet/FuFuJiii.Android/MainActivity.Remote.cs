using System.Text;
using System.Text.Json;
using Android.App;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;
using FuFuJiii.Core.Remote;

namespace FuFuJiii.Android;

public sealed partial class MainActivity
{
    private AlertDialog? _remoteHostsDialog;
    private LinearLayout? _remoteHostsList;
    private TextView? _remoteHostsStatus;
    private Button? _remotePairButton;
    private Button? _remoteRefreshAllButton;
    private Button? _remoteLocalButton;
    private bool _remoteHostsBusy;
    private bool _remoteHostsChangedHooked;
    private AlertDialog? _remoteAuxDialog;

    private AlertDialog? _remotePromptDialog;
    private string? _remotePromptId;
    private string? _remotePromptHostId;
    private string? _remotePromptSessionId;
    private bool _remotePromptAnswered;
    private bool _remotePromptSuppressCancel;
    private readonly HashSet<string> _remoteAnsweredPending = new(StringComparer.Ordinal);

    private string? _remoteRenderKey;
    private bool _remoteSending;

    private RemoteTarget? _displayedRemoteTarget;
    private bool HasRemoteSelection => Remote.Target is not null;

    private ScrollView RemoteScroll(View content)
    {
        var scroll = new ScrollView(this);
        scroll.AddView(content, new FrameLayout.LayoutParams(-1, -2));
        return scroll;
    }

    /// <summary>生命周期入口：主控在 OnStop/切页/目标切换时调用；只关闭弹窗，不代替用户提交任何决定。</summary>
    private void DismissRemoteDialog()
    {
        DismissRemotePrompt();
        CloseRemoteAuxDialog();
        CloseRemoteHostsDialog();
        _remoteRenderKey = null;
    }

    // ───────────────────────────── 多宿主列表、配对、刷新与删除 ─────────────────────────────

    private void ShowRemoteHosts()
    {
        _ = OpenRemoteHostsAsync();
    }

    private async Task OpenRemoteHostsAsync()
    {
        try
        {
            if (_destroyed) return;
            BuildRemoteHostsDialog();
            SetRemoteHostsStatus("正在读取本机配对…");
            RenderRemoteHostsContent();
            try
            {
                await Remote.InitializeAsync();
            }
            catch (Exception ex)
            {
                if (_destroyed || _remoteHostsDialog?.IsShowing != true) return;
                SetRemoteHostsStatus("读取本机配对失败：" + RemoteErrorText(ex), error: true);
                RenderRemoteHostsContent();
                return;
            }
            if (_destroyed || _remoteHostsDialog?.IsShowing != true) return;
            SetRemoteHostsStatus("");
            RenderRemoteHostsContent();
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                Toast.MakeText(this, "无法打开多宿主列表：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
        }
    }

    private void BuildRemoteHostsDialog()
    {
        CloseRemoteHostsDialog();
        var root = _ui.Column();
        root.SetPadding(_ui.Dp(4), _ui.Dp(6), _ui.Dp(4), _ui.Dp(4));

        var toolbar = _ui.Row();
        _remotePairButton = _ui.ActionButton("配对宿主", primary: true, onClick: (_, _) => ShowRemotePairDialog());
        _remoteRefreshAllButton = _ui.ActionButton("刷新全部", onClick: (_, _) => _ = RefreshAllRemoteHostsAsync());
        _remoteLocalButton = _ui.ActionButton("返回本机", onClick: (_, _) => _ = ReturnLocalFromRemoteAsync());
        toolbar.AddView(_remotePairButton, _ui.Wrap(8));
        toolbar.AddView(_remoteRefreshAllButton, _ui.Wrap(8));
        toolbar.AddView(_remoteLocalButton, _ui.Wrap(0));
        root.AddView(toolbar, _ui.FillWidth(0, 8));

        root.AddView(_ui.Label("仅列出本机已配对的宿主；会话操作与审批受宿主授予的权限限制，团队概览只读。", 12.5f, _ui.Colors.Muted),
            _ui.FillWidth(0, 8));

        _remoteHostsStatus = _ui.Label("", 12.5f, _ui.Colors.Muted);
        root.AddView(_remoteHostsStatus, _ui.FillWidth(0, 8));

        _remoteHostsList = _ui.Column();
        root.AddView(_remoteHostsList, _ui.FillWidth());

        var builder = new AlertDialog.Builder(this)!;
        builder.SetTitle("多宿主");
        builder.SetView(RemoteScroll(root));
        builder.SetNegativeButton("关闭", (_, _) => { });
        var dialog = builder.Create()!;
        dialog.DismissEvent += (_, _) =>
        {
            if (!ReferenceEquals(_remoteHostsDialog, dialog)) return;
            UnhookRemoteHostsChanged();
            _remoteHostsDialog = null;
            _remoteHostsList = null;
            _remoteHostsStatus = null;
            _remotePairButton = null;
            _remoteRefreshAllButton = null;
            _remoteLocalButton = null;
            CloseRemoteAuxDialog();
            if (!_destroyed && _foreground) QueueRender();
        };
        _remoteHostsDialog = dialog;
        HookRemoteHostsChanged();
        dialog.Show();
    }

    private void HookRemoteHostsChanged()
    {
        if (_remoteHostsChangedHooked) return;
        Remote.Changed += OnRemoteHostsControllerChanged;
        _remoteHostsChangedHooked = true;
    }

    private void UnhookRemoteHostsChanged()
    {
        if (!_remoteHostsChangedHooked) return;
        Remote.Changed -= OnRemoteHostsControllerChanged;
        _remoteHostsChangedHooked = false;
    }

    private void OnRemoteHostsControllerChanged()
    {
        if (_destroyed) return;
        RunOnUiThread(() =>
        {
            if (!_destroyed && _remoteHostsDialog?.IsShowing == true)
                RenderRemoteHostsContent();
        });
    }

    private void CloseRemoteHostsDialog()
    {
        var dialog = _remoteHostsDialog;
        _remoteHostsDialog = null;
        _remoteHostsList = null;
        _remoteHostsStatus = null;
        _remotePairButton = null;
        _remoteRefreshAllButton = null;
        _remoteLocalButton = null;
        UnhookRemoteHostsChanged();
        CloseRemoteAuxDialog();
        if (dialog is null) return;
        dialog.Dismiss();
        dialog.Dispose();
        if (!_destroyed && _foreground) QueueRender();
    }

    private void SetRemoteHostsStatus(string text, bool error = false)
    {
        if (_remoteHostsStatus is null) return;
        _remoteHostsStatus.Text = text;
        _remoteHostsStatus.SetTextColor(error ? _ui.Colors.DangerText : _ui.Colors.Muted);
    }

    private void RenderRemoteHostsContent()
    {
        if (_remoteHostsList is null || _remoteHostsDialog?.IsShowing != true) return;
        if (_remotePairButton is not null) _remotePairButton.Enabled = !_remoteHostsBusy;
        if (_remoteRefreshAllButton is not null) _remoteRefreshAllButton.Enabled = !_remoteHostsBusy;
        if (_remoteLocalButton is not null) _remoteLocalButton.Enabled = !_remoteHostsBusy && HasRemoteSelection;

        var list = _remoteHostsList;
        list.RemoveAllViews();
        var hosts = Remote.Hosts;
        if (hosts.Count == 0)
        {
            list.AddView(_ui.Label("尚未配对宿主。点击「配对宿主」输入宿主基址、6 位一次性配对码和设备名。", 13f, _ui.Colors.Muted),
                _ui.FillWidth(0, 6));
            return;
        }
        foreach (var host in hosts)
            list.AddView(BuildRemoteHostCard(host), _ui.FillWidth(0, 10));
    }

    private View BuildRemoteHostCard(RemoteHostView host)
    {
        var card = _ui.Column();
        card.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 14);
        card.SetPadding(_ui.Dp(12), _ui.Dp(10), _ui.Dp(12), _ui.Dp(10));

        var header = _ui.Row();
        header.SetGravity(GravityFlags.CenterVertical);
        var displayName = RemoteClip(host.Label, 40);
        if (displayName.Length == 0) displayName = host.HostId;
        header.AddView(_ui.Label(displayName, 15f, _ui.Colors.Ink, TypefaceStyle.Bold),
            new LinearLayout.LayoutParams(0, -2, 1));
        var statusText = (host.Online ? "在线" : "离线")
            + (string.IsNullOrWhiteSpace(host.Status) ? "" : $" · {RemoteClip(host.Status, 24)}");
        var badge = _ui.Label(statusText, 11.5f, host.Online ? _ui.Colors.Mint : _ui.Colors.Muted, TypefaceStyle.Bold);
        badge.Background = _ui.Pill(host.Online ? _ui.Colors.AccentSoft : _ui.Colors.Surface, 99);
        badge.SetPadding(_ui.Dp(8), _ui.Dp(3), _ui.Dp(8), _ui.Dp(3));
        header.AddView(badge);
        card.AddView(header, _ui.FillWidth(0, 2));
        if (!string.IsNullOrWhiteSpace(host.Endpoint))
            card.AddView(_ui.Label(RemoteClip(host.Endpoint, 100), 12f, _ui.Colors.Muted), _ui.FillWidth(0, 6));

        var hostId = host.HostId;
        var actions = _ui.Row();
        var refresh = _ui.ActionButton("刷新", onClick: (_, _) => _ = RefreshRemoteHostAsync(hostId));
        refresh.Enabled = !_remoteHostsBusy;
        var delete = _ui.ActionButton("删除", danger: true, onClick: (_, _) => ConfirmDeleteRemoteHost(hostId, displayName));
        delete.Enabled = !_remoteHostsBusy;
        actions.AddView(refresh, _ui.Wrap(6));
        actions.AddView(delete, _ui.Wrap(0));
        card.AddView(actions, _ui.FillWidth(0, 8));
        AddSharingControls(card, host);

        card.AddView(_ui.Label("团队概览（只读）", 12.5f, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 4));
        card.AddView(_ui.Label(FormatRemoteTeams(host.Overview), 12.5f, _ui.Colors.Muted), _ui.FillWidth(0, 8));

        card.AddView(_ui.Label("项目与对话", 12.5f, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 4));
        AddRemoteWorkspaceRows(card, host);
        return card;
    }

    private static string FormatRemoteTeams(JsonElement? overview)
    {
        if (overview is not { ValueKind: JsonValueKind.Object })
            return "尚未读取团队概览，可点击「刷新」。";
        var teams = RemoteArray(overview, "teams").ToList();
        if (teams.Count == 0)
            return "宿主未返回团队信息。";
        var lines = new List<string>();
        foreach (var team in teams)
        {
            if (team.ValueKind != JsonValueKind.Object) continue;
            var name = RemoteClip(RemoteString(team, "name"), 40);
            if (name.Length == 0) name = RemoteClip(RemoteString(team, "id"), 40);
            if (name.Length == 0) continue;
            var state = RemoteClip(RemoteString(team, "state"), 24);
            var memberCount = RemoteLong(team, "memberCount", -1);
            var parts = new List<string> { name };
            if (state.Length > 0) parts.Add(state);
            if (memberCount >= 0) parts.Add($"{memberCount} 人");
            lines.Add(string.Join(" · ", parts));
            if (lines.Count >= 8)
            {
                lines.Add("…仅显示前 8 个团队");
                break;
            }
        }
        return lines.Count == 0 ? "宿主未返回团队信息。" : string.Join("\n", lines);
    }

    private void AddRemoteWorkspaceRows(LinearLayout card, RemoteHostView host)
    {
        if (host.Workspace is not { ValueKind: JsonValueKind.Object })
        {
            card.AddView(_ui.Label("尚未读取项目与对话，可点击「刷新」。", 12.5f, _ui.Colors.Muted), _ui.FillWidth());
            return;
        }
        var hostId = host.HostId;
        var projectCount = 0;
        var sessionCount = 0;
        foreach (var project in RemoteArray(host.Workspace, "projects"))
        {
            if (project.ValueKind != JsonValueKind.Object) continue;
            var projectName = RemoteClip(RemoteString(project, "name"), 60);
            if (projectName.Length == 0) projectName = RemoteClip(RemoteString(project, "id"), 40);
            if (projectName.Length == 0) projectName = "未命名项目";
            card.AddView(_ui.Label(projectName, 13f, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 4));
            projectCount++;
            var anySession = false;
            foreach (var session in RemoteArray(project, "sessions"))
            {
                if (session.ValueKind != JsonValueKind.Object) continue;
                var sessionId = RemoteString(session, "id");
                if (string.IsNullOrWhiteSpace(sessionId)) continue;
                anySession = true;
                sessionCount++;
                var sessionName = RemoteClip(RemoteString(session, "name"), 48);
                if (sessionName.Length == 0) sessionName = "未命名会话";
                var activity = RemoteString(session, "activity") ?? "";
                var pending = RemoteLong(session, "pendingApprovals");
                var hostActive = RemoteBool(session, "isActiveHostSession");
                var current = Remote.Target is { } target && target.HostId == hostId && target.SessionId == sessionId;
                var meta = new List<string>();
                if (current) meta.Add("当前");
                if (hostActive) meta.Add("宿主当前");
                if (!string.IsNullOrEmpty(activity) && !string.Equals(activity, "Idle", StringComparison.OrdinalIgnoreCase))
                    meta.Add(activity);
                if (pending > 0) meta.Add($"{pending} 待处理");
                var buttonText = meta.Count == 0 ? sessionName : $"{sessionName}（{string.Join(" · ", meta)}）";
                var id = sessionId;
                var button = _ui.ActionButton(buttonText, primary: current);
                button.Gravity = GravityFlags.Left | GravityFlags.CenterVertical;
                button.Enabled = !_remoteHostsBusy;
                button.Click += async (_, _) => await EnterRemoteSessionAsync(hostId, id);
                card.AddView(button, _ui.FillWidth(0, 4));
                if (Remote.CanPull(host)) AddPullButton(card, host, id, sessionName);
            }
            if (!anySession)
                card.AddView(_ui.Label("（此项目暂无会话）", 12f, _ui.Colors.Muted), _ui.FillWidth(2, 4));
        }
        if (projectCount == 0)
            card.AddView(_ui.Label("（宿主暂无项目）", 12.5f, _ui.Colors.Muted), _ui.FillWidth());
        else if (sessionCount == 0)
            card.AddView(_ui.Label("（宿主暂无会话）", 12f, _ui.Colors.Muted), _ui.FillWidth(0, 2));
    }

    private async Task EnterRemoteSessionAsync(string hostId, string sessionId)
    {
        if (_remoteHostsBusy) return;
        _remoteHostsBusy = true;
        SetRemoteHostsStatus("正在打开远端会话…");
        RenderRemoteHostsContent();
        try
        {
            await Remote.SelectAsync(hostId, sessionId);
            if (_destroyed) return;
            DismissRemotePrompt();
            CloseRemoteHostsDialog();
            _remoteRenderKey = null;
            SwitchPage(Page.Chat);
            QueueRender();
        }
        catch (Exception ex)
        {
            if (_destroyed) return;
            Toast.MakeText(this, "无法打开远端会话：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
        }
        finally
        {
            _remoteHostsBusy = false;
            if (!_destroyed && _remoteHostsDialog?.IsShowing == true)
            {
                SetRemoteHostsStatus("打开失败，可刷新后重试。", error: true);
                RenderRemoteHostsContent();
            }
        }
    }

    private async Task RefreshRemoteHostAsync(string hostId)
    {
        if (_remoteHostsBusy) return;
        _remoteHostsBusy = true;
        SetRemoteHostsStatus("正在刷新宿主…");
        RenderRemoteHostsContent();
        Exception? error = null;
        try { await Remote.RefreshAsync(hostId); }
        catch (Exception ex) { error = ex; }
        finally { _remoteHostsBusy = false; }
        if (_destroyed) return;
        if (error is not null)
        {
            var message = RemoteErrorText(error);
            SetRemoteHostsStatus("刷新失败：" + message, error: true);
            Toast.MakeText(this, "刷新宿主失败：" + message, ToastLength.Long)?.Show();
        }
        else
        {
            SetRemoteHostsStatus("已刷新。");
        }
        RenderRemoteHostsContent();
    }

    private async Task RefreshAllRemoteHostsAsync()
    {
        if (_remoteHostsBusy) return;
        var hostIds = Remote.Hosts.Select(static host => host.HostId).ToArray();
        if (hostIds.Length == 0)
        {
            SetRemoteHostsStatus("没有可刷新的宿主。");
            return;
        }
        _remoteHostsBusy = true;
        SetRemoteHostsStatus($"正在刷新 {hostIds.Length} 个宿主…");
        RenderRemoteHostsContent();
        var failed = 0;
        Exception? lastError = null;
        try
        {
            foreach (var hostId in hostIds)
            {
                if (_destroyed || _remoteHostsDialog?.IsShowing != true) return;
                try { await Remote.RefreshAsync(hostId); }
                catch (Exception ex) { failed++; lastError = ex; }
            }
        }
        finally { _remoteHostsBusy = false; }
        if (_destroyed) return;
        if (failed > 0)
        {
            var message = lastError is null ? "刷新失败。" : RemoteErrorText(lastError);
            SetRemoteHostsStatus(failed == hostIds.Length
                ? "刷新失败：" + message
                : $"已刷新 {hostIds.Length - failed} 个，{failed} 个失败：{message}", error: true);
            Toast.MakeText(this, "刷新宿主失败：" + message, ToastLength.Long)?.Show();
        }
        else
        {
            SetRemoteHostsStatus($"已刷新 {hostIds.Length} 个宿主。");
        }
        RenderRemoteHostsContent();
    }

    private void ConfirmDeleteRemoteHost(string hostId, string displayName)
    {
        if (_remoteHostsBusy) return;
        CloseRemoteAuxDialog();
        var builder = new AlertDialog.Builder(this)!;
        builder.SetTitle("删除宿主");
        builder.SetMessage($"从本机删除「{RemoteClip(displayName, 40)}」的配对、令牌和本机只读镜像？已分叉的本地对话和宿主上的数据都会保留。");
        builder.SetPositiveButton("删除", (_, _) => { _ = ForgetRemoteHostAsync(hostId); });
        builder.SetNegativeButton("取消", (_, _) => { });
        var dialog = builder.Create()!;
        dialog.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(_remoteAuxDialog, dialog)) _remoteAuxDialog = null;
        };
        _remoteAuxDialog = dialog;
        dialog.Show();
    }

    private async Task ForgetRemoteHostAsync(string hostId)
    {
        try
        {
            await Remote.ForgetAsync(hostId);
        }
        catch (Exception ex)
        {
            if (_destroyed) return;
            Toast.MakeText(this, "删除配对失败：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
            SetRemoteHostsStatus("删除失败，可刷新后重试。", error: true);
            RenderRemoteHostsContent();
            return;
        }
        if (_destroyed) return;
        foreach (var key in _drafts.Keys.Where(key => key.Host == hostId).ToArray()) _drafts.Remove(key);
        SetRemoteHostsStatus("已删除本机配对。");
        RenderRemoteHostsContent();
        QueueRender();
    }

    private void ShowRemotePairDialog()
    {
        if (_remoteHostsBusy) return;
        CloseRemoteAuxDialog();
        var content = _ui.Column();
        content.SetPadding(_ui.Dp(4), _ui.Dp(4), _ui.Dp(4), _ui.Dp(4));

        var endpointInput = _ui.InputBox("宿主基址：https://… 或 http://127.0.0.1:端口");
        endpointInput.SetSingleLine(true);
        endpointInput.ImportantForAutofill = ImportantForAutofill.No;
        var codeInput = _ui.InputBox("6 位数字配对码（一次性）");
        codeInput.SetSingleLine(true);
        codeInput.InputType = InputTypes.ClassNumber;
        codeInput.ImportantForAutofill = ImportantForAutofill.No;
        var labelInput = _ui.InputBox("设备名称（本机显示名）");
        labelInput.SetSingleLine(true);
        labelInput.ImportantForAutofill = ImportantForAutofill.No;
        var status = _ui.Label("基址仅允许 HTTPS 或本机回环 HTTP；配对码一次性使用，令牌只保存在本机。", 12.5f, _ui.Colors.Muted);

        content.AddView(endpointInput, _ui.FillWidth(0, 8));
        content.AddView(codeInput, _ui.FillWidth(0, 8));
        content.AddView(labelInput, _ui.FillWidth(0, 8));
        content.AddView(status, _ui.FillWidth(0, 10));

        var actions = _ui.Row();
        var cancel = _ui.ActionButton("取消", onClick: (_, _) => CloseRemoteAuxDialog());
        var pair = _ui.ActionButton("配对", primary: true);
        pair.Click += async (_, _) => await PerformRemotePairAsync(endpointInput, codeInput, labelInput, status, pair, cancel);
        actions.AddView(cancel, _ui.Wrap(8));
        actions.AddView(pair, _ui.Wrap(0));
        content.AddView(actions, _ui.FillWidth());

        var builder = new AlertDialog.Builder(this)!;
        builder.SetTitle("配对宿主");
        builder.SetView(RemoteScroll(content));
        builder.SetCancelable(true);
        var dialog = builder.Create()!;
        dialog.CancelEvent += (_, _) => CloseRemoteAuxDialog();
        dialog.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(_remoteAuxDialog, dialog)) _remoteAuxDialog = null;
        };
        _remoteAuxDialog = dialog;
        dialog.Show();
    }

    private async Task PerformRemotePairAsync(EditText endpointInput, EditText codeInput, EditText labelInput,
        TextView status, Button pairButton, Button cancelButton)
    {
        if (_remoteHostsBusy) return;
        var pairDialog = _remoteAuxDialog;
        var endpoint = endpointInput.Text?.Trim() ?? "";
        var code = codeInput.Text?.Trim() ?? "";
        var label = labelInput.Text?.Trim() ?? "";
        if (!IsRemoteEndpointAcceptable(endpoint))
        {
            status.Text = "基址必须是 HTTPS，或本机回环 HTTP（例如 http://127.0.0.1:端口），且只能包含协议、主机和端口。";
            status.SetTextColor(_ui.Colors.DangerText);
            return;
        }
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            status.Text = "配对码必须是 6 位数字。";
            status.SetTextColor(_ui.Colors.DangerText);
            return;
        }
        if (label.Length == 0)
        {
            status.Text = "请填写设备名称。";
            status.SetTextColor(_ui.Colors.DangerText);
            return;
        }
        if (label.Length > 80)
        {
            status.Text = "设备名称不能超过 80 个字符。";
            status.SetTextColor(_ui.Colors.DangerText);
            return;
        }

        _remoteHostsBusy = true;
        pairButton.Enabled = false;
        cancelButton.Enabled = false;
        status.Text = "正在配对…";
        status.SetTextColor(_ui.Colors.Muted);
        var paired = false;
        try
        {
            await Remote.PairAsync(endpoint, code, label);
            paired = true;
        }
        catch (Exception ex)
        {
            if (_destroyed) return;
            if (pairDialog is not null && ReferenceEquals(_remoteAuxDialog, pairDialog) && pairDialog.IsShowing)
            {
                status.Text = "配对失败：" + RemoteErrorText(ex);
                status.SetTextColor(_ui.Colors.DangerText);
            }
            else
            {
                Toast.MakeText(this, "配对失败：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
            }
        }
        finally
        {
            _remoteHostsBusy = false;
            if (!_destroyed && pairDialog is not null && ReferenceEquals(_remoteAuxDialog, pairDialog) && pairDialog.IsShowing)
            {
                pairButton.Enabled = true;
                cancelButton.Enabled = true;
            }
        }
        if (_destroyed || !paired) return;
        if (pairDialog is not null && ReferenceEquals(_remoteAuxDialog, pairDialog)) CloseRemoteAuxDialog();
        if (_remoteHostsDialog?.IsShowing == true)
        {
            SetRemoteHostsStatus("配对成功，已添加到宿主列表。");
            RenderRemoteHostsContent();
        }
        else
        {
            ShowRemoteHosts();
        }
        Toast.MakeText(this, "配对成功。", ToastLength.Short)?.Show();
    }

    private void CloseRemoteAuxDialog()
    {
        var dialog = _remoteAuxDialog;
        _remoteAuxDialog = null;
        if (dialog is null) return;
        dialog.Dismiss();
        dialog.Dispose();
    }

    private static bool IsRemoteEndpointAcceptable(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.Port == 0
            || uri.Scheme is not ("https" or "http") || endpoint.Any(char.IsWhiteSpace)
            || endpoint.Any(char.IsControl) || endpoint.IndexOfAny(['@', '?', '#', '\\', '%']) >= 0
            || !endpoint.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase))
            return false;
        var authority = endpoint[(uri.Scheme.Length + 3)..];
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (authority.Contains('/') || (uri.Scheme == "http" &&
            (uri.Host is not ("localhost" or "127.0.0.1" or "[::1]") ||
             !authority.Equals(uri.Host, StringComparison.OrdinalIgnoreCase) &&
             !authority.Equals($"{uri.Host}:{uri.Port}", StringComparison.OrdinalIgnoreCase))))
            return false;
        return true;
    }

    private async Task ReturnLocalFromRemoteAsync()
    {
        try
        {
            await Remote.LeaveAsync();
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                Toast.MakeText(this, "返回本机失败：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
            return;
        }
        if (_destroyed) return;
        DismissRemotePrompt();
        CloseRemoteHostsDialog();
        _remoteRenderKey = null;
        SwitchPage(Page.Chat);
        QueueRender();
    }

    // ───────────────────────────── 远端会话聊天渲染与发送 ─────────────────────────────

    private bool RenderRemoteChat()
    {
        var target = Remote.Target;
        if (target is null || _composerTarget != (target.HostId, target.SessionId))
        {
            QueueRender();
            return true;
        }
        if (_displayedRemoteTarget != target)
        {
            DismissRemotePrompt();
            _remoteAnsweredPending.Clear();
            _displayedRemoteTarget = target;
        }
        var hostId = target.HostId;
        var sessionId = target.SessionId;
        var snapshot = Remote.SnapshotFor(target);
        var host = Remote.Hosts.FirstOrDefault(item => string.Equals(item.HostId, hostId, StringComparison.Ordinal));
        var hostLabel = RemoteClip(host?.Label, 40);
        if (hostLabel.Length == 0) hostLabel = hostId!;
        var online = host?.Online ?? false;
        var hasSnapshot = snapshot is { ValueKind: JsonValueKind.Object };
        var session = hasSnapshot ? RemoteProperty(snapshot, "session") : null;
        var title = RemoteClip(RemoteString(session, "name"), 60);
        if (title.Length == 0) title = sessionId!;
        var activity = RemoteString(session, "activity") ?? "";
        var canSend = hasSnapshot && RemoteBool(session, "canSend");
        var canStop = hasSnapshot && RemoteBool(session, "canStop");
        var running = canStop || activity is "Running" or "Compacting" or "Retrying" or "Cancelling";
        var canSendNow = Remote.Supports("session.send") && canSend;
        var canStopNow = Remote.Supports("session.stop") && running;

        var status = online && host?.Status == "已连接" ? "正在读取远端会话…" : host?.Status ?? "宿主离线";
        _mode.Text = $"远端 · {hostLabel} · {(hasSnapshot ? title : status)}";
        _input.Enabled = true;
        _input.Hint = !hasSnapshot ? status : canSendNow ? "发消息到远端会话" : "当前远端会话不可发送";

        var renderKey = $"{hostId}\n{sessionId}\n{hostLabel}\n{online}\n{status}\n{hasSnapshot}\n{RemoteMessagesFingerprint(snapshot)}";
        if (!string.Equals(_remoteRenderKey, renderKey, StringComparison.Ordinal))
        {
            _remoteRenderKey = renderKey;
            RenderRemoteMessages(snapshot, hostLabel, online, status);
        }
        _assistantBubble = null;

        _actionBtn.Text = running ? "■" : "↑";
        _actionBtn.Enabled = !_remoteSending && (running ? canStopNow : canSendNow);
        if (running)
        {
            _status.Visibility = ViewStates.Visible;
            _status.Text = activity switch
            {
                "Compacting" => "远端会话正在压缩上下文…",
                "Retrying" => "远端会话正在重试…",
                "Cancelling" => "远端会话正在停止…",
                _ => "远端会话处理中…",
            };
        }
        else
        {
            _status.Text = "";
            _status.Visibility = ViewStates.Gone;
        }

        SyncRemotePrompt(snapshot, hostId!, sessionId!);
        ScrollToBottom();
        return true;
    }

    private void RenderRemoteMessages(JsonElement? snapshot, string hostLabel, bool online, string connectionStatus)
    {
        _messages.RemoveAllViews();
        _assistantBubble = null;
        _welcome.Visibility = ViewStates.Gone;

        var bar = _ui.Row();
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.AddView(_ui.Label($"远端 · {hostLabel}{(online ? "" : "（离线）")}", 12.5f, _ui.Colors.Muted),
            new LinearLayout.LayoutParams(0, -2, 1));
        var back = _ui.ActionButton("返回本机", onClick: (_, _) => { _ = ReturnLocalFromRemoteAsync(); });
        bar.AddView(back);
        _messages.AddView(bar, _ui.FillWidth(0, 8));

        if (snapshot is not { ValueKind: JsonValueKind.Object })
        {
            AddRemoteNotice(connectionStatus);
            return;
        }
        if (RemoteBool(snapshot, "hasEarlier"))
            AddRemoteNotice("仅显示最近 30 条远端消息，更早内容未在此视图加载。");

        var rendered = 0;
        foreach (var message in RemoteArray(snapshot, "messages"))
        {
            if (message.ValueKind != JsonValueKind.Object) continue;
            var role = RemoteString(message, "role") ?? "";
            if (role == "user")
            {
                var text = JoinRemoteTextBlocks(message);
                if (text.Length > 0)
                {
                    AddUserBubble(text);
                    rendered++;
                }
                continue;
            }
            if (role != "assistant") continue;
            var any = false;
            foreach (var block in RemoteArray(message, "blocks"))
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var kind = RemoteString(block, "kind") ?? "";
                if (kind == "text")
                {
                    var text = RemoteString(block, "text") ?? "";
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        AddAssistantBubble(text);
                        any = true;
                    }
                }
                else if (kind == "thinking")
                {
                    var text = RemoteString(block, "text") ?? "";
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        AddThinking(text);
                        any = true;
                    }
                }
                else if (kind == "toolCall")
                {
                    var toolName = RemoteClip(RemoteString(block, "toolName"), 40);
                    if (toolName.Length == 0) toolName = "工具";
                    var status = RemoteString(block, "status") ?? "";
                    var statusText = RemoteClip(RemoteString(block, "statusText"), 80);
                    var isError = RemoteBool(block, "isError");
                    var ok = !isError
                        && !string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(status, "Cancelled", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(status, "Error", StringComparison.OrdinalIgnoreCase);
                    var summary = statusText.Length > 0 ? statusText : RemoteToolStatus(status, ok);
                    AddStaticToolBubble(toolName, ok, summary);
                    any = true;
                }
            }
            if (any) rendered++;
        }
        if (rendered == 0)
            AddRemoteNotice("远端会话暂无消息。");
    }

    private void AddRemoteNotice(string text)
    {
        var label = _ui.Label(text, 12.5f, _ui.Colors.Muted);
        label.SetPadding(_ui.Dp(4), _ui.Dp(4), _ui.Dp(4), _ui.Dp(6));
        _messages.AddView(label, _ui.FillWidth());
    }

    private bool SendOrStopRemote()
    {
        if (_displayedRemoteTarget is not { } target) return HasRemoteSelection;
        if (_remoteSending || target != Remote.Target) return true;
        var snapshot = Remote.SnapshotFor(target);
        var hasSnapshot = snapshot is { ValueKind: JsonValueKind.Object };
        var session = hasSnapshot ? RemoteProperty(snapshot, "session") : null;
        var activity = RemoteString(session, "activity") ?? "";
        var running = (hasSnapshot && RemoteBool(session, "canStop"))
            || activity is "Running" or "Compacting" or "Retrying" or "Cancelling";
        if (running)
        {
            if (!Remote.Supports("session.stop"))
            {
                Toast.MakeText(this, "当前连接未获准停止远端会话。", ToastLength.Short)?.Show();
                return true;
            }
            _ = StopRemoteAsync(target);
            return true;
        }
        var text = _input.Text?.Trim() ?? "";
        if (text.Length == 0) return true;
        if (text.Length > 8000)
        {
            Toast.MakeText(this, "输入不能超过 8000 个字符。", ToastLength.Short)?.Show();
            return true;
        }
        if (!hasSnapshot || !Remote.Supports("session.send") || !RemoteBool(session, "canSend"))
        {
            Toast.MakeText(this, "当前远端会话不可发送消息。", ToastLength.Short)?.Show();
            return true;
        }
        _input.Text = "";
        _ = SendRemoteAsync(target, text);
        return true;
    }

    private async Task SendRemoteAsync(RemoteTarget target, string text)
    {
        _remoteSending = true;
        _actionBtn.Enabled = false;
        try
        {
            await Remote.SendAsync(target, text);
        }
        catch (Exception ex)
        {
            if (_destroyed) return;
            RestoreFailedDraft((target.HostId, target.SessionId), text);
            Toast.MakeText(this, "未确认送达，请核对会话后再重试：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
        }
        finally
        {
            _remoteSending = false;
            if (!_destroyed) QueueRender();
        }
    }

    private async Task StopRemoteAsync(RemoteTarget target)
    {
        _remoteSending = true;
        _actionBtn.Enabled = false;
        _status.Visibility = ViewStates.Visible;
        _status.Text = "正在停止远端会话…";
        try
        {
            await Remote.StopAsync(target);
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                Toast.MakeText(this, "停止远端会话失败：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
        }
        finally
        {
            _remoteSending = false;
            if (!_destroyed) QueueRender();
        }
    }

    // ───────────────────────────── 远端交互提示（approve/deny/value/cancel） ─────────────────────────────

    private void SyncRemotePrompt(JsonElement? snapshot, string hostId, string sessionId)
    {
        var pending = new List<(string Id, string Method, JsonElement? Payload)>();
        foreach (var item in RemoteArray(snapshot, "pendingUi"))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = RemoteString(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var method = RemoteString(item, "method") ?? "";
            pending.Add((id!, method, RemoteProperty(item, "payload")));
        }
        if (_remoteAnsweredPending.Count > 0)
        {
            var live = pending.Select(static item => item.Id).ToHashSet(StringComparer.Ordinal);
            _remoteAnsweredPending.RemoveWhere(id => !live.Contains(id));
        }

        if (_remotePromptId is { } activeId)
        {
            var sameTarget = string.Equals(_remotePromptHostId, hostId, StringComparison.Ordinal)
                && string.Equals(_remotePromptSessionId, sessionId, StringComparison.Ordinal);
            if (!sameTarget || !pending.Any(item => string.Equals(item.Id, activeId, StringComparison.Ordinal)))
                DismissRemotePrompt();
            else
                return;
        }

        if (!_foreground || _destroyed || _remoteHostsDialog?.IsShowing == true) return;
        if (!Remote.Supports("session.respond")) return;
        foreach (var request in pending)
        {
            if (_remoteAnsweredPending.Contains(request.Id)) continue;
            ShowRemotePrompt(hostId, sessionId, request.Id, request.Method, request.Payload);
            return;
        }
    }

    private void ShowRemotePrompt(string hostId, string sessionId, string requestId, string method, JsonElement? payload)
    {
        DismissRemotePrompt();
        _remotePromptHostId = hostId;
        _remotePromptSessionId = sessionId;
        _remotePromptId = requestId;
        _remotePromptAnswered = false;
        _remotePromptSuppressCancel = false;

        var content = _ui.Column();
        content.SetPadding(_ui.Dp(4), _ui.Dp(4), _ui.Dp(4), _ui.Dp(4));
        var status = _ui.Label("", 12.5f, _ui.Colors.Muted);
        status.Visibility = ViewStates.Gone;
        void ShowError(string message)
        {
            status.Visibility = ViewStates.Visible;
            status.Text = message;
            status.SetTextColor(_ui.Colors.DangerText);
        }

        var dialogTitle = "远端交互请求";
        var cancelLabel = "取消";
        string? submitLabel = null;
        var submitDecision = "value";
        Func<(bool Ok, string? Value)>? submitValue = null;

        switch (method)
        {
            case "confirm":
            {
                var title = RemoteClip(RemoteString(payload, "title"), 60);
                dialogTitle = "需要确认 · " + (title.Length > 0 ? title : "远端操作");
                var toolName = RemoteClip(RemoteString(payload, "toolName"), 60);
                if (toolName.Length > 0)
                    content.AddView(_ui.Label("工具：" + toolName, 12.5f, _ui.Colors.Muted), _ui.FillWidth(0, 4));
                var message = RemoteString(payload, "message") ?? "";
                content.AddView(_ui.Label(message.Length > 0 ? message : "远端宿主请求确认此操作。", 14f, _ui.Colors.Ink),
                    _ui.FillWidth(0, 8));
                content.AddView(_ui.Label("仅允许这一次；不提供永久允许。拒绝或关闭不会授权。", 12.5f, _ui.Colors.Muted),
                    _ui.FillWidth(0, 8));
                cancelLabel = "拒绝";
                submitLabel = "允许一次";
                submitDecision = "approve";
                submitValue = () => (true, null);
                break;
            }
            case "select":
            {
                var title = RemoteClip(RemoteString(payload, "title"), 60);
                dialogTitle = title.Length > 0 ? $"选择 · {title}" : "选择一项";
                var message = RemoteClip(RemoteString(payload, "message"), 400, multiline: true);
                if (message.Length > 0)
                    content.AddView(_ui.Label(message, 13f, _ui.Colors.Muted), _ui.FillWidth(0, 6));
                var options = new List<string>();
                foreach (var option in RemoteArray(payload, "options"))
                {
                    if (option.ValueKind == JsonValueKind.String && option.GetString() is { } optionText)
                        options.Add(optionText);
                }
                if (options.Count == 0)
                {
                    content.AddView(_ui.Label("宿主未提供可选项，请取消该请求。", 13.5f, _ui.Colors.Ink), _ui.FillWidth(0, 8));
                    cancelLabel = "取消请求";
                }
                else
                {
                    var group = new RadioGroup(this);
                    for (var i = 0; i < options.Count; i++)
                    {
                        var radio = new RadioButton(this) { Text = options[i], Id = 3100 + i };
                        radio.SetTextColor(_ui.Colors.Ink);
                        group.AddView(radio);
                    }
                    content.AddView(group, _ui.FillWidth(0, 8));
                    submitLabel = "确定";
                    submitDecision = "value";
                    submitValue = () =>
                    {
                        var checkedId = group.CheckedRadioButtonId;
                        var index = checkedId >= 3100 ? checkedId - 3100 : -1;
                        if (index < 0 || index >= options.Count)
                        {
                            ShowError("请先选择一个选项。");
                            return (false, null);
                        }
                        return (true, options[index]);
                    };
                }
                break;
            }
            case "input":
            {
                var title = RemoteClip(RemoteString(payload, "title"), 60);
                dialogTitle = title.Length > 0 ? $"输入 · {title}" : "输入回答";
                var message = RemoteClip(RemoteString(payload, "message"), 400, multiline: true);
                if (message.Length > 0)
                    content.AddView(_ui.Label(message, 13f, _ui.Colors.Muted), _ui.FillWidth(0, 6));
                var placeholder = RemoteClip(RemoteString(payload, "placeholder"), 80);
                var box = _ui.InputBox(placeholder.Length > 0 ? placeholder : "请输入回答");
                box.SetSingleLine(true);
                content.AddView(box, _ui.FillWidth(0, 8));
                submitLabel = "确定";
                submitDecision = "value";
                submitValue = () => (true, box.Text ?? "");
                break;
            }
            case "editor":
            {
                var title = RemoteClip(RemoteString(payload, "title"), 60);
                dialogTitle = title.Length > 0 ? $"编辑 · {title}" : "编辑内容";
                var message = RemoteClip(RemoteString(payload, "message"), 400, multiline: true);
                if (message.Length > 0)
                    content.AddView(_ui.Label(message, 13f, _ui.Colors.Muted), _ui.FillWidth(0, 6));
                var prefill = RemoteString(payload, "prefill") ?? "";
                var box = _ui.InputBox("", prefill);
                box.SetSingleLine(false);
                box.SetMinLines(4);
                box.SetMaxLines(8);
                box.InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine;
                box.Gravity = GravityFlags.Top | GravityFlags.Left;
                content.AddView(box, _ui.FillWidth(0, 8));
                submitLabel = "确定";
                submitDecision = "value";
                submitValue = () => (true, box.Text ?? "");
                break;
            }
            default:
            {
                var safeMethod = RemoteClip(method, 24);
                if (safeMethod.Length == 0) safeMethod = "未知";
                content.AddView(_ui.Label(
                    $"当前移动界面尚不支持该交互请求（{safeMethod}）。可以取消该请求，不会授予任何权限。",
                    13.5f, _ui.Colors.Ink), _ui.FillWidth(0, 8));
                cancelLabel = "取消请求";
                break;
            }
        }

        content.AddView(status, _ui.FillWidth(0, 4));
        var actions = _ui.Row();
        var cancel = _ui.ActionButton(cancelLabel, danger: method == "confirm",
            onClick: (_, _) => AnswerRemotePrompt(requestId, "cancel", null, true));
        actions.AddView(cancel, _ui.Wrap(8));
        if (submitLabel is not null && submitValue is not null)
        {
            var getSubmitValue = submitValue;
            var submit = _ui.ActionButton(submitLabel, primary: true);
            submit.Click += (_, _) =>
            {
                var value = getSubmitValue();
                if (!value.Ok) return;
                AnswerRemotePrompt(requestId, submitDecision, submitDecision == "value" ? value.Value : null, false);
            };
            actions.AddView(submit, _ui.Wrap(0));
        }
        content.AddView(actions, _ui.FillWidth());

        var builder = new AlertDialog.Builder(this)!;
        builder.SetTitle(dialogTitle);
        builder.SetView(RemoteScroll(content));
        builder.SetCancelable(true);
        var dialog = builder.Create()!;
        dialog.CancelEvent += (_, _) =>
        {
            if (_remotePromptSuppressCancel || _remotePromptAnswered) return;
            if (string.Equals(_remotePromptId, requestId, StringComparison.Ordinal))
                AnswerRemotePrompt(requestId, "cancel", null, true);
        };
        dialog.DismissEvent += (_, _) =>
        {
            if (!ReferenceEquals(_remotePromptDialog, dialog)) return;
            _remotePromptDialog = null;
            _remotePromptId = null;
            _remotePromptHostId = null;
            _remotePromptSessionId = null;
            _remotePromptAnswered = false;
            _remotePromptSuppressCancel = false;
        };
        _remotePromptDialog = dialog;
        dialog.Show();
    }

    private void AnswerRemotePrompt(string requestId, string decision, string? value, bool cancelled)
    {
        if (_remotePromptAnswered || _displayedRemoteTarget is not { } target || target != Remote.Target ||
            _remotePromptHostId != target.HostId || _remotePromptSessionId != target.SessionId || _remotePromptId != requestId) return;
        _remoteAnsweredPending.Add(requestId);
        var dialog = _remotePromptDialog;
        _remotePromptDialog = null;
        _remotePromptId = null;
        _remotePromptHostId = null;
        _remotePromptSessionId = null;
        _remotePromptAnswered = true;
        _remotePromptSuppressCancel = true;
        if (dialog is not null)
        {
            dialog.Dismiss();
            dialog.Dispose();
        }
        _remotePromptSuppressCancel = false;
        _remotePromptAnswered = false;
        _ = SendRemoteResponseAsync(target, requestId, decision, value, cancelled);
    }

    private async Task SendRemoteResponseAsync(RemoteTarget target, string requestId, string decision, string? value, bool cancelled)
    {
        try
        {
            await Remote.RespondAsync(target, requestId, decision, value, cancelled);
        }
        catch (Exception ex)
        {
            if (_destroyed || target != _displayedRemoteTarget) return;
            _remoteAnsweredPending.Remove(requestId);
            QueueRender();
            Toast.MakeText(this, "远端交互答复未送达：" + RemoteErrorText(ex), ToastLength.Long)?.Show();
            return;
        }
        if (!_destroyed) QueueRender();
    }

    private void DismissRemotePrompt()
    {
        var dialog = _remotePromptDialog;
        _remotePromptDialog = null;
        _remotePromptId = null;
        _remotePromptHostId = null;
        _remotePromptSessionId = null;
        _remotePromptAnswered = true;
        _remotePromptSuppressCancel = true;
        if (dialog is not null)
        {
            dialog.Dismiss();
            dialog.Dispose();
        }
        _remotePromptSuppressCancel = false;
        _remotePromptAnswered = false;
    }

    // ───────────────────────────── JSON、文本与错误辅助 ─────────────────────────────

    private static JsonElement? RemoteProperty(JsonElement? element, string name)
    {
        if (element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var value))
            return value;
        return null;
    }

    private static string? RemoteString(JsonElement? element, string name)
    {
        var value = RemoteProperty(element, name);
        return value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    }

    private static bool RemoteBool(JsonElement? element, string name, bool fallback = false)
    {
        var value = RemoteProperty(element, name);
        return value?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };
    }

    private static long RemoteLong(JsonElement? element, string name, long fallback = 0)
    {
        var value = RemoteProperty(element, name);
        return value is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var parsed)
            ? parsed : fallback;
    }

    private static IEnumerable<JsonElement> RemoteArray(JsonElement? element, string name)
    {
        var value = RemoteProperty(element, name);
        return value is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray() : Array.Empty<JsonElement>();
    }

    private static string JoinRemoteTextBlocks(JsonElement message)
    {
        var builder = new StringBuilder();
        foreach (var block in RemoteArray(message, "blocks"))
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            if (!string.Equals(RemoteString(block, "kind"), "text", StringComparison.Ordinal)) continue;
            var text = RemoteString(block, "text");
            if (string.IsNullOrEmpty(text)) continue;
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(text);
        }
        return builder.ToString();
    }

    private static string RemoteMessagesFingerprint(JsonElement? snapshot)
    {
        var builder = new StringBuilder();
        builder.Append(RemoteBool(snapshot, "hasEarlier") ? '1' : '0');
        var count = 0;
        foreach (var message in RemoteArray(snapshot, "messages"))
        {
            if (message.ValueKind != JsonValueKind.Object) continue;
            count++;
            builder.Append('|').Append(RemoteString(message, "id") ?? "")
                .Append(':').Append(RemoteString(message, "role") ?? "");
            foreach (var block in RemoteArray(message, "blocks"))
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var kind = RemoteString(block, "kind") ?? "";
                builder.Append('/').Append(kind);
                if (kind is "text" or "thinking")
                {
                    var text = RemoteString(block, "text") ?? "";
                    builder.Append(':').Append(text.Length).Append(':').Append(text.GetHashCode());
                }
                else if (kind == "toolCall")
                {
                    builder.Append(':').Append(RemoteString(block, "toolName") ?? "")
                        .Append(':').Append(RemoteString(block, "status") ?? "")
                        .Append(':').Append(RemoteString(block, "statusText") ?? "")
                        .Append(':').Append(RemoteBool(block, "isError") ? '1' : '0');
                }
            }
        }
        builder.Append("|#").Append(count);
        return builder.ToString();
    }

    private static string RemoteToolStatus(string status, bool ok) => status switch
    {
        "" => ok ? "已完成" : "未完成",
        "Pending" => "等待中",
        "Running" => "执行中",
        "Completed" or "Succeeded" or "Success" => "已完成",
        "Failed" or "Error" => "失败",
        "Cancelled" or "Canceled" => "已取消",
        _ => ok ? "已完成" : RemoteClip(status, 30),
    };

    private static string RemoteClip(string? text, int max, bool multiline = false)
    {
        if (string.IsNullOrEmpty(text) || max <= 0) return "";
        var builder = new StringBuilder(Math.Min(text.Length, max + 1));
        var truncated = false;
        foreach (var ch in text)
        {
            if (char.IsControl(ch) && !(multiline && ch is '\n' or '\r' or '\t')) continue;
            if (builder.Length >= max)
            {
                truncated = true;
                break;
            }
            builder.Append(ch);
        }
        var result = builder.ToString().Trim();
        if (result.Length == 0) return "";
        return truncated ? result + "…" : result;
    }

    private static string RemoteErrorText(Exception error)
    {
        var message = RemoteClip(error.Message, 100);
        return error switch
        {
            OperationCanceledException => "操作已取消或超时。",
            TimeoutException => "操作超时，请稍后重试。",
            UnauthorizedAccessException => "配对或授权已失效，请重新配对。",
            HttpRequestException => "网络连接失败，请检查宿主基址或网络。",
            _ => message.Length > 0 ? message : "操作失败。",
        };
    }
}
