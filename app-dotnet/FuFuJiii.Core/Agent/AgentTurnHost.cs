using System.Text;
using FuFuCode.Core.Backend;

namespace FuFuJiii.Core.Agent;

public sealed record TurnProgress(string Input, string Text, string Thinking, IReadOnlyList<string> Tools);

/// <summary>A foreground host owns the turn. A view may detach at any time and re-read progress.</summary>
public sealed class AgentTurnHost
{
    private readonly object _gate = new();
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _thinking = new();
    private readonly Dictionary<string, string> _tools = new(StringComparer.Ordinal);
    private CancellationTokenSource? _stop;
    private string _input = "";
    public event Action? Changed;
    public bool Running { get { lock (_gate) return _stop is not null; } }
    public string? Notice { get; private set; }
    public TurnProgress? Progress
    {
        get
        {
            lock (_gate)
                return _stop is null ? null : new(_input, _text.ToString(), _thinking.ToString(), _tools.Values.ToArray());
        }
    }

    public void Stop()
    {
        lock (_gate) _ = _stop?.CancelAsync();
    }

    public void ClearNotice() => Notice = null;

    public async Task RunAsync(FuFuJiiiAgentSession session, string input)
    {
        using var stop = new CancellationTokenSource();
        lock (_gate)
        {
            if (_stop is not null) throw new InvalidOperationException("已有回合在运行。");
            _input = input;
            Notice = null;
            _stop = stop;
        }
        try
        {
            Notify();
            var callbacks = new NativeAgentCallbacks
            {
                Stream = new ModelStreamCallbacks
                {
                    OnTextDelta = text => Update(() => _text.Append(text)),
                    OnThinkingDelta = text => Update(() => _thinking.Append(text)),
                    OnRestart = () => Update(() => { _text.Clear(); _thinking.Clear(); }),
                },
                OnToolStarting = call => Update(() => _tools[call.Id] = $"{call.Name} · 执行中"),
                OnToolSettled = (call, result) => Update(() =>
                    _tools[call.Id] = $"{call.Name} · {(result.Success ? "完成" : "未完成")}"),
            };
            var result = await Task.Run(() => session.SendAsync(input, callbacks, stop.Token), stop.Token)
                .ConfigureAwait(false);
            Notice = result.Status switch
            {
                PureAgentTurnStatus.Failed => FailureNotice(result.Error),
                PureAgentTurnStatus.Suspended => "本轮已挂起。",
                _ when result.Truncated => "已达到本轮工具调用上限，答复可能不完整。",
                _ => null,
            };
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { Notice = "已停止生成。"; }
        catch (Exception error) when (FuFuJiiiModelClientFactory.IsQuotaExhausted(error)) { Notice = "模型额度已耗尽，请切换模型或稍后再试。"; }
        catch (Exception error) when (FuFuJiiiModelClientFactory.IsRateLimited(error)) { Notice = "模型已限流，请稍后再试。"; }
        catch (Exception error)
        {
            // Do not forward HTTP request details, credentials or tool payloads to notifications.
            Notice = $"本轮未完成（{error.GetType().Name}）。请检查模型设置与会话日志。";
        }
        finally
        {
            lock (_gate)
            {
                _stop = null;
                _input = "";
                _text.Clear();
                _thinking.Clear();
                _tools.Clear();
            }
            Notify();
        }
    }

    private static string FailureNotice(string? message)
    {
        // NativeAgentLoop reports model errors as a failed turn. Classify locally without displaying the raw body.
        var error = new ModelClientException(ModelClientErrorKind.StreamError, message ?? "");
        if (FuFuJiiiModelClientFactory.IsQuotaExhausted(error)) return "模型额度已耗尽，请切换模型或稍后再试。";
        if (FuFuJiiiModelClientFactory.IsRateLimited(error)) return "模型已限流，请稍后再试。";
        return "本轮未完成，请检查模型连接、额度和会话日志。";
    }

    private void Update(Action update)
    {
        lock (_gate) update();
        Notify();
    }

    private void Notify()
    {
        foreach (var observer in Delegate.EnumerateInvocationList(Changed))
        {
            try { observer(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Chat view detached: {0}", ex.GetType().Name); }
        }
    }
}
