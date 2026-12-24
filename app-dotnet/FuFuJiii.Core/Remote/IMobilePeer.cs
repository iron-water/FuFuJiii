using System.Text.Json;

namespace FuFuJiii.Core.Remote;

/// <summary>仅代表此手机的本地宿主。实现负责校验本地授权、参数和工具范围，不向其他宿主转发。</summary>
public interface IMobilePeer
{
    string HostId { get; }
    IReadOnlyList<string> Capabilities { get; }
    Task<object> InvokeAsync(string method, JsonElement parameters, CancellationToken ct);
}
