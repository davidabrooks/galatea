// CapsLanes.cs (2026-11-30, David: "are you going to fix the issue around your client's request queue?").
// Evidence (textclient.log 15:30-16:03 PT, roaming Ahern / Dore / Bonifacio / Morris): 26 "Caps rate limiter queue full" warnings, 16 in the
// same second as a region crossing and the rest ~30-31 s apart (15:47:15 / 15:47:46; 15:51:17 / 15:51:47 / 15:52:18) = the event queue long-poll
// timeout of every connected region at once. The library's EventQueue lane was a token bucket of 3 with a queue of 3, so 6+ regions
// re-polling together overflowed it. The warning named only the host. Fix (libremetaverse-caps-lanes.patch): the event queue is a 32-poll
// concurrency lane (Firestorm AP_LONG_POLL), login / logout / outfit / COF / attach work runs in a separate priority lane
// (CapsRateLimiter.PriorityScope, used by the inventory and outfit helpers here), cap URIs with a path or query (AIS, ViewerAsset) now
// classify by prefix instead of falling into Default, and the warning names the lane and its numbers. This file logs a [caps] summary
// once a minute when a lane overflowed, and keeps region experiences per region so crossing back and forth does not re-ask.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LibreMetaverse;
namespace GalatayText;

internal static class CapsLaneLog
{
    /// <summary>Pure (tested): the [caps] line for one interval: every lane with traffic (requests, over-the-queue) since the last totals;
    /// null when no lane overflowed (nothing worth a line).</summary>
    internal static string Summary(IReadOnlyDictionary<CapsCategory, (long req, long full)> before, IEnumerable<CapsLaneStats> now, double seconds)
    {
        var rows = new List<string>(); bool over = false;
        foreach (var s in now ?? Enumerable.Empty<CapsLaneStats>())
        {
            var (r0, f0) = before != null && before.TryGetValue(s.Lane, out var b) ? b : (0L, 0L);
            long req = Math.Max(0, s.TotalRequests - r0), full = Math.Max(0, s.TotalQueueFull - f0);
            if (req == 0 && s.Queued == 0) continue;
            if (full > 0) over = true;
            rows.Add($"{s.Lane} {req} req{(full > 0 ? $", {full} OVER the queue" : "")}{(s.Queued > 0 ? $", {s.Queued} queued now" : "")}");
        }
        return over ? $"last {seconds:F0} s: {string.Join("; ", rows)}" : null;
    }

    internal static readonly TimeSpan ExpRegionTtl = TimeSpan.FromMinutes(10);
    /// <summary>Pure (tested): reuse this region's experience lists from an earlier visit (crossing back and forth while roaming)?</summary>
    internal static bool ExpRegionCacheFresh(DateTime? fetchedAt, DateTime now) => fetchedAt is DateTime t && now - t < ExpRegionTtl && now >= t;
}

public static partial class Program
{
    static int capsLaneLogStarted;
    static void StartCapsLaneLog()
    {
        if (System.Threading.Interlocked.Exchange(ref capsLaneLogStarted, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            CapsRateLimiter seen = null; var before = new Dictionary<CapsCategory, (long, long)>(); var at = DateTime.Now;
            while (true)
            {
                await Task.Delay(Jitter.Of(60000));
                try
                {
                    var lim = client?.CapsRateLimiter; if (lim == null || !LoggedIn) continue;
                    if (!ReferenceEquals(lim, seen)) { seen = lim; before.Clear(); }   // a new login: a new limiter, totals from 0
                    var stats = lim.AllStats();
                    var line = CapsLaneLog.Summary(before, stats, (DateTime.Now - at).TotalSeconds);
                    if (line != null) Log("caps", line);
                    before = stats.ToDictionary(s => s.Lane, s => (s.TotalRequests, s.TotalQueueFull)); at = DateTime.Now;
                }
                catch (Exception ex) { Log("caps", "lane summary failed: " + ex.GetBaseException().Message); }
            }
        });
    }

    // region handle -> (experience ids allowed / trusted / default, fetched at)
    static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, (UUID[] ok, DateTime at)> expRegionCache = new();
    /// <summary>On a region change: the region's experience lists from the cache when fresh, else one fetch (RefreshRegionExperiences).</summary>
    static async Task RegionExperiencesOnSimChange()
    {
        var sim = client?.Network?.CurrentSim; if (sim == null) return;
        if (expRegionCache.TryGetValue(sim.Handle, out var c) && CapsLaneLog.ExpRegionCacheFresh(c.at, DateTime.Now))
        {
            expRegionOk.Clear(); foreach (var id in c.ok) expRegionOk[id] = 1; expRegionFetched = c.at;
            return;
        }
        await RefreshRegionExperiences();
        if (client?.Network?.CurrentSim == sim && expRegionFetched > DateTime.MinValue) expRegionCache[sim.Handle] = (expRegionOk.Keys.ToArray(), expRegionFetched);
    }
}
