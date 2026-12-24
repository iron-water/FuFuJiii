using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.OS;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Shizuku;
using Uri = Android.Net.Uri;

namespace FuFuJiii.Android.Shizuku;

[ContentProvider(
    ["${applicationId}.shizuku"],
    Name = "io.fufujiii.dotnet.preview.AndroidShizukuProvider",
    Enabled = true,
    Exported = true,
    MultiProcess = false,
    Permission = "android.permission.INTERACT_ACROSS_USERS_FULL")]
public sealed class AndroidShizukuProvider : ContentProvider
{
    internal const string MethodSendBinder = "sendBinder";
    internal const string MethodGetBinder = "getBinder";
    internal const string ExtraBinder = "moe.shizuku.privileged.api.intent.extra.BINDER";

    private static readonly object BinderGate = new();
    private static IBinder? _serviceBinder;

    public static IBinder? CurrentBinder
    {
        get { lock (BinderGate) return _serviceBinder; }
    }

    internal static void SetBinder(IBinder? binder)
    {
        lock (BinderGate)
            _serviceBinder = binder;
    }

    public override bool OnCreate() => true;

    public override Bundle? Call(string method, string? arg, Bundle? extras)
    {
        if (method == MethodSendBinder && extras is not null)
        {
            var binder = ExtractBinder(extras);
            if (binder is not null)
                SetBinder(binder);
            return new Bundle();
        }
        if (method == MethodGetBinder)
        {
            var reply = new Bundle();
            var binder = CurrentBinder;
            if (binder is not null)
                reply.PutBinder(ExtraBinder, binder);
            return reply;
        }
        return null;
    }

    private static IBinder? ExtractBinder(Bundle extras)
    {
        var direct = extras.GetBinder(ExtraBinder);
        if (direct is not null)
            return direct;
        try
        {
            extras.ClassLoader = Java.Lang.ClassLoader.SystemClassLoader;
            return extras.GetBinder("binder");
        }
        catch
        {
            return null;
        }
    }

