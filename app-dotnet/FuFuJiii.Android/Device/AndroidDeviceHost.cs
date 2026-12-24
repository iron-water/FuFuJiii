using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Android.Views.Accessibility;
using FuFuJiii.Android.Sandbox;
using FuFuJiii.Android.Shizuku;
using FuFuJiii.Android.Storage;
using FuFuJiii.Android.Supervision;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Momentum;
using FuFuJiii.Core.Notifications;
using FuFuJiii.Core.Sandbox;
using FuFuJiii.Core.Shizuku;
using FuFuJiii.Core.Supervision;
using FuFuJiii.Core.Wellbeing;
using Uri = Android.Net.Uri;

namespace FuFuJiii.Android.Device;

internal sealed class AndroidPermissionsService(Context context) : IAgentPermissionPort
{
    private readonly Context _context = context.ApplicationContext ?? context;

    public bool HasUsageAccess()
    {
        try
        {
            var appOps = _context.GetSystemService(Context.AppOpsService) as AppOpsManager;
            if (appOps is null) return false;
            var uid = Process.MyUid();
            var pkg = _context.PackageName!;
            var mode = OperatingSystem.IsAndroidVersionAtLeast(29) && !OperatingSystem.IsAndroidVersionAtLeast(36)
                ? appOps.UnsafeCheckOpNoThrow(AppOpsManager.OpstrGetUsageStats, uid, pkg)
                : appOps.CheckOpNoThrow(AppOpsManager.OpstrGetUsageStats, uid, pkg);
            return mode == AppOpsManagerMode.Allowed;
        }
        catch { return false; }
    }

    public bool HasNotifications()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            _context.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted) return false;
        var nm = _context.GetSystemService(Context.NotificationService) as NotificationManager;
        return nm?.AreNotificationsEnabled() == true;
    }

    public bool HasOverlay() => Settings.CanDrawOverlays(_context);

    public bool HasExactAlarms()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31))
            return true;
        var am = _context.GetSystemService(Context.AlarmService) as AlarmManager;
        return am?.CanScheduleExactAlarms() ?? false;
    }

    public bool HasAccessibility()
    {
        try
        {
            var am = _context.GetSystemService(Context.AccessibilityService) as AccessibilityManager;
            return am?.IsEnabled ?? false;
        }
        catch { return false; }
    }

    public bool IsCapabilityGranted(string capability) => capability switch
    {
        "batteryOptimization" => (_context.GetSystemService(Context.PowerService) as PowerManager)
            ?.IsIgnoringBatteryOptimizations(_context.PackageName!) == true,
        "usageAccess" => HasUsageAccess(),
        "notifications" => HasNotifications(),
        "overlay" => HasOverlay(),
        "exactAlarms" => HasExactAlarms(),
        _ => false,
    };

    public Task<bool> OpenCapabilitySettingsAsync(string capability, CancellationToken ct = default)
    {
        try
        {
            Intent? intent = capability switch
            {
                "batteryOptimization" => new Intent(Settings.ActionRequestIgnoreBatteryOptimizations, Uri.Parse($"package:{_context.PackageName}")),
                "usageAccess" => new Intent(Settings.ActionUsageAccessSettings),
                "notifications" => new Intent(Settings.ActionAppNotificationSettings)
                    .PutExtra(Settings.ExtraAppPackage, _context.PackageName),
                "overlay" => new Intent(Settings.ActionManageOverlayPermission, Uri.Parse($"package:{_context.PackageName}")),
                "exactAlarms" when OperatingSystem.IsAndroidVersionAtLeast(31) =>
                    new Intent(Settings.ActionRequestScheduleExactAlarm, Uri.Parse($"package:{_context.PackageName}")),
                "shizuku" => _context.PackageManager?.GetLaunchIntentForPackage(ShizukuPolicy.ManagerPackageName)
                    ?? new Intent(Settings.ActionApplicationDetailsSettings, Uri.Parse($"package:{_context.PackageName}")),
                _ => new Intent(Settings.ActionApplicationDetailsSettings, Uri.Parse($"package:{_context.PackageName}")),
            };
            if (intent is null) return Task.FromResult(false);
            intent.AddFlags(ActivityFlags.NewTask);
            _context.StartActivity(intent);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}

internal sealed class AndroidDeviceStatusService(AndroidPermissionsService perms) : IAgentDevicePort
{
    public Task<DeviceStatusSnapshot> GetDeviceStatusAsync(CancellationToken ct = default)
    {
        var abis = Build.SupportedAbis ?? [];
        var primaryAbi = abis.Count > 0 ? abis[0] : "unknown";
        return Task.FromResult(new DeviceStatusSnapshot(
            Build.Model ?? "Unknown",
            Build.Manufacturer ?? "Unknown",
            (int)Build.VERSION.SdkInt,
            primaryAbi,
            perms.HasUsageAccess(),
            perms.HasNotifications(),
            perms.HasOverlay(),
            perms.HasExactAlarms(),
            perms.HasAccessibility()));
    }
}

internal sealed class AndroidUsageStatsService(Context context, AndroidPermissionsService perms) : IAgentUsagePort
{
    private readonly Context _context = context.ApplicationContext ?? context;

    public Task<UsageTodaySnapshot> GetTodayUsageAsync(CancellationToken ct = default) =>
        Task.Run(() =>
        {
            if (!perms.HasUsageAccess())
                return new UsageTodaySnapshot(false, 0, [], "usage_permission_required");

            try
            {
                var usm = _context.GetSystemService(Context.UsageStatsService) as UsageStatsManager;
                if (usm is null)
                    return new UsageTodaySnapshot(true, 0, [], "usage_service_unavailable");

                var now = DateTimeOffset.Now;
                var startOfDay = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
                var stats = usm.QueryUsageStats(UsageStatsInterval.Daily, startOfDay.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds());
                if (stats is null)
                    return new UsageTodaySnapshot(true, 0, []);

                var aggregated = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var item in stats)
                {
                    var pkg = item.PackageName;
                    var ms = item.TotalTimeInForeground;
                    if (string.IsNullOrEmpty(pkg) || ms <= 0)
                        continue;
                    aggregated[pkg] = aggregated.GetValueOrDefault(pkg) + ms;
                }

                var pm = _context.PackageManager;
                var top = aggregated
                    .OrderByDescending(static kv => kv.Value)
                    .Take(10)
                    .Select(kv => new AppUsageEntry(kv.Key, ResolveLabel(pm, kv.Key), kv.Value))
                    .ToList();
                var total = aggregated.Values.Sum();
                return new UsageTodaySnapshot(true, total, top);
            }
            catch (Exception ex)
            {
                return new UsageTodaySnapshot(true, 0, [], ex.Message);
            }
        }, ct);

    private static string ResolveLabel(PackageManager? pm, string packageName)
    {
        if (pm is null) return packageName;
        try
        {
            var appInfo = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? pm.GetApplicationInfo(packageName, PackageManager.ApplicationInfoFlags.Of(0L))
                : pm.GetApplicationInfo(packageName, 0);
            return pm.GetApplicationLabel(appInfo)?.ToString() ?? packageName;
        }
        catch
        {
            return packageName;
        }
    }
}

