using System.Text.Json;
using Android.App;
using Android.Views;
using Android.Widget;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Agent;

namespace FuFuJiii.Android;

public sealed partial class MainActivity
{
    private async void StartNewConversation()
    {
        if (_loaded && !Agent.Turn.Running) await OpenSessionAsync(null);
    }

    private async Task OpenSessionAsync(string? id, string? newProjectName = null)
    {
        try
        {
            if (Remote.Target is not null) await Remote.LeaveAsync();
            await Agent.SelectAsync(id, newProjectName);
            if (!_destroyed) SwitchPage(Page.Chat);
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                Toast.MakeText(this, $"会话无法打开（{ex.GetType().Name}），已保留原文件。", ToastLength.Long)?.Show();
        }
    }

    private async void ShowHistoryDialog()
    {
        if (!_loaded || Agent.Turn.Running) return;
        try
        {
            var rows = await Task.Run(() => _host.Projects.GroupSessions(_host.SessionStore.ListSessions()));
            if (_destroyed || !_foreground || Agent.Turn.Running) return;
            var current = Agent.SessionId;
            var pinned = _host.Projects.Pinned;
            var labels = rows.Select(row =>
            {
                var item = row.Session;
                var tag = (item.SessionId == pinned ? "置顶 · " : "") + (item.SessionId == current ? "当前 · " : "");
                var status = item.Error ?? DateTimeOffset.FromUnixTimeMilliseconds(item.UpdatedAtMs).ToLocalTime().ToString("MM-dd HH:mm");
                return $"{tag}{row.Project.Name} · {item.Title}\n{status}";
            }).ToArray();
            var dialog = new AlertDialog.Builder(this)!.SetTitle("本地项目与对话")!
                .SetItems(labels, async (_, e) => await OpenSessionAsync(rows[e.Which].Session.SessionId))!
                .SetPositiveButton("新建项目", (_, _) => ShowCreateProject())!
                .SetNegativeButton("关闭", (_, _) => { })!;
            if (current is not null)
                dialog.SetNeutralButton(pinned == current ? "取消置顶" : "置顶当前", async (_, _) =>
                {
                    try
                    {
                        await Task.Run(() => _host.Projects.TogglePin(current));
                        if (!_destroyed) Toast.MakeText(this, pinned == current ? "启动时打开上次对话" : "启动时打开置顶对话", ToastLength.Short)?.Show();
                    }
                    catch (Exception)
                    {
                        if (!_destroyed) Toast.MakeText(this, "无法保存置顶设置。", ToastLength.Long)?.Show();
                    }
                });
            dialog.Show();
        }
        catch (Exception ex)
        {
            if (!_destroyed) Toast.MakeText(this, $"读取历史失败（{ex.GetType().Name}）", ToastLength.Long)?.Show();
        }
    }

    private void ShowCreateProject()
    {
        var input = _ui.InputBox("项目名称", "");
        input.SetSingleLine(true);
        new AlertDialog.Builder(this)!.SetTitle("新建项目")!
            .SetMessage("同一项目的对话共享工作区。点击聊天页的 + 可在当前项目中新建对话。")!
            .SetView(input)!
            .SetPositiveButton("创建", async (_, _) =>
            {
                var name = input.Text?.Trim();
                if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
                    Toast.MakeText(this, "请输入有效的项目名称。", ToastLength.Short)?.Show();
                else await OpenSessionAsync(null, name);
            })!
            .SetNegativeButton("取消", (_, _) => { })!.Show();
    }

    private void OnSendOrStop(object? sender, EventArgs e)
    {
        // A posted render can lag a navigation event. Never send a draft to a different destination.
        if (_composerTarget != ComposerTarget()) { QueueRender(); return; }
        if (SendOrStopRemote()) return;
        if (Agent.Turn.Running) Agent.Turn.Stop();
        else SendCurrentInput();
    }

    private async void SendCurrentInput()
    {
        if (!_loaded || !Agent.Ready || Agent.Turn.Running || _applyingModel || Remote.Target is not null) return;
        var text = _input.Text?.Trim() ?? "";
        if (text.Length == 0) return;
        if (text.Length > 8000)
        {
            Toast.MakeText(this, "输入不能超过 8000 个字符。", ToastLength.Short)?.Show();
            return;
        }
        var target = _composerTarget;
        _input.Text = "";
        try { await Agent.SendAsync(text); }
        catch (Exception ex)
        {
            if (_destroyed) return;
            RestoreFailedDraft(target, text);
            Toast.MakeText(this, $"未发送（{ex.GetType().Name}）", ToastLength.Long)?.Show();
        }
    }

    private void QueueRender()
    {
        if (!_foreground || _destroyed || Interlocked.Exchange(ref _renderPending, 1) != 0) return;
        _messages.PostDelayed(() =>
        {
            Interlocked.Exchange(ref _renderPending, 0);
            if (_foreground && !_destroyed) RenderChat();
        }, 45);
    }

    private (string? Host, string? Session) ComposerTarget() => Remote.Target is { } target
        ? (target.HostId, target.SessionId) : (null, Agent.SessionId);

    private void RestoreFailedDraft((string? Host, string? Session) target, string text)
    {
        if (_composerTarget == target && ComposerTarget() == target && string.IsNullOrEmpty(_input.Text))
            _input.Text = text;
        else if (target.Host is null || Remote.Hosts.Any(host => host.HostId == target.Host))
            _drafts.TryAdd(target, text);
    }

