// SimPace.cs (2026-11-30, David: "you shouldn't use fixed timers anywhere if possible"; after the 17:31 slow login, PR 509 LoginPace.cs).
// Two tools replace the client's fixed waits (inventory: /workspace/secondlife/fixed-timers-audit.md; guard: textclient/fixed-timers-allowlist.tsv):
//  - Until(cond, nominalMs): wait for the state itself (worn, detached, seated, standing, in the new region, ...). It wakes on the sim's own
//    packets (object updates, kills, sit responses, animations, region changes, teleport progress) and re-checks the condition at once, so it
//    returns as soon as the thing happened; the nominal deadline is only a safety net and stretches with the measured server speed.
//  - Settle(nominalMs): for a sim/script reaction we cannot observe (a HUD script reacting to a touch, a sit offset settling): the wait
//    stretches with the measured server speed instead of being the same on a quick sim and a lagging one.
// Server speed (Scale, pure, tested): the worst of time dilation, sim fps, the link's round trip and the attach pace measured on our own
// attaches (LoginPace.AttachSec over the last few minutes), between 1 (a healthy sim: exactly the old waits) and MaxScale.
using System.Collections.Concurrent;
using LibreMetaverse;
using LibreMetaverse.Packets;

namespace GalatayText;

internal static class SimPace
{
    internal const double MaxScale = 4;
    internal const float HealthyDilation = 0.95f;   // the sim's own "lagging" line in the viewer statistics bar is under 1.0; small dips are normal
    internal const int HealthyFps = 40, HealthyPingMs = 400;
    internal const int RecentAttachSec = 300;        // attach answers older than this no longer say anything about the sim now

    /// <summary>Pure (tested): how much slower than healthy the server is now, 1 .. MaxScale. Unknown inputs (0 / NaN) count as healthy.</summary>
    internal static double Scale(float dilation, int simFps, int pingMs, double attachScale = 1)
    {
        double s = 1;
        if (dilation > 0.05f && dilation < HealthyDilation) s = Math.Max(s, HealthyDilation / dilation);
        if (simFps > 0 && simFps < HealthyFps) s = Math.Max(s, (double)HealthyFps / simFps);
        if (pingMs > HealthyPingMs) s = Math.Max(s, (double)pingMs / HealthyPingMs);
        if (!double.IsNaN(attachScale)) s = Math.Max(s, attachScale);
        return Math.Clamp(s, 1, MaxScale);
    }

    /// <summary>Pure (tested): a nominal wait stretched by the scale (never shorter than nominal).</summary>
    internal static int Scaled(int nominalMs, double scale) => (int)Math.Round(nominalMs * (double.IsNaN(scale) ? 1 : Math.Clamp(scale, 1, MaxScale)));

    static readonly ConcurrentQueue<(DateTime sent, DateTime seen)> attaches = new();
    /// <summary>Record one of our attaches answering (send -> seen in world); feeds the attach pace.</summary>
    internal static void NoteAttach(DateTime sent, DateTime seen)
    {
        attaches.Enqueue((sent, seen));
        while (attaches.Count > 20 && attaches.TryDequeue(out _)) { }
    }
    /// <summary>Pure (tested): the attach part of the scale from recent answers only (LoginPace's median, nominal 6 s).</summary>
    internal static double AttachScale(IEnumerable<(DateTime sent, DateTime seen)> answers, DateTime now)
    {
        var recent = answers.Where(a => (now - a.seen).TotalSeconds <= RecentAttachSec).ToList();
        return recent.Count == 0 ? 1 : LoginPace.Scale(LoginPace.AttachSec(recent));
    }

    /// <summary>Live readings (set by Program at login): current region's time dilation, sim fps, our round trip (ms) and an extra scale
    /// (the login's own attach pace while the login cover runs). Null: nothing known, healthy.</summary>
    internal static Func<(float dilation, int fps, int pingMs, double extra)?> Live;

    /// <summary>The scale now, from the current region's stats, our round trip and recent attaches (and the login's pace while it runs).</summary>
    internal static double Now()
    {
        try
        {
            double att = AttachScale(attaches.ToArray(), DateTime.Now);
            if (Live?.Invoke() is not { } l) return Math.Clamp(att, 1, MaxScale);
            return Scale(l.dilation, l.fps, l.pingMs, Math.Max(att, l.extra));
        }
        catch { return 1; }
    }

    /// <summary>A nominal wait stretched by the server speed now.</summary>
    internal static int Ms(int nominalMs) => Scaled(nominalMs, Now());

    /// <summary>(b) Wait for a reaction we cannot observe, stretched by the server speed.</summary>
    internal static Task Settle(int nominalMs, CancellationToken ct = default) => Task.Delay(Jitter.Of(Ms(nominalMs)), ct);   // + jitter (Jitter.cs)

    // ---- state-change wake-ups (a) ----
    static TaskCompletionSource pulse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal const int FallbackTickMs = 250;   // re-check even without a packet (a condition on our own state, a clock, a dropped update)

