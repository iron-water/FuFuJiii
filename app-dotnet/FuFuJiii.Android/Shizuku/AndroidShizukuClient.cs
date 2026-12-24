using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Shizuku;
using Bridge = FuFuJiii.Android.Shizuku.Interop.ShizukuBridge;

namespace FuFuJiii.Android.Shizuku;

// The agent port exposes only GetStatusAsync. Mutations require a resumed Activity.
internal sealed class AndroidShizukuClient : IAgentShizukuPort
{
    private readonly Context _context;
    private readonly Func<string, bool> _checkLocalCapabilityGranted;
    private readonly SemaphoreSlim _readers = new(2, 2);
    private readonly SemaphoreSlim _mutation = new(1, 1);

    public AndroidShizukuClient(Context context, Func<string, bool> checkLocalCapabilityGranted)
    {
        _context = context.ApplicationContext ?? context;
        _checkLocalCapabilityGranted = checkLocalCapabilityGranted;
        Bridge.Observe(_context);
    }

    public Task<ShizukuSnapshot> GetStatusAsync(CancellationToken ct = default) =>
        RunBoundedAsync(_readers, ShizukuPolicy.SnapshotTimeoutMs, _ => ReadSnapshotSync(), ct);

    public ShizukuSnapshot ReadSnapshotSync()
    {
        var installed = IsManagerInstalled();
        var permissions = ShizukuPolicy.Capabilities.ToDictionary(
            cap => cap, ReadLocalPermission, StringComparer.Ordinal);
        try
        {
            using var snapshot = Bridge.ReadBackend() ?? throw new ShizukuPolicyException("unavailable");
            var alive = snapshot.GetBoolean("alive");
            int? version = snapshot.ContainsKey("version") ? snapshot.GetInt("version") : null;
            int? uid = snapshot.ContainsKey("uid") ? snapshot.GetInt("uid") : null;
            bool? granted = snapshot.ContainsKey("granted") ? snapshot.GetBoolean("granted") : null;
            var state = ShizukuPolicy.ClassifyState(alive, installed, version, uid, granted);
            return new ShizukuSnapshot(state, installed, alive, version, uid, granted, permissions,
                snapshot.GetBoolean("error") ? "unavailable" : null);
        }
        catch (Exception)
        {
            return new ShizukuSnapshot("error", installed, false, null, null, null, permissions, "unavailable");
        }
    }

    public async Task<ShizukuSnapshot> RequestPermissionAsync(Activity activity, CancellationToken ct = default)
    {
        var before = await GetStatusAsync(ct).ConfigureAwait(false);
        if (before.State != "permissionRequired") return before;
        // The listener only signals completion. Re-read the actual permission after a reply.
        await RunBoundedAsync(_mutation, ShizukuPolicy.RequestTimeoutMs,
            signal => Bridge.RequestAuthorization(activity, 0, signal), ct).ConfigureAwait(false);
        return await GetStatusAsync(ct).ConfigureAwait(false);
    }

    // A dispatch result requires IPC. UI callers must use the asynchronous entry point.
    public bool RequestPermission(int requestCode = 4201)
    {
        if (Looper.MyLooper() == Looper.MainLooper || requestCode is <= 0 or > 0xffff) return false;
        var activity = Bridge.ForegroundActivity();
        if (activity is null) return false;
        try
        {
            return RunBoundedAsync(_mutation, ShizukuPolicy.RequestTimeoutMs,
                signal => Bridge.RequestAuthorization(activity, requestCode, signal), CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception) { return false; }
    }

    // Java displays a capability-specific confirmation for both entry points. A synchronous
    // call on the main thread cannot wait for that confirmation, so fail closed there.
    public string GrantSelfCapability(string capability)
    {
        if (!ShizukuPolicy.IsAllowedCapability(capability)) return "invalid_argument";
        var activity = Bridge.ForegroundActivity();
        if (activity is null || Looper.MyLooper() == Looper.MainLooper) return "unavailable";
        try { return GrantSelfCapabilityAsync(activity, capability).GetAwaiter().GetResult(); }
        catch (ShizukuPolicyException error) { return error.Code; }
        catch (Exception) { return "failed"; }
    }

    public async Task<string> GrantSelfCapabilityAsync(Activity activity, string capability, CancellationToken ct = default)
    {
        if (!ShizukuPolicy.IsAllowedCapability(capability)) return "invalid_argument";
        if (!ShizukuPolicy.IsSupported(capability, (int)Build.VERSION.SdkInt)) return "unsupported";
        var before = await GetStatusAsync(ct).ConfigureAwait(false);
        var permission = before.Permissions[capability];
        if (permission.Granted == true) return "alreadyGranted";
        if (permission.Granted is null) return "unavailable";
        if (before.State != "ready") return before.State;
        var status = await RunBoundedAsync(_mutation, ShizukuPolicy.GrantTimeoutMs,
            signal => Bridge.GrantConfirmed(activity, capability, signal), ct).ConfigureAwait(false);
        if (status == GrantStatus.Cancelled) return "cancelled";
        if (status == GrantStatus.Rejected) return "rejected";
        var after = await GetStatusAsync(ct).ConfigureAwait(false);
        if (status == GrantStatus.Timeout && after.Permissions[capability].Granted != true) return "timeout";
        return ShizukuPolicy.ClassifyOutcome(after.Permissions[capability], status);
    }

    private ShizukuPermission ReadLocalPermission(string capability)
    {
        var supported = ShizukuPolicy.IsSupported(capability, (int)Build.VERSION.SdkInt);
        try
        {
            bool? granted = _checkLocalCapabilityGranted(capability);
            if (granted == true && capability == "notifications")
                granted = (_context.GetSystemService(Context.NotificationService) as NotificationManager)?.AreNotificationsEnabled();
            return new ShizukuPermission(supported, granted);
        }
        catch (Exception) { return new ShizukuPermission(supported, null); }
    }

    private bool IsManagerInstalled()
    {
        try
        {
            var pm = _context.PackageManager;
            if (pm is null) return false;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                pm.GetPackageInfo(ShizukuPolicy.ManagerPackageName, PackageManager.PackageInfoFlags.Of(0L));
            else
                pm.GetPackageInfo(ShizukuPolicy.ManagerPackageName, 0);
            return true;
        }
        catch (Exception) { return false; }
    }

    // Retain a slot until the actual worker exits, including after an OEM Binder timeout.
    private static async Task<T> RunBoundedAsync<T>(SemaphoreSlim slots, long timeoutMs,
        Func<CancellationSignal, T> operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!slots.Wait(0)) throw new ShizukuPolicyException("busy");
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        var token = timeout.Token;
        var work = Task.Run(() =>
        {
            try
            {
                using var signal = new CancellationSignal();
                using var registration = token.Register(signal.Cancel);
                token.ThrowIfCancellationRequested();
                return operation(signal);
            }
            finally
            {
                slots.Release();
                timeout.Dispose();
            }
        });
        try { return await work.WaitAsync(token).ConfigureAwait(false); }
        catch (System.OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ShizukuPolicyException("timeout");
        }
    }
}
