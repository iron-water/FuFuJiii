using System.Text.RegularExpressions;

namespace FuFuJiii.Core.Shizuku;

public sealed class ShizukuPolicyException : Exception
{
    public string Code { get; }
    public ShizukuPolicyException(string code, string? message = null) : base(message ?? code) => Code = code;
}

public static class GrantStatus
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int Timeout = 2;
    public const int Unsupported = 3;
    public const int Rejected = 4;
    public const int Cancelled = 5;
}

public sealed record ShizukuIdentity
{
    private static readonly Regex PackageRegex = new(
        "^[A-Za-z][A-Za-z0-9_]*(\\.[A-Za-z][A-Za-z0-9_]*)+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string PackageName { get; }
    public int Uid { get; }
    public int UserId { get; }

    private ShizukuIdentity(string packageName, int uid, int userId)
    {
        PackageName = packageName;
        Uid = uid;
        UserId = userId;
    }

    /// <summary>All arguments originate from trusted build metadata / Android Context, never IPC input.</summary>
    public static ShizukuIdentity FromTrustedContext(
        string buildPackage,
        string contextPackage,
        string appPackage,
        int uid)
    {
        var appId = uid % 100_000;
        if (!PackageRegex.IsMatch(buildPackage) ||
            !string.Equals(buildPackage, contextPackage, StringComparison.Ordinal) ||
            !string.Equals(buildPackage, appPackage, StringComparison.Ordinal) ||
            uid < 0 ||
            appId is < 10_000 or > 19_999)
        {
            throw new ShizukuPolicyException("unavailable");
        }
        return new ShizukuIdentity(buildPackage, uid, uid / 100_000);
    }
}

public sealed record ShizukuPermission(bool Supported, bool? Granted)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["supported"] = Supported,
        ["granted"] = Granted,
    };
}

public sealed record ShizukuSnapshot(
    string State,
    bool ManagerInstalled,
    bool BinderAlive,
    int? BackendVersion,
    int? BackendUid,
    bool? PermissionGranted,
    IReadOnlyDictionary<string, ShizukuPermission> Permissions,
    string? Error = null)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["state"] = State,
        ["managerInstalled"] = ManagerInstalled,
        ["binderAlive"] = BinderAlive,
        ["backendVersion"] = BackendVersion,
        ["backendUid"] = BackendUid,
        ["permissionGranted"] = PermissionGranted,
        ["permissions"] = Permissions.ToDictionary(static kv => kv.Key, static kv => (object?)kv.Value.ToMap(), StringComparer.Ordinal),
        ["error"] = Error,
    };
}

public static class ShizukuPolicy
{
    public const string ManagerPackageName = "moe.shizuku.privileged.api";
    public const string ServiceInterfaceDescriptor = "moe.shizuku.server.IShizukuService";
    public const string ApplicationInterfaceDescriptor = "moe.shizuku.server.IShizukuApplication";
    public const string RemoteProcessInterfaceDescriptor = "moe.shizuku.server.IRemoteProcess";
    public const int MinBackendVersion = 13;
    public const long SnapshotTimeoutMs = 10_000;
    public const long RequestTimeoutMs = 45_000;
    public const long GrantTimeoutMs = 20_000;
    public const long CommandTimeoutMs = 6_000;
    public const int OutputLimitBytes = 64 * 1024;

    public static readonly IReadOnlyList<string> Capabilities =
    [
        "notifications",
        "usageAccess",
        "overlay",
        "exactAlarms",
    ];

    public static bool IsAllowedCapability(string? capability) =>
        capability is not null && Capabilities.Contains(capability, StringComparer.Ordinal);

    public static bool IsSelfCaller(ShizukuIdentity identity, int callerUid, int backendUid) =>
        callerUid == identity.Uid && (backendUid == 0 || backendUid == 2000);

    public static bool IsSupported(string capability, int sdkInt) => capability switch
    {
        "notifications" => sdkInt >= 33,
        "usageAccess" => sdkInt >= 21,
        "overlay" => sdkInt >= 23,
        "exactAlarms" => sdkInt >= 31,
        _ => false,
    };

    public static IReadOnlyList<string>? BuildGrantCommand(string capability, int sdkInt, ShizukuIdentity identity)
    {
        if (!IsAllowedCapability(capability))
            throw new ShizukuPolicyException("invalid_argument");
        if (!IsSupported(capability, sdkInt))
            return null;

        var user = identity.UserId.ToString();
        if (capability == "notifications")
        {
            return
            [
                "/system/bin/pm", "grant", "--user", user, identity.PackageName,
                "android.permission.POST_NOTIFICATIONS",
            ];
        }

        var op = capability switch
        {
            "usageAccess" => "GET_USAGE_STATS",
            "overlay" => "SYSTEM_ALERT_WINDOW",
            _ => "SCHEDULE_EXACT_ALARM",
        };
        return ["/system/bin/appops", "set", "--user", user, identity.PackageName, op, "allow"];
    }

    public static string ClassifyState(
        bool alive,
        bool managerInstalled,
        int? version,
        int? uid,
        bool? granted) =>
        !alive
            ? (managerInstalled ? "notRunning" : "notInstalled")
            : version is null ? "error"
            : version < MinBackendVersion ? "unsupported"
            : uid is null ? "error"
            : uid is not (0 or 2000) ? "unsupported"
            : granted is null ? "error"
            : granted.Value ? "ready"
            : "permissionRequired";

    public static string ClassifyOutcome(ShizukuPermission permission, int status) =>
        !permission.Supported ? "unsupported"
        : permission.Granted == true ? "granted"
        : status == GrantStatus.Ok ? "unconfirmed"
        : status == GrantStatus.Unsupported ? "unsupported"
        : "failed";
}