    /// <summary>Something about her or her region changed: wake every Until.</summary>
    internal static void Pulse() => Interlocked.Exchange(ref pulse, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>Wait for the next state change (or the fallback tick).</summary>
    internal static async Task NextChange(CancellationToken ct = default)
    {
        var p = Volatile.Read(ref pulse).Task;
        await Task.WhenAny(p, Task.Delay(Jitter.Of(FallbackTickMs), ct));
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>(a) Wait until <paramref name="cond"/> holds: returns true the moment it does (checked on every state change), false after the
    /// nominal deadline stretched by the server speed. A cancelled token throws as Task.Delay would.</summary>
    internal static async Task<bool> Until(Func<bool> cond, int nominalDeadlineMs, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow.AddMilliseconds(Jitter.Of(Ms(nominalDeadlineMs)));
        while (true)
        {
            bool ok; try { ok = cond(); } catch { ok = false; }
            if (ok) return true;
            if (DateTime.UtcNow >= until) return false;
            await NextChange(ct);
        }
    }

    /// <summary>Read-back gap bounds for <see cref="ReadUntil"/>: first re-read after 250 ms, doubling to 2 s (each jittered).</summary>
    internal const int ReadGapMinMs = 250, ReadGapMaxMs = 2000;

    /// <summary>(a) Read-back after a write: read at once and again (250 ms doubling to 2 s gaps, jittered) until <paramref name="done"/> says
    /// the change shows, or the nominal deadline (stretched by server speed, jittered) passes. Returns the last read either way.
    /// Replaces "write, sleep a fixed 1.5-2 s, read once".</summary>
    internal static async Task<T> ReadUntil<T>(Func<Task<T>> read, Func<T, bool> done, int nominalDeadlineMs, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow.AddMilliseconds(Jitter.Of(Ms(nominalDeadlineMs)));
        int gap = ReadGapMinMs;
        while (true)
        {
            var v = await read();
            bool ok; try { ok = done(v); } catch { ok = false; }
            var left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
            if (ok || left <= 0) return v;
            int wait = Jitter.Of(Math.Min(gap, left));
            await Task.Delay(wait, ct);
            gap = Math.Min(gap * 2, ReadGapMaxMs);
        }
    }

    /// <summary>When the sim last answered a sit request (AvatarSitResponse), UTC.</summary>
    internal static DateTime LastSitResponseAt = DateTime.MinValue;

    /// <summary>Wire the wake-ups to the sim's packets (called once per GridClient).</summary>
    internal static void Hook(GridClient c, Func<bool> loginBusy, Func<double> loginScale)
    {
        Live = () => c.Network?.CurrentSim?.Stats is { } st ? (st.Dilation, st.FPS, st.LastLag, loginBusy() ? loginScale() : 1) : null;
        c.Objects.ObjectUpdate += (s, e) => { if (e.Prim?.ParentID == c.Self.LocalID || e.Prim?.LocalID == c.Self.LocalID) Pulse(); };
        c.Objects.KillObject += (s, e) => Pulse();
        c.Objects.AvatarSitChanged += (s, e) => { if (e.Avatar?.ID == c.Self.AgentID) Pulse(); };
        c.Self.AvatarSitResponse += (s, e) => { LastSitResponseAt = DateTime.UtcNow; Pulse(); };
        c.Objects.TerseObjectUpdate += (s, e) => { if (e.Update.LocalID == c.Self.LocalID) Pulse(); };   // her own position / standing
        c.Self.TeleportProgress += (s, e) => Pulse();
        c.Self.ScriptDialog += (s, e) => Pulse();
        c.Network.SimChanged += (s, e) => Pulse();
        c.Network.RegisterCallback(PacketType.AvatarAnimation, (s, e) => Pulse());
    }
}

public static partial class Program
{
    /// <summary>(a) wait until she is standing (not seated), deadline stretched by the server speed.</summary>
    static Task<bool> UntilStood(int nominalMs, CancellationToken ct = default) => SimPace.Until(() => client.Self.SittingOn == 0, nominalMs, ct);
    /// <summary>(a) wait until she sits on something.</summary>
    static Task<bool> UntilSeated(int nominalMs, CancellationToken ct = default) => SimPace.Until(() => client.Self.SittingOn != 0, nominalMs, ct);
    /// <summary>(a) ask to sit and send AgentSit as soon as the sim answers the request (AvatarSitResponse), not after a fixed wait.
    /// Returns whether the answer came before the (stretched) deadline; AgentSit is sent either way, as before.</summary>
    static async Task<bool> RequestSitThenSit(UUID seat, int nominalMs = 1200)
    {
        var t = DateTime.UtcNow; client.Self.RequestSit(seat, Vector3.Zero);
        bool ok = await SimPace.Until(() => SimPace.LastSitResponseAt >= t, nominalMs);
        client.Self.Sit(); return ok;
    }
    /// <summary>(a) wait until every item is worn (in world).</summary>
    static Task<bool> UntilWorn(ICollection<UUID> items, int nominalMs, CancellationToken ct = default)
        => SimPace.Until(() => { var w = WornPrims().Select(AttachItemId).ToHashSet(); return items.All(w.Contains); }, nominalMs, ct);
    /// <summary>(a) wait until none of the items is worn.</summary>
    static Task<bool> UntilNotWorn(ICollection<UUID> items, int nominalMs, CancellationToken ct = default)
        => SimPace.Until(() => { var w = WornPrims().Select(AttachItemId).ToHashSet(); return !items.Any(w.Contains); }, nominalMs, ct);
}
