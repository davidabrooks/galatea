using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GalatayText;
using LibreMetaverse;
using Xunit;
// 2026-11-30 15:30-16:03 PT roaming: 26 "Caps rate limiter queue full" warnings; the event queue lane (3 tokens, queue 3) overflowed when every
// connected region re-polled at the same ~30 s timeout, AIS / ViewerAsset URIs fell into the Default lane, and outfit / COF work shared lanes with bulk traffic.
public class CapsLanesTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Read(string rel) => File.ReadAllText(Path.Combine(Root(), rel));
    const string Sim = "https://simhost-0a1b2c.agni.secondlife.io:12043/cap/";

    static CapsRateLimiter Registered(IReadOnlyDictionary<CapsCategory, CapsRateLimiterOptions> o = null, Func<DateTime> now = null)
    {
        var l = new CapsRateLimiter(o, now);
        l.RegisterCapUri("InventoryAPIv3", new Uri(Sim + "1111"));
        l.RegisterCapUri("ViewerAsset", new Uri("https://asset-cdn.glb.agni.lindenlab.com"));
        l.RegisterCapUri("EventQueueGet", new Uri(Sim + "2222"));
        l.RegisterCapUri("UpdateAvatarAppearance", new Uri(Sim + "3333"));
        l.RegisterCapUri("InterestList", new Uri(Sim + "4444"));
        return l;
    }

    [Fact] public void AisAndViewerAssetRequests_TakeTheirOwnLanes_NotDefault()
    {
        var l = Registered();
        Assert.Equal((CapsCategory.Inventory, "InventoryAPIv3"), l.Classify(new Uri(Sim + "1111/category/5b1e0c1a-0000-0000-0000-000000000001/links?depth=0")));
        Assert.Equal((CapsCategory.Inventory, "InventoryAPIv3"), l.Classify(new Uri(Sim + "1111/item/5b1e0c1a-0000-0000-0000-000000000002")));
        Assert.Equal(CapsCategory.AssetFetch, l.Classify(new Uri("https://asset-cdn.glb.agni.lindenlab.com/?texture_id=5b1e0c1a-0000-0000-0000-000000000003")).category);
        Assert.Equal(CapsCategory.EventQueue, l.Classify(new Uri(Sim + "2222")).category);
        // a different cap id on the same host is not mistaken for a registered one
        Assert.Equal(CapsCategory.Default, l.Classify(new Uri(Sim + "11112")).category);
        Assert.Equal(CapsCategory.Priority, l.Classify(new Uri(Sim + "3333")).category);   // appearance never waits behind uploads
    }

    [Fact] public void PriorityWork_UsesThePriorityLane_ForDefaultInventoryAndUploads_Only()
    {
        Assert.Equal(CapsCategory.Priority, CapsRateLimiter.LaneFor(CapsCategory.Inventory, true));
        Assert.Equal(CapsCategory.Priority, CapsRateLimiter.LaneFor(CapsCategory.Default, true));
        Assert.Equal(CapsCategory.Priority, CapsRateLimiter.LaneFor(CapsCategory.AssetUpload, true));
        Assert.Equal(CapsCategory.EventQueue, CapsRateLimiter.LaneFor(CapsCategory.EventQueue, true));
        Assert.Equal(CapsCategory.AssetFetch, CapsRateLimiter.LaneFor(CapsCategory.AssetFetch, true));
        Assert.Equal(CapsCategory.Inventory, CapsRateLimiter.LaneFor(CapsCategory.Inventory, false));
    }

    [Fact] public async Task TheEventQueueLane_HoldsEveryConnectedRegionsLongPoll_AtOnce()
    {
        using var l = Registered();
        var leases = new List<System.Threading.RateLimiting.RateLimitLease>();
        for (int i = 0; i < 12; i++) leases.Add(await l.AcquireAsync(new Uri(Sim + "2222"), false));
        Assert.All(leases, x => Assert.True(x.IsAcquired));   // the old lane (3 tokens, queue 3) failed the 7th
        foreach (var x in leases) x.Dispose();
    }

    [Fact] public async Task APriorityRequest_IsNotHeldBehindAFloodedInventoryLane()
    {
        var tight = new Dictionary<CapsCategory, CapsRateLimiterOptions>
        {
            [CapsCategory.Inventory] = new CapsRateLimiterOptions { TokenLimit = 1, TokensPerPeriod = 1, ReplenishmentPeriod = TimeSpan.FromMinutes(5), QueueLimit = 5 },
        };
        using var l = Registered(tight);
        var ais = new Uri(Sim + "1111/category/5b1e0c1a-0000-0000-0000-000000000009/children");
        using var first = await l.AcquireAsync(ais, false); Assert.True(first.IsAcquired);
        var queued = Enumerable.Range(0, 5).Select(_ => l.AcquireAsync(ais, false).AsTask()).ToList();   // bulk fetch now waits minutes
        await Task.Delay(50);
        Assert.All(queued, t => Assert.False(t.IsCompleted));
        Assert.Equal(5, l.Stats(CapsCategory.Inventory).Queued);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cof = await l.AcquireAsync(ais, true);   // outfit / COF work in a priority scope
        Assert.True(cof.IsAcquired); Assert.InRange(sw.ElapsedMilliseconds, 0, 1000);
        using (CapsRateLimiter.PriorityScope()) Assert.Equal(CapsCategory.Priority, l.Describe(ais).lane);
    }

    [Fact] public async Task ThePriorityScope_FlowsIntoAwaitsAndTasks_AndIsRestoredAfter()
    {
        Assert.False(CapsRateLimiter.InPriorityScope);
        bool inTask, afterAwait;
        using (CapsRateLimiter.PriorityScope())
        {
            await Task.Yield(); afterAwait = CapsRateLimiter.InPriorityScope;
            inTask = await Task.Run(async () => { await Task.Delay(1); return CapsRateLimiter.InPriorityScope; });
            using (CapsRateLimiter.PriorityScope()) { }   // nested scope restores to "still priority"
            Assert.True(CapsRateLimiter.InPriorityScope);
        }
        Assert.True(afterAwait); Assert.True(inTask); Assert.False(CapsRateLimiter.InPriorityScope);
        Assert.False(await Task.Run(() => CapsRateLimiter.InPriorityScope));
    }

    [Fact] public void LaneStats_NameTheLane_ItsTopCaps_AndOverflow_InTheLast10Seconds()
    {
        var t = new DateTime(2026, 11, 30, 23, 51, 17, DateTimeKind.Utc);
        using var l = Registered(null, () => t);
        for (int i = 0; i < 7; i++) l.Record(CapsCategory.EventQueue, "EventQueueGet", i >= 4);
        l.Record(CapsCategory.Default, "InterestList", false);
        var s = l.Stats(CapsCategory.EventQueue);
        Assert.Equal(7, s.WindowRequests); Assert.Equal(3, s.WindowQueueFull); Assert.Equal(7, s.TotalRequests);
        Assert.Contains("EventQueue:", s.ToString()); Assert.Contains("EventQueueGet 7", s.ToString()); Assert.Contains("3 over the queue", s.ToString());
        t = t.AddSeconds(11);
        s = l.Stats(CapsCategory.EventQueue);
        Assert.Equal(0, s.WindowRequests); Assert.Equal(7, s.TotalRequests); Assert.Equal(3, s.TotalQueueFull);   // the window moves, totals stay
    }

    [Fact] public void TheMinuteSummary_OnlyWhenALaneOverflowed_WithEachBusyLanesNumbers()
    {
        var t = DateTime.UtcNow; using var l = Registered(null, () => t);
        for (int i = 0; i < 5; i++) l.Record(CapsCategory.Inventory, "InventoryAPIv3", false);
        Assert.Null(CapsLaneLog.Summary(new Dictionary<CapsCategory, (long, long)>(), l.AllStats(), 60));
        l.Record(CapsCategory.EventQueue, "EventQueueGet", true);
        var line = CapsLaneLog.Summary(new Dictionary<CapsCategory, (long, long)> { [CapsCategory.Inventory] = (2, 0) }, l.AllStats(), 60);
        Assert.Equal("last 60 s: Inventory 3 req; EventQueue 1 req, 1 OVER the queue", line);
    }

    [Fact] public void RegionExperiences_AreReusedOnARecentReturn_AndRefetchedWhenOld()
    {
        var now = new DateTime(2026, 11, 30, 15, 50, 0);
        Assert.True(CapsLaneLog.ExpRegionCacheFresh(now.AddMinutes(-3), now));
        Assert.False(CapsLaneLog.ExpRegionCacheFresh(now.AddMinutes(-11), now));
        Assert.False(CapsLaneLog.ExpRegionCacheFresh(null, now));
        var src = Read("textclient/galatay-text/Experiences.cs");
        Assert.Contains("Task.Run(RegionExperiencesOnSimChange)", src);
        Assert.DoesNotContain("Task.Run(RefreshRegionExperiences); };", src);
    }

    [Fact] public void TheQueueFullWarning_NamesTheLaneTheCapAndTheLanesNumbers()
    {
        var h = Read("textclient/libremetaverse-caps-lanes.patch");   // the library source is generated (gitignored); the patch is the record
        Assert.Contains("+                    Logger.Warn($\"Caps rate limiter queue full for {host}: lane {lane}, this request {capName}; {_rateLimiter.Stats(lane)}", h);
        Assert.Contains("+            _rateLimiter.Record(lane, capName, !lease.IsAcquired);", h);
        // the library patch that carries this is applied by CI and by the worktree helper
        Assert.Contains("libremetaverse-caps-lanes.patch", Read("scripts/ci-setup-libremetaverse.sh"));
    }

    [Fact] public void OutfitCofLoginAndLogoutWork_RunsInThePriorityLane()
    {
        foreach (var (file, method) in new[] {
            ("WearOps.cs", "CofFolder(CancellationToken ct)"), ("Outfit.cs", "FetchItemRO(UUID id, CancellationToken ct)"),
            ("FastLayers.cs", "CofLinksOffBatch("), ("FastLayers.cs", "CofLinksOnBatch("), ("FastLayers.cs", "RebakeNow(string why)"),
            ("OutfitSafe.cs", "OutfitWearSafe(InventoryFolder folder"), ("OutfitSafe.cs", "WearOutfitWithHuds(string name"),
            ("LoginVeil.cs", "LoginVeilOnForLogout()"), ("LoginCover.cs", "LoginCoverRun(int gen)"),
            ("LoginVeilRecover.cs", "LoginVeilStashRestore("), ("LoginVeilRecover.cs", "LoginVeilOnAtLogin(") })
        {
            var s = Read("textclient/galatay-text/" + file);
            var head = s.Substring(s.IndexOf(method, StringComparison.Ordinal), 400);
            Assert.True(head.Contains("CapsRateLimiter.PriorityScope()"), $"{file} {method} has no priority scope");
        }
        // roaming code is not touched by this change (being rewritten in its own PR)
        Assert.DoesNotContain("PriorityScope", Read("textclient/galatay-text/NavWalk.cs"));
    }
}