    public override int Delete(Uri uri, string? selection, string[]? selectionArgs) => 0;
    public override string? GetType(Uri uri) => null;
    public override Uri? Insert(Uri uri, ContentValues? values) => null;
    public override ICursor? Query(Uri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder) => null;
    public override int Update(Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;
}

internal sealed class AndroidShizukuClient(
    Context context,
    Func<string, bool> checkLocalCapabilityGranted) : IAgentShizukuPort
{
    private const int TxGetVersion = 3;
    private const int TxGetUid = 4;
    private const int TxNewProcess = 8;
    private const int TxRequestPermission = 15;
    private const int TxCheckSelfPermission = 16;

    private const int ProcWaitFor = 4;
    private const int ProcDestroy = 6;

    private readonly Context _context = context.ApplicationContext ?? context;

    public Task<ShizukuSnapshot> GetStatusAsync(CancellationToken ct = default) =>
        Task.Run(ReadSnapshotSync, ct);

    public ShizukuSnapshot ReadSnapshotSync()
    {
        var managerInstalled = IsManagerInstalled();
        var binder = AndroidShizukuProvider.CurrentBinder ?? TryPullBinderFromManager();
        var alive = binder is not null && binder.PingBinder();
        int? version = null;
        int? uid = null;
        bool? granted = null;
        string? error = null;

        if (alive && binder is not null)
        {
            try
            {
                version = TransactInt(binder, TxGetVersion);
                uid = TransactInt(binder, TxGetUid);
                var perm = TransactInt(binder, TxCheckSelfPermission);
                granted = perm == (int)Permission.Granted;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }

        var sdk = (int)Build.VERSION.SdkInt;
        var perms = new Dictionary<string, ShizukuPermission>(StringComparer.Ordinal);
        foreach (var cap in ShizukuPolicy.Capabilities)
        {
            var supported = ShizukuPolicy.IsSupported(cap, sdk);
            perms[cap] = new ShizukuPermission(supported, supported ? checkLocalCapabilityGranted(cap) : null);
        }

        var state = ShizukuPolicy.ClassifyState(alive, managerInstalled, version, uid, granted);
        return new ShizukuSnapshot(state, managerInstalled, alive, version, uid, granted, perms, error);
    }

    public bool RequestPermission(int requestCode = 4201)
    {
        var binder = AndroidShizukuProvider.CurrentBinder ?? TryPullBinderFromManager();
        if (binder is null || !binder.PingBinder())
            return false;
        using var data = Parcel.Obtain()!;
        using var reply = Parcel.Obtain()!;
        try
        {
            data.WriteInterfaceToken(ShizukuPolicy.ServiceInterfaceDescriptor);
            data.WriteInt(requestCode);
            if (!binder.Transact(TxRequestPermission, data, reply, 0))
                return false;
            reply.ReadException();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string GrantSelfCapability(string capability)
    {
        var sdk = (int)Build.VERSION.SdkInt;
        if (!ShizukuPolicy.IsAllowedCapability(capability))
            return "invalid_argument";
        if (!ShizukuPolicy.IsSupported(capability, sdk))
            return "unsupported";

        var snapshot = ReadSnapshotSync();
        if (snapshot.State != "ready" || snapshot.BackendUid is null)
            return snapshot.State;

        var pkg = _context.PackageName ?? "";
        var identity = ShizukuIdentity.FromTrustedContext(pkg, pkg, _context.ApplicationInfo?.PackageName ?? "", Process.MyUid());
        if (!ShizukuPolicy.IsSelfCaller(identity, Process.MyUid(), snapshot.BackendUid.Value))
            return "rejected";

        var cmd = ShizukuPolicy.BuildGrantCommand(capability, sdk, identity);
        if (cmd is null)
            return "unsupported";

        var binder = AndroidShizukuProvider.CurrentBinder;
        if (binder is null || !binder.PingBinder())
            return "notRunning";

        var status = RunPrivilegedCommand(binder, cmd);
        var grantedNow = checkLocalCapabilityGranted(capability);
        return ShizukuPolicy.ClassifyOutcome(new ShizukuPermission(true, grantedNow), status);
    }

    private static int RunPrivilegedCommand(IBinder serviceBinder, IReadOnlyList<string> cmd)
    {
        IBinder? procBinder = null;
        using (var data = Parcel.Obtain()!)
        using (var reply = Parcel.Obtain()!)
        {
            try
            {
                data.WriteInterfaceToken(ShizukuPolicy.ServiceInterfaceDescriptor);
                data.WriteStringArray(cmd.ToArray());
                data.WriteStringArray(null);
                data.WriteString(null);
                if (!serviceBinder.Transact(TxNewProcess, data, reply, 0))
                    return GrantStatus.Failed;
                reply.ReadException();
                procBinder = reply.ReadStrongBinder();
            }
            catch
            {
                return GrantStatus.Failed;
            }
        }

        if (procBinder is null)
            return GrantStatus.Failed;

        try
        {
            using var waitData = Parcel.Obtain()!;
            using var waitReply = Parcel.Obtain()!;
            waitData.WriteInterfaceToken(ShizukuPolicy.RemoteProcessInterfaceDescriptor);
            if (!procBinder.Transact(ProcWaitFor, waitData, waitReply, 0))
                return GrantStatus.Failed;
            waitReply.ReadException();
            var exitCode = waitReply.ReadInt();
            return exitCode == 0 ? GrantStatus.Ok : GrantStatus.Failed;
        }
        catch
        {
            try
            {
                using var killData = Parcel.Obtain()!;
                using var killReply = Parcel.Obtain()!;
                killData.WriteInterfaceToken(ShizukuPolicy.RemoteProcessInterfaceDescriptor);
                procBinder.Transact(ProcDestroy, killData, killReply, 0);
            }
            catch { }
            return GrantStatus.Failed;
        }
    }

    private static int TransactInt(IBinder binder, int code)
    {
        using var data = Parcel.Obtain()!;
        using var reply = Parcel.Obtain()!;
        data.WriteInterfaceToken(ShizukuPolicy.ServiceInterfaceDescriptor);
        if (!binder.Transact(code, data, reply, 0))
            throw new InvalidOperationException($"Shizuku binder transaction {code} failed.");
        reply.ReadException();
        return reply.ReadInt();
    }

    private IBinder? TryPullBinderFromManager()
    {
        try
        {
            var uri = Uri.Parse($"content://{ShizukuPolicy.ManagerPackageName}.shizuku")!;
            var result = _context.ContentResolver?.Call(uri, AndroidShizukuProvider.MethodGetBinder, null, null);
            var binder = result?.GetBinder(AndroidShizukuProvider.ExtraBinder);
            if (binder is not null)
                AndroidShizukuProvider.SetBinder(binder);
            return binder;
        }
        catch
        {
            return null;
        }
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
        catch
        {
            return false;
        }
    }
}
