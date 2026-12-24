using FuFuCode.Core.Backend;

namespace FuFuJiii.Core.Remote;

public sealed partial class RemoteHostController
{
    private Host Paired(RemoteHostView view)
    {
        var host = Find(view.HostId);
        if (host.View.Pairing != view.Pairing || host.Credentials is null || host.Blocked || host.Lifetime.IsCancellationRequested)
            throw new ActionError("配对已变更，请重新确认宿主。");
        return host;
    }

    public bool Sharing(RemoteHostView view)
    {
        lock (_sync) return _hosts.TryGetValue(view.HostId, out var host) && host.View.Pairing == view.Pairing && host.Peer is { Active: true };
    }

    public bool CanReadMirrors(RemoteHostView view)
    {
        lock (_sync) return mirrors is not null && _hosts.TryGetValue(view.HostId, out var host) &&
            host.View.Pairing == view.Pairing && !host.Blocked && host.Credentials is not null;
    }

    public bool CanPull(RemoteHostView view)
    {
        lock (_sync) return mirrors is not null && _hosts.TryGetValue(view.HostId, out var host) &&
            host.View.Pairing == view.Pairing && !host.Blocked && host.Client is { IsConnected: true } client &&
            client.Supports("session.events") && client.Supports("session.asset");
    }

    public async Task SetSharingAsync(RemoteHostView view, PhoneSessionPeer? grant)
    {
        var host = Paired(view);
        // Revocation takes effect before waiting on a stalled network operation.
        if (grant is null) host.Peer?.Revoke();
        try
        {
            await RunAsync(host, async () =>
            {
                if (Paired(view) != host || grant is { Active: false }) throw new ActionError("会话已切换，请重新选择。");
                host.Peer?.Revoke();
                host.Peer = grant;
                var prior = host.Client;
                host.Client = null;
                if (prior is not null) await prior.DisposeAsync().ConfigureAwait(false);
                await RefreshLockedAsync(host).ConfigureAwait(false);
                if (grant is not null && (!grant.Active || host.Client is not { } connected ||
                    grant.Capabilities.Any(method => !connected.SupportsReverse(method))))
                    throw new ActionError("宿主未确认本次共享范围，请更新宿主或重新选择。");
            }).ConfigureAwait(false);
        }
        catch
        {
            grant?.Revoke();
            throw;
        }
    }

    // A different local selection must not pick up a grant, even when navigating A → B → A.
    public void ReleaseInactiveShares()
    {
        foreach (var view in Hosts)
        {
            Host? host;
            lock (_sync) _hosts.TryGetValue(view.HostId, out host);
            if (host?.Peer is not { Active: false } old) continue;
            old.Revoke();
            _ = RunAsync(host, async () =>
            {
                if (host.Peer != old) return;
                host.Peer = null;
                if (host.Client is not { } previous) return;
                host.Client = null;
                await previous.DisposeAsync().ConfigureAwait(false);
                await RefreshLockedAsync(host).ConfigureAwait(false);
            }, background: true);
        }
    }

    public async Task<SessionMirror> PullMirrorAsync(RemoteHostView view, string sessionId, CancellationToken ct)
    {
        var host = Paired(view);
        if (!CanPull(view) || host.Client is not { } client || mirrors is null)
            throw new ActionError("需要宿主授予导出权限。");
        using var op = CancellationTokenSource.CreateLinkedTokenSource(ct, host.Lifetime.Token, host.Transfers.Token);
        // The mirror store serializes pulls per host. Keep control and approval available during downloads.
        var mirror = await Task.Run(() => mirrors.PullAsync(view.HostId, sessionId, async (method, parameters, token) =>
        {
            if (Paired(view) != host || client != host.Client) throw new ActionError("连接已更换，请重新拉取。");
            using var page = CancellationTokenSource.CreateLinkedTokenSource(token, op.Token);
            page.CancelAfter(RequestTimeout);
            return await client.CallAsync(method, parameters, page.Token).ConfigureAwait(false);
        }, op.Token), op.Token).ConfigureAwait(false);
        op.Token.ThrowIfCancellationRequested();
        return Paired(view) == host ? mirror : throw new ActionError("配对已更换。");
    }

    public IReadOnlyList<string> ListMirrors(RemoteHostView view) => mirrors?.ListSessions(Paired(view).View.HostId) ?? [];
    public SessionMirror ReadMirror(RemoteHostView view, string id) =>
        mirrors?.Read(Paired(view).View.HostId, id) ?? throw new ActionError("找不到已保存的镜像。");
}