    private void RenderChat()
    {
        var target = ComposerTarget();
        if (_composerTarget != target)
        {
            if (_input.Text is { Length: > 0 } draft &&
                (_composerTarget.Host is null || Remote.Hosts.Any(h => h.HostId == _composerTarget.Host)))
                _drafts[_composerTarget] = draft;
            _composerTarget = target;
            _input.Text = _drafts.Remove(target, out var saved) ? saved : "";
            _assistantBubble = null;
            DismissRemotePrompt();
            _remoteRenderKey = null;
            _displayedRemoteTarget = null;
            _remoteAnsweredPending.Clear();
        }
        if (target.Host is not null)
        {
            _remoteBtn.Enabled = _historyBtn.Enabled = _loaded;
            _newChatBtn.Enabled = false;
            _input.Hint = "发消息到远端会话";
            if (_selectedPage == Page.Chat && RenderRemoteChat()) return;
            if (_selectedPage != Page.Chat) return;
        }
        _input.Enabled = true;
        _input.Hint = "发消息给 FuFuJiii";
        var progress = Agent.Turn.Progress;
        _mode.Text = Agent.Project is { } project ? $"{project.Name} · {Agent.Mode}" : Agent.Mode;
        SetRunning(progress is not null);
        if (progress is null || _assistantBubble is null)
        {
            _messages.RemoveAllViews();
            _assistantBubble = null;
            var messages = Agent.Messages;
            var tools = new Dictionary<string, string>();
            foreach (var msg in messages)
            {
                if (msg.ToolCalls is not null)
                    foreach (var call in msg.ToolCalls) tools[call.Id] = call.Name;
                if (msg.Role == PureAgentRole.User && msg.Origin == PureAgentMessage.OriginKernelNote)
                    _messages.AddView(_ui.Label(msg.Content, 12.5f, _ui.Colors.Muted), _ui.FillWidth(0, 10));
                else if (msg.Role == PureAgentRole.User) AddUserBubble(msg.Content);
                else if (msg.Role == PureAgentRole.Assistant)
                {
                    if (!string.IsNullOrWhiteSpace(msg.ReasoningContent)) AddThinking(msg.ReasoningContent);
                    if (!string.IsNullOrWhiteSpace(msg.Content)) AddAssistantBubble(msg.Content);
                }
                else if (msg.Role == PureAgentRole.Tool)
                {
                    var name = tools.GetValueOrDefault(msg.ToolCallId ?? "", "工具");
                    var ok = msg.ToolIsError != true && msg.ToolCancelled != true;
                    AddStaticToolBubble(name, ok, ToolSummary(msg.Content) ?? (ok ? "已完成" : "未完成"));
                }
            }
            if (progress is not null)
            {
                if (messages.LastOrDefault(m => m.Role == PureAgentRole.User)?.Content != progress.Input) AddUserBubble(progress.Input);
                _assistantBubble = _ui.Label("", 15f, _ui.Colors.Ink);
                _messages.AddView(_assistantBubble, _ui.FillWidth());
            }
            if (Agent.Notice is { Length: > 0 } notice) AddAssistantBubble(notice);
            if (Agent.Turn.Notice is { Length: > 0 } turnNotice) AddAssistantBubble(turnNotice);
            var empty = _messages.ChildCount == 0;
            _welcome.Visibility = empty ? ViewStates.Visible : ViewStates.Gone;
        }
        if (progress is not null)
        {
            _assistantBubble!.Text = progress.Text;
            if (progress.Thinking.Length > 0) _status.Text = "思考中 · " + progress.Thinking[^Math.Min(100, progress.Thinking.Length)..];
            if (progress.Tools.Count > 0) _status.Text = string.Join("  ·  ", progress.Tools.TakeLast(2));
        }
        RenderApproval();
        ScrollToBottom();
    }

    private static string? ToolSummary(string content)
    {
        try
        {
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("summary", out var value)
                && value.ValueKind == JsonValueKind.String) return value.GetString();
        }
        catch (JsonException) { /* Interrupted batches can contain plain-text receipts. */ }
        return null;
    }

    private void AddThinking(string text)
    {
        var view = _ui.Label("展开思考过程", 12.5f, _ui.Colors.Muted);
        var expanded = false;
        view.Click += (_, _) => { expanded = !expanded; view.Text = expanded ? text : "展开思考过程"; };
        _messages.AddView(view, _ui.FillWidth(0, 6));
    }

    private void RenderApproval()
    {
        var proposal = Agent.Approvals.Pending;
        if (_approvalId == proposal?.ProposalId) return;
        DismissApproval();
        if (proposal is null || !_foreground) return;
        _approvalId = proposal.ProposalId;
        _approval = new AlertDialog.Builder(this)!.SetTitle("需要确认 · " + proposal.ToolName)!
            .SetMessage(proposal.Summary + (proposal.ReviewDetails is { } details ? "\n\n" + details : "") +
                "\n\n仅对这一次操作生效，超时后自动失效。")!
            .SetCancelable(false)!
            .SetPositiveButton("允许一次", (_, _) => Agent.Approvals.Decide(proposal.ProposalId, ProposalDecision.Approved))!
            .SetNegativeButton("拒绝", (_, _) => Agent.Approvals.Decide(proposal.ProposalId, ProposalDecision.Rejected))!.Show();
    }

    private void DismissApproval()
    {
        _approval?.Dismiss();
        _approval?.Dispose();
        _approval = null;
        _approvalId = null;
    }
}
