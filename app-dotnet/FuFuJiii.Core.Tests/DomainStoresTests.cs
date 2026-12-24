using FuFuJiii.Core.Momentum;
using FuFuJiii.Core.Notifications;
using FuFuJiii.Core.Shizuku;
using FuFuJiii.Core.Storage;
using FuFuJiii.Core.Supervision;
using FuFuJiii.Core.Wellbeing;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class DomainStoresTests
{
    [Fact]
    public void SupervisionStore_CasVersionConflict_Cooldown_And_IdempotentFeedback()
    {
        long now = 1_700_000_000_000L;
        var store = new SupervisionStore(new InMemoryKeyValueStore(), () => now);
        var r1 = new SupervisionRule("rule-1", "少刷短视频", "avoidApp", "com.video.app", now - 1000, now + 3_600_000, true, 10);

        var draft = store.PrepareDraft([r1]);
        Assert.Equal(["rule-1"], draft.AddedIds);

        var snap = store.CommitDraft([r1], draft.BaseVersion);
        Assert.Single(snap.Rules);
        Assert.Throws<SupervisionException>(() => store.CommitDraft([], draft.BaseVersion));

        store.SetEnabled(true);
        var fired1 = store.EvaluateForeground("com.video.app", now);
        Assert.Single(fired1);
        Assert.Empty(store.EvaluateForeground("com.video.app", now + 5 * 60_000L));
        Assert.Single(store.EvaluateForeground("com.video.app", now - 500));

        var fb1 = store.ApplyFeedback("op-1", "snooze", "rule-1", 30);
        var fbReplay = store.ApplyFeedback("op-1", "snooze", "rule-1", 30);
        Assert.Equal(fb1.AtMs, fbReplay.AtMs);
        Assert.Throws<SupervisionException>(() => store.ApplyFeedback("op-1", "disable", "rule-1", null));
        Assert.Empty(store.EvaluateForeground("com.video.app", now + 20 * 60_000L));
    }

    [Fact]
    public void ForegroundReducer_TracksTransitions_AndClearsOnScreenOff()
    {
        var reducer = new ForegroundReducer(1000);
        var state = reducer.Reduce(
        [
            new ForegroundEvent(ForegroundEventKind.Resumed, "com.old.app", 500),
            new ForegroundEvent(ForegroundEventKind.Resumed, "com.demo.app", 1500),
        ], 2000);
        Assert.Equal("com.demo.app", state.PackageName);

        var cleared = reducer.Reduce([new ForegroundEvent(ForegroundEventKind.ScreenNonInteractive, null, 2100)], 2200);
        Assert.Null(cleared.PackageName);
    }

    [Fact]
    public void NotificationReplyStore_EvictsOldestReviewed_EnforcesPrivacyBoundary()
    {
        long now = 10_000;
        var store = new NotificationReplyStore(new InMemoryKeyValueStore(), () => now += 10);

        var first = store.RecordReply("pub-0", "r1", "提醒", "秘密正文-绝不能发给模型");
        var dup = store.RecordReply("pub-0", "r1", "提醒", "忽略重复");
        Assert.Equal(first.Id, dup.Id);

        for (var i = 1; i < NotificationReplyStore.MaxItems; i++)
            store.RecordReply($"pub-{i}", "r1", "提醒", $"内容 {i}");

        Assert.Throws<NotificationReplyException>(() => store.RecordReply("pub-overflow", "r1", "提醒", "溢出"));

        store.MarkReviewed(first.Id);
        var added = store.RecordReply("pub-50", "r1", "提醒", "新消息");
        Assert.Equal(NotificationReplyStore.MaxItems, store.ListAll().Count);
        Assert.DoesNotContain(store.ListAll(), x => x.Id == first.Id);
        Assert.Contains(store.ListAll(), x => x.Id == added.Id);

        var modelFacts = FuFuJiiiJson.Canonical(store.GetSummary().ToModelFacts());
        Assert.DoesNotContain("秘密正文", modelFacts);
        Assert.DoesNotContain("新消息", modelFacts);
    }

    [Fact]
    public void MomentumStore_PendingBlocksNew_PrecedentPreservesActive_ViolationArchives()
    {
        long now = 1_000_000;
        var store = new MomentumStore(new InMemoryKeyValueStore(), () => now += 100);
        var op1 = Guid.NewGuid().ToString();
        var ruleUuid = Guid.NewGuid().ToString();

        var c1 = store.CreateCommitment(op1, "早睡承诺", "23点前放下手机", "observable", [ruleUuid]);
        var c1Replay = store.CreateCommitment(op1, "早睡承诺", "23点前放下手机", "observable", [ruleUuid]);
        Assert.Equal(c1.Id, c1Replay.Id);

        var pv1 = store.RaiseVerdict(Guid.NewGuid().ToString(), c1.Id, "observation", ["ev-1"]);
        Assert.Throws<MomentumException>(() =>
            store.CreateCommitment(Guid.NewGuid().ToString(), "第二条", "规则", "selfReport", []));

        var precId = Guid.NewGuid().ToString();
        var v1 = store.DecideVerdict(Guid.NewGuid().ToString(), pv1.Id, "precedent", precId, "加班紧急发布例外");
        Assert.Equal("precedent", v1.Outcome);
        var snap1 = store.GetSnapshot();
        Assert.Equal("active", snap1.Commitments.Single(c => c.Id == c1.Id).Status);
        Assert.Single(snap1.Precedents);

        var pv2 = store.RaiseVerdict(Guid.NewGuid().ToString(), c1.Id, "selfReport", ["ev-2"]);
        var v2 = store.DecideVerdict(Guid.NewGuid().ToString(), pv2.Id, "violation");
        Assert.Equal("violation", v2.Outcome);
        Assert.Equal("archived", store.GetSnapshot().Commitments.Single(c => c.Id == c1.Id).Status);
    }

    [Fact]
    public void ShizukuPolicy_EnforcesSelfPackage_FourCapabilities_AndVersion13()
    {
        var id = ShizukuIdentity.FromTrustedContext("io.fufujiii.dotnet.preview", "io.fufujiii.dotnet.preview", "io.fufujiii.dotnet.preview", 10_234);
        Assert.Equal(0, id.UserId);
        Assert.Throws<ShizukuPolicyException>(() =>
            ShizukuIdentity.FromTrustedContext("io.fufujiii.dotnet.preview", "com.evil.app", "io.fufujiii.dotnet.preview", 10_234));

        var notifCmd = ShizukuPolicy.BuildGrantCommand("notifications", 34, id);
        Assert.NotNull(notifCmd);
        Assert.Equal("/system/bin/pm", notifCmd![0]);
        Assert.Null(ShizukuPolicy.BuildGrantCommand("notifications", 32, id));

        var usageCmd = ShizukuPolicy.BuildGrantCommand("usageAccess", 34, id);
        Assert.Equal(["/system/bin/appops", "set", "--user", "0", "io.fufujiii.dotnet.preview", "GET_USAGE_STATS", "allow"], usageCmd);

        Assert.Equal("ready", ShizukuPolicy.ClassifyState(true, true, 13, 2000, true));
        Assert.Equal("unsupported", ShizukuPolicy.ClassifyState(true, true, 12, 2000, true));
        Assert.Equal("unsupported", ShizukuPolicy.ClassifyState(true, true, 13, 10234, true));
        Assert.Equal("permissionRequired", ShizukuPolicy.ClassifyState(true, true, 13, 0, false));
    }

    [Fact]
    public void WellbeingStore_And_DatabaseBackupCoordinator_RollbackOnCorrupt()
    {
        long now = 500_000;
        var store = new WellbeingStore(new InMemoryKeyValueStore(), () => now);
        store.UpsertRestriction(new AppRestriction("com.social.app", 30, true, false, true));
        var focus = store.StartFocusSession("深度工作", 25, ["com.social.app"]);
        Assert.True(focus.Active);
        Assert.NotNull(store.GetSnapshot().ActiveFocusSession);

        now += 26 * 60_000L;
        Assert.Null(store.GetSnapshot().ActiveFocusSession);

        var tempDir = Path.Combine(Path.GetTempPath(), "fufujiii-db-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var live = Path.Combine(tempDir, "live.db");
            var backup = Path.Combine(tempDir, "backup.db");
            var goodBytes = new byte[512];
            "SQLite format 3\0"u8.CopyTo(goodBytes);
            goodBytes[100] = 0x42;
            File.WriteAllBytes(live, goodBytes);

            DatabaseBackupCoordinator.ExportBackup(live, backup);
            Assert.True(File.Exists(backup));

            var badBackup = Path.Combine(tempDir, "bad.db");
            var badBytes = new byte[512];
            "SQLite format 3\0"u8.CopyTo(badBytes);
            badBytes[100] = 0x99;
            File.WriteAllBytes(badBackup, badBytes);

            Assert.Throws<WellbeingException>(() =>
                DatabaseBackupCoordinator.RestoreBackup(badBackup, live, path => File.ReadAllBytes(path)[100] == 0x42));
            Assert.Equal(0x42, File.ReadAllBytes(live)[100]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