internal sealed class AndroidAppHost
{
    private static readonly object InitGate = new();
    private static AndroidAppHost? _instance;

    public SupervisionStore SupervisionStore { get; }
    public NotificationReplyStore NotificationReplyStore { get; }
    public MomentumStore MomentumStore { get; }
    public WellbeingStore WellbeingStore { get; }
    public AndroidWellbeingDatabase WellbeingDatabase { get; }
    public AndroidSecretStore SecretStore { get; }
    public AndroidPermissionsService Permissions { get; }
    public AndroidDeviceStatusService DeviceStatus { get; }
    public AndroidUsageStatsService UsageStats { get; }
    public AndroidShizukuClient Shizuku { get; }
    private readonly object _nodeGate = new();
    private AndroidTailscaleNode? _tailscale;
    public AndroidTailscaleNode Tailscale
    {
        get { lock (_nodeGate) return _tailscale ??= new AndroidTailscaleNode(_appContext); }
    }

    public void ReleaseNetworkNode()
    {
        AndroidTailscaleNode? node;
        lock (_nodeGate) { node = _tailscale; _tailscale = null; }
        // The helper may be waiting on a bounded local RPC. Teardown must not block the Android main thread.
        if (node is not null) _ = Task.Run(node.Dispose);
    }
    public SandboxManagerCore SandboxManager { get; }
    public ManagerSandboxPort SandboxPort => Agent.Sandbox ?? throw new InvalidOperationException("请先打开会话。");
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ProjectWorkspace> _workspaces = new(StringComparer.Ordinal);
    public ProjectWorkspace GetWorkspace(ManagerSandboxPort sandbox) => _workspaces.GetOrAdd(sandbox.ProjectId, id =>
    {
        var root = sandbox.WorkspaceRoot;
        var git = AndroidCheckpointGit.TryCreate(_appContext);
        ProjectHistory? history = null;
        if (git is not null)
        {
            var histories = Directory.CreateDirectory(Path.Combine(_filesRoot, "project-history"));
            history = new ProjectHistory(root, Path.Combine(histories.FullName, id), git);
        }
        return new ProjectWorkspace(id, root, history)
        {
            AllowRegularFile = static path =>
            {
                try
                {
                    using var stat = global::Android.Systems.Os.Lstat(path);
                    return stat is { StNlink: 1 } && global::Android.Systems.OsConstants.S_ISREG(stat.StMode);
                }
                catch (global::Android.Systems.ErrnoException) { return false; }
            }
        };
    });
    public SessionProjects Projects { get; }
    public FileAgentSessionStore SessionStore { get; }
    public AgentToolRegistry ToolRegistry { get; }
    public AndroidAgentHost Agent { get; }
    internal global::FuFuJiii.Core.Remote.RemoteHostController Remote { get; }
    public ReminderStore Reminders { get; }
    public string LocalHostId
    {
        get
        {
            lock (InitGate)
            {
                using var prefs = _appContext.GetSharedPreferences("phone-host", FileCreationMode.Private)!;
                var existing = prefs.GetString("id", null);
                if (Guid.TryParseExact(existing, "N", out var id) && id != Guid.Empty) return existing!;
                var created = Guid.NewGuid().ToString("N");
                if (prefs.Edit()?.PutString("id", created)?.Commit() != true) throw new IOException("无法保存手机宿主标识。");
                return created;
            }
        }
    }

