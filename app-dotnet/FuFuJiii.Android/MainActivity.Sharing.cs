using Android.App;
using Android.Widget;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Remote;

namespace FuFuJiii.Android;

public sealed partial class MainActivity
{
    private void TrackRemoteAuxDialog(AlertDialog dialog)
    {
        dialog.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(_remoteAuxDialog, dialog)) _remoteAuxDialog = null;
        };
        _remoteAuxDialog = dialog;
    }

    private void AddSharingControls(LinearLayout card, RemoteHostView host)
    {
        var sharing = Remote.Sharing(host);
        var row = _ui.Row();
        var button = _ui.ActionButton(sharing ? "停止共享本机" : "共享本机对话");
        button.Enabled = !_remoteHostsBusy && (sharing || Agent.Ready && host.Online);
        button.Click += async (_, _) =>
        {
            if (sharing) await SetPhoneSharingAsync(host, null, null);
            else ShowSharingOptions(host);
        };
        var saved = _ui.ActionButton("本机镜像");
        saved.Enabled = !_remoteHostsBusy && Remote.CanReadMirrors(host);
        saved.Click += async (_, _) => await ShowMirrorListAsync(host);
        row.AddView(button, new LinearLayout.LayoutParams(0, -2, 1));
        row.AddView(saved, new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = _ui.Dp(8) });
        card.AddView(row, _ui.FillWidth(0, 6));
        if (sharing)
            card.AddView(_ui.Label("正在共享本机当前对话。切换对话或结束进程会撤销共享。", 12.5f, _ui.Colors.Muted), _ui.FillWidth(0, 6));
    }

    private void ShowSharingOptions(RemoteHostView host)
    {
        if (_remoteHostsBusy || !Agent.Ready || _destroyed || !_foreground) return;
        if (Agent.SessionId is not { } sessionId) return;
        var title = Agent.Messages.FirstOrDefault(m => m.Role == PureAgentRole.User && m.Origin is null)?.Content ?? "新对话";
        var content = _ui.Column();
        content.SetPadding(_ui.Dp(16), _ui.Dp(6), _ui.Dp(16), 0);
        var destination = RemoteClip(host.Label, 70);
        content.AddView(_ui.Label($"允许 {destination}（{RemoteClip(host.HostId, 80)}）阅读当前项目名称和「{RemoteClip(title, 42)}」的近期对话。\n本机主动连接，切换本机对话或结束进程后失效。", 14, _ui.Colors.Muted));
        var control = new CheckBox(this) { Text = "允许发送消息和停止回合，按当前权限运行工具" };
        var export = new CheckBox(this) { Text = "允许保存完整会话事件及附件到该宿主" };
        var status = new CheckBox(this) { Text = "允许查询手机权限和服务状态" };
        content.AddView(control);
        content.AddView(export);
        content.AddView(status);
        var dialog = new AlertDialog.Builder(this)!.SetTitle("共享这一条对话")!.SetView(RemoteScroll(content))!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("允许共享", async (_, _) =>
                await SetPhoneSharingAsync(host, sessionId, new(control.Checked, export.Checked, status.Checked)))!.Create()!;
        TrackRemoteAuxDialog(dialog);
        dialog.Show();
    }

    private async Task SetPhoneSharingAsync(RemoteHostView host, string? sessionId, PhoneShareOptions? options)
    {
        if (_remoteHostsBusy || _destroyed || !_foreground) return;
        _remoteHostsBusy = true;
        try
        {
            var peer = options is null ? null : Agent.Share(sessionId!, options);
            await Remote.SetSharingAsync(host, peer);
            if (!_destroyed) SetRemoteHostsStatus(peer is null ? "已撤销本机共享。" : "已共享当前本机对话。可随时停止共享。");
        }
        catch (Exception ex) { if (!_destroyed) SetRemoteHostsStatus(RemoteErrorText(ex)); }
        finally { _remoteHostsBusy = false; if (!_destroyed) RenderRemoteHostsContent(); }
    }

    private void AddPullButton(LinearLayout card, RemoteHostView host, string id, string name)
    {
        var button = _ui.ActionButton("保存只读镜像 · " + RemoteClip(name, 24));
        button.Enabled = !_remoteHostsBusy;
        button.Click += (_, _) =>
        {
            if (_remoteHostsBusy || _destroyed || !_foreground) return;
            var dialog = new AlertDialog.Builder(this)!.SetTitle("保存到本机")!
                .SetMessage($"将「{RemoteClip(name, 72)}」的会话记录及附件保存在应用私有目录。再次保存时只拉取新增事件。不会向宿主回写。")!
                .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("保存", async (_, _) => await ShowMirrorAsync(host, id, true))!.Create()!;
            TrackRemoteAuxDialog(dialog);
            dialog.Show();
        };
        card.AddView(button, _ui.FillWidth(0, 2));
    }

    private async Task ShowMirrorListAsync(RemoteHostView host)
    {
        if (_remoteHostsBusy || _destroyed) return;
        try
        {
            var ids = await Task.Run(() => Remote.ListMirrors(host), _activityLifetime.Token);
            if (_destroyed || !_foreground || _remoteHostsDialog?.IsShowing != true) return;
            if (ids.Count == 0) { SetRemoteHostsStatus("还没有本机镜像。请在有导出权限的会话下选择保存。"); return; }
            var dialog = new AlertDialog.Builder(this)!.SetTitle("本机镜像 · 只读")!
                .SetItems(ids.Select(id => RemoteClip(id, 100)).ToArray(), async (_, args) => await ShowMirrorAsync(host, ids[args.Which], false))!
                .SetNegativeButton("关闭", (_, _) => { })!.Create()!;
            TrackRemoteAuxDialog(dialog);
            dialog.Show();
        }
        catch (Exception ex) { if (!_destroyed) SetRemoteHostsStatus(RemoteErrorText(ex)); }
    }

    private async Task ShowMirrorAsync(RemoteHostView host, string id, bool pull)
    {
        if (_remoteHostsBusy || _destroyed) return;
        _remoteHostsBusy = true;
        SetRemoteHostsStatus(pull ? "正在保存会话和附件…" : "正在读取本机镜像…");
        try
        {
            var token = _activityLifetime.Token;
            var mirror = pull ? await Remote.PullMirrorAsync(host, id, token) : await Task.Run(() => Remote.ReadMirror(host, id), token);
            var preview = await Task.Run(() => string.Join("\n\n", ContextRenderer.Transcript(mirror.Events)
                .Where(m => (m.Role is PureAgentRole.Assistant or PureAgentRole.User) && m.Origin is null && !string.IsNullOrWhiteSpace(m.Content))
                .TakeLast(40).Select(m => (m.Role == PureAgentRole.User ? "用户\n" : "助手\n") + RemoteClip(m.Content, 2048, true))), token);
            if (_destroyed || !_foreground || _remoteHostsDialog?.IsShowing != true) return;
            SetRemoteHostsStatus($"已保存 {mirror.Cursor} 条事件。可从本机镜像离线查看。");
            var label = _ui.Label(preview.Length == 0 ? "尚无可显示的文字。" : preview, 14, _ui.Colors.Muted);
            label.SetPadding(_ui.Dp(16), _ui.Dp(8), _ui.Dp(16), _ui.Dp(8));
            var dialog = new AlertDialog.Builder(this)!.SetTitle($"只读预览 · 最近 40 条 · 游标 {mirror.Cursor}")!.SetView(RemoteScroll(label))!
                .SetNegativeButton("关闭", (_, _) => { })!.SetPositiveButton("分叉到手机", (_, _) => ConfirmMirrorFork(host, mirror))!.Create()!;
            TrackRemoteAuxDialog(dialog);
            dialog.Show();
        }
        catch (Exception ex) { if (!_destroyed) SetRemoteHostsStatus(RemoteErrorText(ex)); }
        finally { _remoteHostsBusy = false; if (!_destroyed) RenderRemoteHostsContent(); }
    }

    private void ConfirmMirrorFork(RemoteHostView host, SessionMirror mirror)
    {
        if (_destroyed || !_foreground || _remoteHostsBusy) return;
        var dialog = new AlertDialog.Builder(this)!.SetTitle("在手机上信任并新建项目？")!
            .SetMessage($"来源 {RemoteClip(host.Label, 40)}（{RemoteClip(host.HostId, 80)}）\n会话 {RemoteClip(mirror.SessionId, 100)}，游标 {mirror.Cursor}。\n\n会复制历史消息、完整工具批次和图片。不会复制工作区文件、权限或运行中的回合。后续消息将交给本机选定的模型。请仅导入可信来源。")!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("信任并新建", async (_, _) =>
            {
                if (_destroyed || !_foreground || _remoteHostsBusy) return;
                _remoteHostsBusy = true;
                try
                {
                    await Agent.ForkAsync(mirror, true, _activityLifetime.Token);
                    if (!_destroyed) { DismissRemoteDialog(); await ReturnLocalFromRemoteAsync(); QueueRender(); }
                }
                catch (Exception) { if (!_destroyed) SetRemoteHostsStatus("无法创建分叉。请检查会话是否空闲以及镜像与附件是否完整。"); }
                finally { _remoteHostsBusy = false; }
            })!.Create()!;
        TrackRemoteAuxDialog(dialog);
        dialog.Show();
    }
}
