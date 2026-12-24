using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Shizuku;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class ShizukuTests
{
    private const string Package = "io.fufujiii.dotnet.preview";
    private static readonly ShizukuIdentity Profile = ShizukuIdentity.FromTrustedContext(
        Package, Package, Package, 1_010_234);

    [Fact]
    public void AgentCanOnlyQueryShizuku()
    {
        var port = Assert.Single(typeof(IAgentShizukuPort).GetMethods());
        Assert.Equal(nameof(IAgentShizukuPort.GetStatusAsync), port.Name);
        var definitions = new AgentToolRegistry().Definitions
            .Where(definition => definition.Name.Contains("shizuku", StringComparison.OrdinalIgnoreCase))
            .OrderBy(definition => definition.Name, StringComparer.Ordinal).ToArray();
        Assert.Equal(["device.shizuku_status", "shizuku.status"], definitions.Select(d => d.Name));
        Assert.All(definitions, definition =>
        {
            Assert.Equal(AgentToolRisk.Read, definition.Risk);
            Assert.Empty(definition.ArgumentKeys);
        });
    }

    [Fact]
    public void OnlyTrustedPackageAndProfileCanBeTargeted()
    {
        Assert.Equal(10, Profile.UserId);
        Assert.True(ShizukuPolicy.IsSelfCaller(Profile, Profile.Uid, 2000));
        Assert.True(ShizukuPolicy.IsSelfCaller(Profile, Profile.Uid, 0));
        Assert.False(ShizukuPolicy.IsSelfCaller(Profile, 10_234, 2000));
        Assert.False(ShizukuPolicy.IsSelfCaller(Profile, Profile.Uid, 1000));
        foreach (var uid in new[] { -1, 0, 2000, 9999, 20_000, 109_999 })
            Assert.Throws<ShizukuPolicyException>(() => ShizukuIdentity.FromTrustedContext(Package, Package, Package, uid));
        foreach (var malformed in new[] { "", Package + "\n", Package + " ", "single", "a.1b" })
            Assert.Throws<ShizukuPolicyException>(() => ShizukuIdentity.FromTrustedContext(malformed, malformed, malformed, Profile.Uid));
        Assert.Throws<ShizukuPolicyException>(() => ShizukuIdentity.FromTrustedContext(Package, Package, "other.app", Profile.Uid));
    }

    [Theory]
    [InlineData("usageAccess", 21, "GET_USAGE_STATS")]
    [InlineData("overlay", 23, "SYSTEM_ALERT_WINDOW")]
    [InlineData("exactAlarms", 31, "SCHEDULE_EXACT_ALARM")]
    [InlineData("notifications", 33, "android.permission.POST_NOTIFICATIONS")]
    public void FixedOperationsPreserveAndroidUserAndSdkGate(string capability, int sdk, string operation)
    {
        Assert.Null(ShizukuPolicy.BuildGrantCommand(capability, sdk - 1, Profile));
        string[] expected = capability == "notifications"
            ? ["/system/bin/pm", "grant", "--user", "10", Package, operation]
            : ["/system/bin/appops", "set", "--user", "10", Package, operation, "allow"];
        Assert.Equal(expected, ShizukuPolicy.BuildGrantCommand(capability, sdk, Profile));
    }

    [Fact]
    public void UnknownOrExpandedCapabilitiesFailClosed()
    {
        Assert.Equal(["notifications", "usageAccess", "overlay", "exactAlarms"], ShizukuPolicy.Capabilities);
        Assert.False(ShizukuPolicy.IsAllowedCapability(null));
        foreach (var invalid in new[] { "shizuku", "grant", "overlay ", "Overlay", "notifications\n", "other.app" })
        {
            Assert.False(ShizukuPolicy.IsSupported(invalid, 37));
            var error = Assert.Throws<ShizukuPolicyException>(() => ShizukuPolicy.BuildGrantCommand(invalid, 37, Profile));
            Assert.Equal("invalid_argument", error.Code);
        }
    }

    [Fact]
    public void UnknownStateAndProcessExitAreNeverProofOfPermission()
    {
        Assert.Equal("error", ShizukuPolicy.ClassifyState(true, true, null, 2000, true));
        Assert.Equal("error", ShizukuPolicy.ClassifyState(true, true, 13, null, true));
        Assert.Equal("error", ShizukuPolicy.ClassifyState(true, true, 13, 2000, null));
        Assert.Equal("notRunning", ShizukuPolicy.ClassifyState(false, true, 13, 2000, true));
        Assert.Equal("notInstalled", ShizukuPolicy.ClassifyState(false, false, null, null, null));
        Assert.Equal("unconfirmed", ShizukuPolicy.ClassifyOutcome(new(true, null), GrantStatus.Ok));
        Assert.Equal("unconfirmed", ShizukuPolicy.ClassifyOutcome(new(true, false), GrantStatus.Ok));
        Assert.Equal("failed", ShizukuPolicy.ClassifyOutcome(new(true, false), GrantStatus.Timeout));
        Assert.Equal("granted", ShizukuPolicy.ClassifyOutcome(new(true, true), GrantStatus.Ok));
        Assert.Equal("unsupported", ShizukuPolicy.ClassifyOutcome(new(false, true), GrantStatus.Ok));
    }
}