    private readonly Context _appContext;
    private readonly string _filesRoot;
    private AndroidAppHost(Context appContext)
    {
        _appContext = appContext;
        // Android may expose the primary user's private data through an OS-owned alias.
        // Resolve only the trusted context root. All paths below it still undergo link checks.
        var filesDir = _filesRoot = appContext.FilesDir!.CanonicalPath;
        var cacheDir = appContext.CacheDir!.AbsolutePath;
        var nativeDir = appContext.ApplicationInfo!.NativeLibraryDir!;

        SupervisionStore = new SupervisionStore(new AndroidKeyValueStore(
            appContext.GetSharedPreferences(SupervisionStore.PrefsName, FileCreationMode.Private)!));
        NotificationReplyStore = new NotificationReplyStore(new AndroidKeyValueStore(
            appContext.GetSharedPreferences(NotificationReplyStore.PrefsName, FileCreationMode.Private)!));
        MomentumStore = new MomentumStore(new AndroidKeyValueStore(
            appContext.GetSharedPreferences(MomentumStore.PrefsName, FileCreationMode.Private)!));
        WellbeingStore = new WellbeingStore(new AndroidKeyValueStore(
            appContext.GetSharedPreferences(WellbeingStore.PrefsName, FileCreationMode.Private)!));
        WellbeingDatabase = new AndroidWellbeingDatabase(appContext);
        WellbeingDatabase.EnsureInitialized();
        SecretStore = new AndroidSecretStore(appContext);
        Permissions = new AndroidPermissionsService(appContext);
        DeviceStatus = new AndroidDeviceStatusService(Permissions);
        UsageStats = new AndroidUsageStatsService(appContext, Permissions);
        Shizuku = new AndroidShizukuClient(appContext, Permissions.IsCapabilityGranted);

        var sandboxBase = Path.Combine(filesDir, "sandbox");
        var installer = new AndroidRuntimeInstaller(appContext, Path.Combine(sandboxBase, "runtime"));
        var runner = new AndroidSandboxProcessRunner(nativeDir, Path.Combine(cacheDir, "sandbox-tmp"), installer);
        SandboxManager = new SandboxManagerCore(sandboxBase, installer, runner);
        Projects = new SessionProjects(new AndroidKeyValueStore(
            appContext.GetSharedPreferences("agent-host", FileCreationMode.Private)!));
        SessionStore = new FileAgentSessionStore(Path.Combine(filesDir, "sessions"));
        Reminders = new ReminderStore(new AndroidKeyValueStore(
            appContext.GetSharedPreferences(ReminderStore.PrefsName, FileCreationMode.Private)!));
        ToolRegistry = new AgentToolRegistry();

        Agent = new AndroidAgentHost(this);
        Remote = new(new global::FuFuJiii.Android.Remote.RemoteCredentialStore(appContext),
            global::Android.OS.SystemClock.ElapsedRealtime,
            new FuFuCode.Core.Backend.SessionMirrorStore(Path.Combine(filesDir, "remote-mirrors")));
    }

    public static AndroidAppHost Get(Context context)
    {
        if (_instance is not null)
            return _instance;
        lock (InitGate)
        {
            _instance ??= new AndroidAppHost(context.ApplicationContext ?? context);
            return _instance;
        }
    }

    public AgentToolRunner CreateToolRunner(ManagerSandboxPort sandbox) => new(ToolRegistry, new AgentPorts(
        new StoreSupervisionPort(SupervisionStore, enabled => AndroidSupervisionService.SyncServiceState(_appContext, enabled)),
        new StoreNotificationPort(NotificationReplyStore), DeviceStatus, UsageStats, Shizuku, Permissions, sandbox,
        new StoreMomentumPort(MomentumStore)));
}
