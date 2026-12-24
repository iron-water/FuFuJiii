using System.Text.Json;
using FuFuJiii.Core.Notifications;
using FuFuJiii.Core.Storage;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class ReminderStoreTests
{
    private static readonly TimeZoneInfo PlusEight =
        TimeZoneInfo.CreateCustomTimeZone("Test+8", TimeSpan.FromHours(8), "Test+8", "Test+8");

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));

    private static string DocJson(ReminderDocument document) =>
        JsonSerializer.Serialize(document, FuFuJiiiJson.Compact);

    private static TimeZoneInfo CreateDstZone()
    {
        // 基准 +01:00，夏令时 +02:00：3 月最后周日 02:00 起，10 月最后周日 03:00 止。
        var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday);
        var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Unspecified),
            new DateTime(2035, 12, 31, 0, 0, 0, DateTimeKind.Unspecified),
            TimeSpan.FromHours(1),
            start,
            end);
        return TimeZoneInfo.CreateCustomTimeZone("Test-DST", TimeSpan.FromHours(1), "Test-DST", "Test-Std", "Test-DST", new[] { rule });
    }

    private sealed class CountingStore : IKeyValueStore
    {
        private readonly InMemoryKeyValueStore _inner = new();
        public int Commits { get; private set; }
        public bool FailNextCommit { get => _inner.FailNextCommit; set => _inner.FailNextCommit = value; }
        public bool ContainsKey(string key) => _inner.ContainsKey(key);
        public string? GetString(string key, string? defaultValue = null) => _inner.GetString(key, defaultValue);
        public bool GetBool(string key, bool defaultValue = false) => _inner.GetBool(key, defaultValue);
        public bool Commit(IReadOnlyDictionary<string, object?> updates, IReadOnlyCollection<string>? removals = null)
        {
            Commits++;
            return _inner.Commit(updates, removals);
        }
    }

    [Fact]
    public void Commands_CreateListCancel()
    {
        var store = new ReminderStore(new InMemoryKeyValueStore(), PlusEight);
        var now = Local(2026, 12, 20, 8, 0);

        Assert.False(store.TryHandleCommand("今天天气不错", now, out var ignored));
        Assert.Equal(string.Empty, ignored);
        Assert.False(store.TryHandleCommand("/help", now, out var ignoredHelp));
        Assert.Equal(string.Empty, ignoredHelp);

        Assert.True(store.TryHandleCommand("/remind 2026-12-25 09:30 喝水", now, out var created1));
        Assert.Contains("已创建提醒 r1", created1);
        Assert.Contains("2026-12-25 09:30+08:00", created1);

        Assert.True(store.TryHandleCommand("/remind +15m 站起来活动", now, out var created2));
        Assert.Contains("已创建提醒 r2", created2);
        Assert.Contains("2026-12-20 08:15+08:00", created2);

        var all = store.ListAll();
        Assert.Equal(2, all.Count);
        // 按到期时间升序：r2（08:15）在 r1（12-25）之前；NotificationId 即序号（宿主用通知 tag 区分）
        Assert.Equal(new ReminderItem("r2", "站起来活动", now.AddMinutes(15).ToUnixTimeMilliseconds(), 2), all[0]);
        Assert.Equal(new ReminderItem("r1", "喝水", Local(2026, 12, 25, 9, 30).ToUnixTimeMilliseconds(), 1), all[1]);

        Assert.True(store.TryHandleCommand("/reminders", now, out var listed));
        var lines = listed.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("待发送提醒（2 条）：", lines[0]);
        Assert.Equal("r2 · 2026-12-20 08:15+08:00 · 站起来活动", lines[1]);
        Assert.Equal("r1 · 2026-12-25 09:30+08:00 · 喝水", lines[2]);

        Assert.True(store.TryHandleCommand("/cancel-reminder r1", now, out var cancelled));
        Assert.Contains("已取消提醒 r1", cancelled);
        Assert.Equal("r2", Assert.Single(store.ListAll()).Id);

        Assert.True(store.TryHandleCommand("/cancel-reminder r1", now, out var missing));
        Assert.Contains("未找到提醒 r1", missing);
        Assert.True(store.TryHandleCommand("/cancel-reminder", now, out var cancelUsage));
        Assert.Contains("用法：/cancel-reminder", cancelUsage);
        Assert.True(store.TryHandleCommand("/cancel-reminder r2 extra", now, out var cancelUsage2));
        Assert.Contains("用法：/cancel-reminder", cancelUsage2);
        Assert.True(store.TryHandleCommand("/reminders extra", now, out var listUsage));
        Assert.Contains("用法：/reminders", listUsage);

        // 取消后序号不重用
        Assert.True(store.TryHandleCommand("/remind +1h 新提醒", now, out var created3));
        Assert.Contains("已创建提醒 r3", created3);
        Assert.Equal(2, store.ListAll().Count);
    }

    [Fact]
    public void Commands_RejectInvalidInput()
    {
        var store = new ReminderStore(new InMemoryKeyValueStore(), PlusEight);
        var now = Local(2026, 12, 20, 8, 0);

        Assert.True(store.TryHandleCommand("/remind 2026-12-20 07:59 过去", now, out var past));
        Assert.Contains("未来", past);
        Assert.True(store.TryHandleCommand("/remind 2026-12-20 08:00 此刻", now, out var equal));
        Assert.Contains("未来", equal);
        Assert.True(store.TryHandleCommand("/remind +15m", now, out var noText));
        Assert.Contains("缺少提醒内容", noText);
        Assert.True(store.TryHandleCommand("/remind", now, out var bare));
        Assert.Contains("用法：/remind", bare);
        Assert.True(store.TryHandleCommand("/remind +0m 零", now, out var zero));
        Assert.Contains("大于 0", zero);
        Assert.True(store.TryHandleCommand("/remind +15x 单位错", now, out var badUnit));
        Assert.Contains("无法识别", badUnit);
        Assert.True(store.TryHandleCommand("/remind -15m 负数", now, out var negative));
        Assert.Contains("无法识别", negative);
        Assert.True(store.TryHandleCommand("/remind 2026-12-25 25:00 坏时间", now, out var badTime));
        Assert.Contains("无法识别", badTime);
        Assert.True(store.TryHandleCommand("/remind 2026-02-30 09:00 坏日期", now, out var badDate));
        Assert.Contains("无法识别", badDate);
        Assert.True(store.TryHandleCommand("/remind 2026-12-25 至少缺时间", now, out var noTime));
        Assert.Contains("无法识别", noTime);
        Assert.True(store.TryHandleCommand("/remind 2026-12-25 09:30+25:00 坏偏移", now, out var badOffset));
        Assert.Contains("无法识别", badOffset);
        Assert.True(store.TryHandleCommand("/remind +15m 喝\n水", now, out var control));
        Assert.Contains("控制字符", control);
        Assert.True(store.TryHandleCommand("/remind +15m 坏\uD800", now, out var badUnicode));
        Assert.Contains("无效字符", badUnicode);

        // 全部拒绝，无条目落盘
        Assert.Empty(store.ListAll());
        Assert.True(store.TryHandleCommand("/reminders", now, out var emptyList));
        Assert.Equal("当前没有待发送的提醒。", emptyList);

        // 不设任意内容/时长上限
        Assert.True(store.TryHandleCommand("/remind +15m " + new string('长', 300), now, out var longText));
        Assert.Contains("已创建提醒 r1", longText);
        Assert.True(store.TryHandleCommand("/remind +400d 很久以后", now, out var farFuture));
        Assert.Contains("已创建提醒 r2", farFuture);
    }

    [Fact]
    public void Timezone_WallClockUsesInjectedZone_UtcWorks()
    {
        var utcNow = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

        // UTC 时区机主照常可用（不被拒绝）
        var utcStore = new ReminderStore(new InMemoryKeyValueStore(), TimeZoneInfo.Utc);
        Assert.True(utcStore.TryHandleCommand("/remind 2026-12-25 09:30 喝水", utcNow, out var utcCreated));
        Assert.Contains("2026-12-25 09:30+00:00", utcCreated);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 9, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), Assert.Single(utcStore.ListAll()).DueAtMs);

        // 显式偏移 / Z / 相对时长不依赖注入时区
        Assert.True(utcStore.TryHandleCommand("/remind 2026-12-25T09:30:00+08:00 显式偏移", utcNow, out var offsetCreated));
        Assert.Contains("已创建提醒 r2", offsetCreated);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 25, 1, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            utcStore.ListAll().Single(x => x.Id == "r2").DueAtMs);
        Assert.True(utcStore.TryHandleCommand("/remind 2026-12-25 09:30Z UTC时间", utcNow, out var zuluCreated));
        Assert.Contains("2026-12-25 09:30+00:00", zuluCreated);
        Assert.True(utcStore.TryHandleCommand("/remind +15m 相对", utcNow, out var relativeCreated));
        Assert.Contains("已创建提醒 r4", relativeCreated);
        Assert.Equal(utcNow.AddMinutes(15).ToUnixTimeMilliseconds(), utcStore.ListAll().Single(x => x.Id == "r4").DueAtMs);
    }

    [Fact]
    public void Timezone_DstGapAndOverlapRejected_AndOffsetsFollowTargetDate()
    {
        var store = new ReminderStore(new InMemoryKeyValueStore(), CreateDstZone());
        var now = new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.FromHours(1));

        // 冬季按标准时 +01:00
        Assert.True(store.TryHandleCommand("/remind 2026-03-29 01:30 冬令时", now, out var winter));
        Assert.Contains("2026-03-29 01:30+01:00", winter);

        // 春令时跳变（2026-03-29 02:00 → 03:00）：不存在的墙钟时间被拒绝
        Assert.True(store.TryHandleCommand("/remind 2026-03-29 02:30 跳变", now, out var gap));
        Assert.Contains("不存在", gap);

        // 夏季日期按该日期自身规则取 +02:00（不硬套 now 的 +01:00）
        Assert.True(store.TryHandleCommand("/remind 2026-07-15 09:30 夏令时", now, out var summer));
        Assert.Contains("2026-07-15 09:30+02:00", summer);

        // 秋令时回拨（2026-10-25 03:00 → 02:00）：歧义墙钟时间被拒绝
        Assert.True(store.TryHandleCommand("/remind 2026-10-25 02:30 回拨", now, out var overlap));
        Assert.Contains("歧义", overlap);

        // 回拨之后按标准时 +01:00
        Assert.True(store.TryHandleCommand("/remind 2026-10-25 03:30 回拨后", now, out var afterOverlap));
        Assert.Contains("2026-10-25 03:30+01:00", afterOverlap);

        // 显式偏移不受夏令时校验影响
        Assert.True(store.TryHandleCommand("/remind 2026-10-25T02:30:00+08:00 显式偏移", now, out var explicitOffset));
        Assert.Contains("已创建提醒 r4", explicitOffset);

        var items = store.ListAll();
        Assert.Equal(4, items.Count);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), items.Single(x => x.Text == "冬令时").DueAtMs);
        Assert.Equal(new DateTimeOffset(2026, 7, 15, 7, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), items.Single(x => x.Text == "夏令时").DueAtMs);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), items.Single(x => x.Text == "回拨后").DueAtMs);
        Assert.Equal(new DateTimeOffset(2026, 10, 24, 18, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), items.Single(x => x.Text == "显式偏移").DueAtMs);
    }

    [Fact]
    public void DeliverDue_RetriesWithoutDiskWrites_AndRemovesOnSuccess()
    {
        var kv = new CountingStore();
        var store = new ReminderStore(kv, PlusEight);
        var now = Local(2026, 12, 20, 8, 0);
        Assert.True(store.TryHandleCommand("/remind +15m 第一条", now, out _));
        Assert.True(store.TryHandleCommand("/remind +60m 第二条", now, out _));
        Assert.Equal(2, kv.Commits);

        var calls = new List<(string Id, int NotificationId)>();
        var failOnce = true;

        bool Deliver(ReminderItem item)
        {
            calls.Add((item.Id, item.NotificationId));
            if (item.Id == "r1" && failOnce)
            {
                failOnce = false;
                return false;
            }
            return true;
        }

        // 未到期：不派发、不落盘
        Assert.Equal(0, store.DeliverDue(now.AddMinutes(14), Deliver));
        Assert.Empty(calls);
        Assert.Equal(2, kv.Commits);

        // 派发失败：不落盘，条目原样保留
        var at15 = now.AddMinutes(15);
        Assert.Equal(0, store.DeliverDue(at15, Deliver));
        Assert.Single(calls);
        Assert.Equal(2, kv.Commits);
        Assert.Equal(2, store.ListAll().Count);

        // 连续失败也不反复写盘
        Assert.Equal(0, store.DeliverDue(at15.AddSeconds(5), _ => false));
        Assert.Equal(2, kv.Commits);

        // 重试成功：同一 NotificationId，发送成功即移除并落盘
        Assert.Equal(1, store.DeliverDue(at15.AddSeconds(10), Deliver));
        Assert.Equal(3, kv.Commits);
        Assert.Equal(2, calls.Count);
        Assert.Equal("r1", calls[0].Id);
        Assert.Equal("r1", calls[1].Id);
        Assert.Equal(calls[0].NotificationId, calls[1].NotificationId);
        Assert.Equal(1, calls[0].NotificationId);
        Assert.Equal("r2", Assert.Single(store.ListAll()).Id);

        // 已发送的不再派发
        Assert.Equal(0, store.DeliverDue(at15.AddMinutes(1), Deliver));
        Assert.Equal(3, kv.Commits);
        Assert.Equal(2, calls.Count);

        // deliver 抛异常同样视为失败：保留、不写盘
        var at60 = now.AddMinutes(60);
        Assert.Equal(0, store.DeliverDue(at60, _ => throw new InvalidOperationException("boom")));
        Assert.Equal(3, kv.Commits);
        Assert.Equal("r2", Assert.Single(store.ListAll()).Id);

        Assert.Equal(1, store.DeliverDue(at60, Deliver));
        Assert.Equal(4, kv.Commits);
        Assert.Empty(store.ListAll());
        Assert.Equal(0, store.DeliverDue(at60.AddHours(1), Deliver));
        Assert.Equal(4, kv.Commits);
    }

    [Fact]
    public void DeliverDue_CatchesUpOverdueAfterRestart()
    {
        var kv = new InMemoryKeyValueStore();
        var now = Local(2026, 12, 20, 8, 0);
        Assert.True(new ReminderStore(kv, PlusEight).TryHandleCommand("/remind +10m 重启补发", now, out _));

        var restarted = new ReminderStore(kv, PlusEight);
        Assert.Equal("r1", Assert.Single(restarted.ListAll()).Id);

        var delivered = new List<ReminderItem>();
        Assert.Equal(1, restarted.DeliverDue(now.AddHours(5), item =>
        {
            delivered.Add(item);
            return true;
        }));
        Assert.Equal("r1", Assert.Single(delivered).Id);
        Assert.Equal(now.AddMinutes(10).ToUnixTimeMilliseconds(), delivered[0].DueAtMs);
        Assert.Empty(new ReminderStore(kv, PlusEight).ListAll());
        Assert.Equal(0, restarted.DeliverDue(now.AddHours(5), _ => true));
    }

    [Fact]
    public async Task DeliverDue_DoesNotDuplicate_UnderConcurrentCalls()
    {
        var store = new ReminderStore(new InMemoryKeyValueStore(), PlusEight);
        var now = Local(2026, 12, 20, 8, 0);
        Assert.True(store.TryHandleCommand("/remind +1m 并发", now, out _));
        var at = now.AddMinutes(1);
        var delivered = 0;
        using var gate = new ManualResetEventSlim(false);

        int Worker()
        {
            gate.Wait(TimeSpan.FromSeconds(5));
            return store.DeliverDue(at, _ =>
            {
                Interlocked.Increment(ref delivered);
                Thread.Sleep(50);
                return true;
            });
        }

        var t1 = Task.Run(Worker);
        var t2 = Task.Run(Worker);
        gate.Set();
        var counts = await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, delivered);
        Assert.Equal(1, counts.Sum());
        Assert.Empty(store.ListAll());
    }

    [Fact]
    public void CorruptStorage_IsReported_AndNeverOverwritten()
    {
        var kv = new InMemoryKeyValueStore();
        var now = Local(2026, 12, 20, 8, 0);
        const string broken = "{\"schemaVersion\":1,\"nextSequence\":2,\"items\":[{\"id\":\"r1\"";
        Assert.True(kv.Commit(new Dictionary<string, object?> { [ReminderStore.StateKey] = broken }));

        var store = new ReminderStore(kv, PlusEight);

        Assert.True(store.TryHandleCommand("/reminders", now, out var listResponse));
        Assert.Contains("损坏", listResponse);
        Assert.True(store.TryHandleCommand("/remind +15m 不应写入", now, out var createResponse));
        Assert.Contains("损坏", createResponse);
        Assert.True(store.TryHandleCommand("/cancel-reminder r1", now, out var cancelResponse));
        Assert.Contains("损坏", cancelResponse);

        var ex = Assert.Throws<ReminderException>(() => store.ListAll());
        Assert.Equal("store_corrupt", ex.Code);

        var delivered = 0;
        var deliverEx = Assert.Throws<ReminderException>(() => store.DeliverDue(now.AddDays(1), _ =>
        {
            delivered++;
            return true;
        }));
        Assert.Equal("store_corrupt", deliverEx.Code);
        Assert.Equal(0, delivered);

        Assert.Equal(broken, kv.GetString(ReminderStore.StateKey));
    }

    [Fact]
    public void CorruptDocuments_AreRejected_AndNeverOverwritten()
    {
        var raws = new[]
        {
            "{\"schemaVersion\":1,\"nextSequence\":1,\"items\":null}",
            DocJson(new ReminderDocument(2, 1, new List<ReminderItem>())),
            DocJson(new ReminderDocument(1, 0, new List<ReminderItem>())),
            DocJson(new ReminderDocument(1, 1, new List<ReminderItem> { new("r1", "x", 2000, 1) })),
            DocJson(new ReminderDocument(1, 2, new List<ReminderItem> { new("r1", "x", 2000, 99) })),
            DocJson(new ReminderDocument(1, 2, new List<ReminderItem> { new("r1", "", 2000, 1) })),
            DocJson(new ReminderDocument(1, 2, new List<ReminderItem> { new("r1", "x", 2000, 1), new("r1", "y", 3000, 1) })),
        };

        foreach (var raw in raws)
        {
            var kv = new InMemoryKeyValueStore();
            Assert.True(kv.Commit(new Dictionary<string, object?> { [ReminderStore.StateKey] = raw }));
            var store = new ReminderStore(kv, PlusEight);

            var ex = Assert.Throws<ReminderException>(() => store.ListAll());
            Assert.Equal("store_corrupt", ex.Code);
            Assert.True(store.TryHandleCommand("/reminders", Local(2026, 12, 20, 8, 0), out var response));
            Assert.Contains("损坏", response);
            Assert.Equal(raw, kv.GetString(ReminderStore.StateKey));
        }
    }

    [Fact]
    public void StorageFailure_IsReported_AndRetryReusesNotificationId()
    {
        var kv = new InMemoryKeyValueStore();
        var now = Local(2026, 12, 20, 8, 0);
        var store = new ReminderStore(kv, PlusEight);

        kv.FailNextCommit = true;
        Assert.True(store.TryHandleCommand("/remind +15m 失败重试", now, out var failedCreate));
        Assert.Contains("保存失败", failedCreate);
        Assert.Empty(store.ListAll());

        Assert.True(store.TryHandleCommand("/remind +15m 失败重试", now, out var created));
        Assert.Contains("已创建提醒 r1", created);

        // 派发成功但移除提交失败：抛 storage_error，条目仍在，下次同 NotificationId 重派
        var at = now.AddMinutes(15);
        var seen = new List<int>();
        kv.FailNextCommit = true;
        var ex = Assert.Throws<ReminderException>(() => store.DeliverDue(at, item =>
        {
            seen.Add(item.NotificationId);
            return true;
        }));
        Assert.Equal("storage_error", ex.Code);
        Assert.Single(seen);
        Assert.Single(store.ListAll());

        Assert.Equal(1, store.DeliverDue(at, item =>
        {
            seen.Add(item.NotificationId);
            return true;
        }));
        Assert.Equal(2, seen.Count);
        Assert.Equal(seen[0], seen[1]);
        Assert.Empty(store.ListAll());
    }
}
