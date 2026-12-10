// Neighbors.cs (2026-10-06, David: sim border / neighbor-region support)
// LibreMetaverse already speaks the multi-region protocol behind Settings.Agent.MultipleSims: EnableSimulator (event
// queue) opens a child-agent UDP circuit to each neighbor, EstablishAgentCommunication gives it a seed cap / event queue,
// and CrossedRegion moves the root agent into an already-connected neighbor (CompleteAgentMovement there). This file:
//   - turns that on (GT_MULTI_SIMS, default on) and tracks the neighbors (`regions`)
//   - SimGeo: pure region-grid math (handles, offsets into the current region's frame, which region a point is in)
//   - neighbor avatars/objects/coarse map for `nearby`, `avatars`, `crowd`, the MCP nearby tool and look exports, in the
//     current region's local frame (a neighbor 256 m east adds <256,0,0>; positions may read < 0 or > 256)
//   - CrossingWatch: a small state machine over one border crossing (CrossedRegion -> region change -> settled), so the AO
//     guard / walks / follow don't misread the few seconds after a crossing (attachments and her own avatar object are
//     re-sent by the new region) and a crossing that never completes is logged and recovered.
// Memory: neighbors stream what is inside her draw distance (Far, sent to the root region and passed on to the child
// agents); `regions` shows objects per region and the process heap. GT_NEIGHBOR_MAX_ROOTS caps the linksets kept per
// neighbor (farthest from her dropped first, never an avatar's attachments or a seat in use; halved while the managed
// heap is over 448 MB of the 768 MB cap). Dropped objects are re-requested when she enters that region.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using LibreMetaverse;
using LibreMetaverse.Packets;
using LibreMetaverse.StructuredData;

namespace GalatayText;

// ---- pure region-grid math (selftested) --------------------------------------------------------------------------
internal static class SimGeo
{
    public const uint Grid = 256;
    public static (uint x, uint y) Origin(ulong handle) { Utils.LongToUInts(handle, out var x, out var y); return (x, y); }
    public static ulong Handle(uint gx, uint gy) => Utils.UIntsToLong(gx, gy);
    // add to a position in region `other` to express it in region `cur`'s local frame
    public static Vector3 Offset(ulong cur, ulong other)
    {
        var (cx, cy) = Origin(cur); var (ox, oy) = Origin(other);
        return new Vector3((float)((double)ox - cx), (float)((double)oy - cy), 0f);
    }
    public static Vector3 ToCur(ulong cur, ulong other, Vector3 p) => p + Offset(cur, other);
    // region on the 256 m grid that contains a point given in cur's local frame (0 = off the grid)
    public static ulong HandleAt(ulong cur, Vector3 local)
    {
        var (cx, cy) = Origin(cur);
        double gx = cx + (double)local.X, gy = cy + (double)local.Y;
        if (gx < 0 || gy < 0 || gx >= uint.MaxValue || gy >= uint.MaxValue) return 0;
        return Handle((uint)(Math.Floor(gx / Grid) * Grid), (uint)(Math.Floor(gy / Grid) * Grid));
    }
    // compass direction of region `other` seen from `cur` ("" = same region)
    public static string Dir(ulong cur, ulong other)
    {
        var o = Offset(cur, other);
        return (o.Y > 0 ? "N" : o.Y < 0 ? "S" : "") + (o.X > 0 ? "E" : o.X < 0 ? "W" : "");
    }
    // the two region squares touch (edge or corner) and are not the same region
    public static bool Adjacent(ulong a, ulong b, uint sa = Grid, uint sb = Grid)
    {
        if (a == b) return false;
        var (ax, ay) = Origin(a); var (bx, by) = Origin(b);
        bool ox = (long)bx <= (long)ax + sa && (long)ax <= (long)bx + sb;
        bool oy = (long)by <= (long)ay + sa && (long)ay <= (long)by + sb;
        return ox && oy;
    }
    public static bool InRegion(Vector3 p, uint sx = Grid, uint sy = Grid) => p.X >= 0 && p.X < sx && p.Y >= 0 && p.Y < sy;
    // distance to the nearest edge of her own region (horizontal)
    public static float EdgeDist(Vector3 p, uint sx = Grid, uint sy = Grid) => MathF.Min(MathF.Min(p.X, sx - p.X), MathF.Min(p.Y, sy - p.Y));
    // horizontal distance from a cur-frame point to region `other`'s square (0 = inside it)
    public static float DistToRegion(ulong cur, ulong other, Vector3 p, uint sx = Grid, uint sy = Grid)
    {
        var o = Offset(cur, other);
        float dx = MathF.Max(0, MathF.Max(o.X - p.X, p.X - (o.X + sx)));
        float dy = MathF.Max(0, MathF.Max(o.Y - p.Y, p.Y - (o.Y + sy)));
        return MathF.Sqrt(dx * dx + dy * dy);
    }
    // distance from a to the border a straight walk to b leaves her region through (+inf = b is inside the region)
    public static float ExitDist(Vector3 a, Vector3 b, uint sx = Grid, uint sy = Grid) => ExitBorder(a, b, sx, sy) switch
    {
        "W" => a.X, "E" => sx - a.X, "S" => a.Y, "N" => sy - a.Y, _ => float.PositiveInfinity
    };
    // the sim-side autopilot (LibreMetaverse's AutoPilot = the "autopilot" GenericMessage) clamps its goal to the region,
    // so it stops at the border (live 09:28: STUCK at x 0.9 walking west). Within this distance of the exit border she
    // walks forward with her own controls until the region hands her over.
    public const float PushDist = 3f;
    public static bool NeedsPush(Vector3 me, Vector3 target, uint sx = Grid, uint sy = Grid) => ExitDist(me, target, sx, sy) < PushDist;
    // 2026-11-11 Ahern -> Dore: follow aimed at a standoff only ~1 m into the neighbor, she reached x=-0.1,
    // TurnToward faced back into Ahern, and the handoff never fired. Aim several metres past the border.
    public const float CrossAimPastM = 8f;
    public static Vector3 CrossAim(Vector3 me, Vector3 target, uint sx = Grid, uint sy = Grid, float pastM = CrossAimPastM)
    {
        var side = ExitBorder(me, target, sx, sy);
        if (side == null) return target;
        return side switch
        {
            "W" when target.X > -pastM => new Vector3(-pastM, target.Y, target.Z),
            "E" when target.X < sx + pastM => new Vector3(sx + pastM, target.Y, target.Z),
            "S" when target.Y > -pastM => new Vector3(target.X, -pastM, target.Z),
            "N" when target.Y < sy + pastM => new Vector3(target.X, sy + pastM, target.Z),
            _ => target
        };
    }
    // true when she is on or past the exit border but CurrentSim has not changed (handoff never completed)
    public static bool CrossPastBorderNoHandoff(Vector3 me, string side, uint sx = Grid, uint sy = Grid) => side switch
    {
        "W" => me.X <= 0.5f,
        "E" => me.X >= sx - 0.5f,
        "S" => me.Y <= 0.5f,
        "N" => me.Y >= sy - 0.5f,
        _ => false
    };
    public static Vector3 CrossBackoff(Vector3 me, string side, int attempt, float backM = 3f, uint sx = Grid, uint sy = Grid)
    {
        float shift = ((attempt % 2 == 0) ? 1f : -1f) * (1.5f * (1 + attempt / 2));
        return side switch
        {
            "W" => new Vector3(MathF.Max(0f, me.X) + backM, me.Y + shift, me.Z),
            "E" => new Vector3(MathF.Min(sx, me.X) - backM, me.Y + shift, me.Z),
            "S" => new Vector3(me.X + shift, MathF.Max(0f, me.Y) + backM, me.Z),
            "N" => new Vector3(me.X + shift, MathF.Min(sy, me.Y) - backM, me.Z),
            _ => me
        };
    }
    // which border a straight walk from a to b (cur frame) leaves her region through: null = stays inside
    public static string ExitBorder(Vector3 a, Vector3 b, uint sx = Grid, uint sy = Grid)
    {
        if (InRegion(b, sx, sy)) return null;
        float t = 1f; string side = null;
        void Try(float num, float den, string s) { if (MathF.Abs(den) < 1e-6f) return; var tt = num / den; if (tt >= 0 && tt < t) { t = tt; side = s; } }
        var d = b - a;
        if (b.X < 0) Try(-a.X, d.X, "W"); if (b.X >= sx) Try(sx - a.X, d.X, "E");
        if (b.Y < 0) Try(-a.Y, d.Y, "S"); if (b.Y >= sy) Try(sy - a.Y, d.Y, "N");
        return side;
    }
}

// ---- one border crossing at a time (selftested) ----------------------------------------------------------------------
internal sealed class CrossingWatch
{
    public enum Phase { Idle, Crossing, Settling, Failed }
    public Phase State { get; private set; } = Phase.Idle;
    public DateTime Since { get; private set; }
    public ulong From { get; private set; }
    public ulong To { get; private set; }
    public bool AoBefore { get; private set; }
    public bool SeatedBefore { get; private set; }
    public UUID FollowBefore { get; private set; }
    public int Crossings { get; private set; }
    public int Failures { get; private set; }
    public string Last { get; private set; } = "-";
    public double CrossTimeoutS = 30, SettleCapS = 20, FailedHoldS = 10;
    DateTime crossBegan;

    string Set(Phase p, DateTime t, string why) { State = p; Since = t; Last = $"{t:HH:mm:ss} {why}"; return why; }

    // CrossedRegion arrived (UDP packet or event queue; both can arrive for one crossing)
    public string Begin(DateTime t, ulong from, ulong to, bool ao, bool seated, UUID following)
    {
        if (to == from) return null;                                        // a notice naming the region she is already in is not a crossing
                                                                            // (live 2026-12-10 11:50: the event-queue duplicate arrived after the fast
                                                                            // hand-over had settled this watch to Idle and re-opened it to Crossing
                                                                            // with From == To; no SimChanged can ever follow, and the walk waited on
                                                                            // it for ~30 s. The stray log line it produced — "crossing  into region
                                                                            // 27F0000041200 from Xaara Artisan Park", Dir "" — was this case.)
        if (State == Phase.Crossing && To == to) return null;               // duplicate notice
        if (State == Phase.Settling && To == to) return null;               // late duplicate after the region change
        From = from; To = to; AoBefore = ao; SeatedBefore = seated; FollowBefore = following; crossBegan = t;
        return Set(Phase.Crossing, t, $"crossing {SimGeo.Dir(from, to)} into region {to:X}");
    }

    // CurrentSim changed. teleport = a teleport was in progress (not a crossing).
    public string SimChanged(DateTime t, ulong from, ulong to, bool teleport, bool ao, bool seated, UUID following)
    {
        if (teleport) { if (State == Phase.Idle) return null; return Set(Phase.Idle, t, "teleport: crossing watch reset"); }
        if (State != Phase.Crossing)
        {   // CrossedRegion not seen (or a stale state): an adjacent region change without a teleport is a crossing too
            if (from == 0 || !SimGeo.Adjacent(from, to)) { if (State == Phase.Idle) return null; return Set(Phase.Idle, t, "non-adjacent region change: reset"); }
            From = from; AoBefore = ao; SeatedBefore = seated; FollowBefore = following; crossBegan = t;
        }
        To = to; Crossings++;
        return Set(Phase.Settling, t, $"in the new region {SimGeo.Dir(From, to)} after {(t - crossBegan).TotalSeconds:F1} s: settling");
    }

    // the library gave up (RegionCrossed with no new region): she stays in the old one
    public string Failed(DateTime t, string why) { Failures++; return Set(Phase.Failed, t, "crossing FAILED: " + why); }

    // every tick: selfSeen = her avatar object exists in the new region; hudSeen = the AO HUD (or nothing to wait for)
    public string Observe(DateTime t, bool selfSeen, bool hudSeen)
    {
        var age = (t - Since).TotalSeconds;
        switch (State)
        {
            case Phase.Crossing when age > CrossTimeoutS:
                Failures++; return Set(Phase.Failed, t, $"crossing STUCK: no region change {age:F0} s after CrossedRegion");
            case Phase.Settling when selfSeen && (hudSeen || !AoBefore):
                return Set(Phase.Idle, t, $"crossing settled in {(t - crossBegan).TotalSeconds:F1} s");
            case Phase.Settling when age > SettleCapS:
                return Set(Phase.Idle, t, $"crossing settle cap {SettleCapS:F0} s reached (avatar seen {selfSeen}, AO HUD seen {hudSeen})");
            case Phase.Failed when age > FailedHoldS:
                return Set(Phase.Idle, t, "after a failed crossing: idle");
        }
        return null;
    }

    // the few seconds when her own object/attachments are not yet in the new region: don't trust worn/AO checks
    public bool Grace => State is Phase.Crossing or Phase.Settling;
    public bool AssumeAo => Grace && AoBefore && !SeatedBefore;
}

public static partial class Program
{
    static readonly CrossingWatch crossing = new();
    static bool MultiSims => client?.Settings?.Agent?.MultipleSims == true;
    static int NeighborMaxRoots => int.TryParse(Env("GT_NEIGHBOR_MAX_ROOTS", "4000"), out var n) ? n : 4000;
    // per region handle: local ids dropped by the neighbor cap, re-requested when she enters that region
    static readonly ConcurrentDictionary<ulong, HashSet<uint>> droppedBy = new();
    static volatile bool teleportActive; static DateTime teleportActiveAt = DateTime.MinValue;
    // her state as of the last quiet tick (no crossing): the library switches regions inside its own CrossedRegion handler,
    // before ours runs, so "AO on / seated / following" must come from before the switch (live 09:23: the AO read as off
    // in the new region -> the walk re-attached the HUD)
    static (bool ao, bool seated, UUID follow, DateTime t) preCross = (false, false, UUID.Zero, DateTime.MinValue);
    static (bool ao, bool seated, UUID follow) PreCrossState()
    {
        var p = preCross;
        if ((DateTime.Now - p.t).TotalSeconds < 5) return (p.ao, p.seated, p.follow);
        return (false, client.Self.SittingOn != 0, followId);   // no recent snapshot: AO unknown (never assume it on)
    }
    // per region handle: the latest coarse (map) avatar positions, region-local
    static readonly ConcurrentDictionary<ulong, IReadOnlyDictionary<UUID, Vector3>> coarseBy = new();
    // per region: CoarseLocationUpdate packets seen (raw, before the library decodes them) and when the last one came,
    // so 'regions' can tell "nobody on the map" from "this region never sent a map update"
    static readonly ConcurrentDictionary<Simulator, (int n, DateTime last)> coarsePk = new();
    // pure: the map column of 'regions'
    internal static string MapTag(int count, int packets, double ageS) =>
        packets == 0 ? "map  none yet" : string.Format(CultureInfo.InvariantCulture, "map {0,3}, {1:F0}s ago", count, ageS);

    static Simulator[] SimsSnapshot()
    {
        for (int i = 0; i < 3; i++) { try { return client.Network.Simulators.ToArray(); } catch (ArgumentException) { } catch (InvalidOperationException) { } }
        return Array.Empty<Simulator>();
    }

    // the current region first (offset 0), then every connected neighbor with its offset into the current frame
    static List<(Simulator sim, Vector3 off)> ViewSims(bool neighbors = true)
    {
        var res = new List<(Simulator, Vector3)>();
        var cur = client?.Network?.CurrentSim; if (cur == null) return res;
        res.Add((cur, Vector3.Zero));
        if (!neighbors || !MultiSims) return res;
        foreach (var s in SimsSnapshot())
            if (s != null && s != cur && s.Connected && s.Handle != 0 && s.Handle != cur.Handle)
            {
                var off = SimGeo.Offset(cur.Handle, s.Handle);
                if (IsAdjacentOffset(off)) res.Add((s, off));   // 2026-11-09: not the far regions still open after a teleport
            }
        return res;
    }

    // pure (tested, 2026-11-09): a region next to (or diagonal to) the current one. After the 14:21 teleport Peronaut -> Ahern the
    // old Peronaut, Terric, Castiliano and Impetueux stayed connected for ~20-60 s, ~136 regions away; the scene export merged their
    // terrain with Morris into one 8897 x 2753 grid (24.5 M cells, a 464 MB scene.json) and the client went from 0.4 to 8.9 GB.
    internal static bool IsAdjacentOffset(Vector3 off) =>
        Math.Abs(off.X) <= SimGeo.Grid && Math.Abs(off.Y) <= SimGeo.Grid && (off.X != 0 || off.Y != 0);

    // 2026-11-11 16:07: both in Ahern after David's lure; follow used a stale Dore object/coarse (15.3 m west)
    // and she walked into Dore to a ghost at 235.4,-0.9. Nearby also listed the same avatar twice (per-sim
    // duplicates). Track sightings with timestamps, drop other sims when a newer update arrives, expire
    // coarse entries, and prefer the current sim's ObjectUpdate when he is here.
    internal const float AvCoarseExpireS = 4f;
    internal enum AvPosSource { ObjectUpdate, Coarse }
    internal readonly record struct AvPosSighting(UUID Id, ulong Handle, Vector3 LocalPos, DateTime At, AvPosSource Source);

    internal static bool AvCoarseExpired(AvPosSighting e, DateTime now, float expireS) =>
        e.Source == AvPosSource.Coarse && (now - e.At).TotalSeconds > expireS;

    // Neighbor coarse packets are stamped when they arrive, even if the position is a leftover.
    // They must not evict a current-sim ObjectUpdate. A *current-sim* coarse that is newer than a
    // leftover neighbor object *does* replace it (16:07: he was in Ahern on the map, Dore object stale).
    internal static AvPosSighting? PickAvatarPos(IReadOnlyList<AvPosSighting> entries, ulong currentHandle, DateTime now, float coarseExpireS)
    {
        if (entries == null || entries.Count == 0) return null;
        var live = new List<AvPosSighting>();
        foreach (var e in entries)
            if (!AvCoarseExpired(e, now, coarseExpireS)) live.Add(e);
        if (live.Count == 0) return null;
        AvPosSighting? curObj = null, curCoarse = null, nbObj = null, best = null;
        foreach (var e in live)
        {
            if (e.Handle == currentHandle && e.Source == AvPosSource.ObjectUpdate
                && (curObj == null || e.At >= curObj.Value.At)) curObj = e;
            if (e.Handle == currentHandle && e.Source == AvPosSource.Coarse
                && (curCoarse == null || e.At >= curCoarse.Value.At)) curCoarse = e;
            if (e.Handle != currentHandle && e.Source == AvPosSource.ObjectUpdate
                && (nbObj == null || e.At >= nbObj.Value.At)) nbObj = e;
            if (best == null || e.At > best.Value.At
                || (e.At == best.Value.At && e.Source == AvPosSource.ObjectUpdate && best.Value.Source != AvPosSource.ObjectUpdate)
                || (e.At == best.Value.At && e.Source == best.Value.Source && e.Handle == currentHandle && best.Value.Handle != currentHandle))
                best = e;
        }
        if (curObj != null)
        {
            // A newer ObjectUpdate in a neighbor means he already crossed.
            if (nbObj != null && nbObj.Value.At > curObj.Value.At) return nbObj;
            return curObj;
        }
        if (curCoarse != null)
        {
            if (nbObj != null && nbObj.Value.At > curCoarse.Value.At) return nbObj;
            return curCoarse;
        }
        return best;
    }

    internal static List<AvPosSighting> DropOlderOtherSimEntries(IReadOnlyList<AvPosSighting> entries, ulong currentHandle, DateTime now, float coarseExpireS)
    {
        var list = new List<AvPosSighting>();
        var pick = PickAvatarPos(entries, currentHandle, now, coarseExpireS);
        if (pick == null) return list;
        foreach (var e in entries)
            if (e.Handle == pick.Value.Handle) list.Add(e);
        return list;
    }

    static readonly ConcurrentDictionary<(UUID id, ulong handle), AvPosSighting> avPos = new();

    static void NoteAvatarSighting(UUID id, ulong handle, Vector3 local, AvPosSource src)
    {
        if (id == UUID.Zero || handle == 0) return;
        if (client != null && id == client.Self.AgentID) return;
        var sight = new AvPosSighting(id, handle, local, DateTime.Now, src);
        avPos[(id, handle)] = sight;
        var cur = client?.Network?.CurrentSim?.Handle ?? handle;
        var kept = DropOlderOtherSimEntries(SightingsFor(id), cur, DateTime.Now, AvCoarseExpireS);
        var keepHandle = kept.Count > 0 ? kept[0].Handle : handle;
        foreach (var key in avPos.Keys)
            if (key.id == id && key.handle != keepHandle)
                avPos.TryRemove(key, out _);
        FollowNoteLeaderSeen(id, handle);
    }

    static List<AvPosSighting> SightingsFor(UUID id)
    {
        var list = new List<AvPosSighting>();
        foreach (var kv in avPos)
            if (kv.Key.id == id) list.Add(kv.Value);
        return list;
    }

    static Vector3 AvPosInCurrentFrame(AvPosSighting s, ulong currentHandle) =>
        s.LocalPos + SimGeo.Offset(currentHandle, s.Handle);

    // Unique avatars in the current frame (one entry per id), nearest first. Used by nearby / avatars / follow.
    static List<(UUID id, Avatar av, Simulator sim, Vector3 pos, float dist)> TrackedAvatars(float maxDist = float.MaxValue)
    {
        var res = new List<(UUID, Avatar, Simulator, Vector3, float)>();
        var cur = client?.Network?.CurrentSim; if (cur == null) return res;
        var me = client.Self.SimPosition;
        var now = DateTime.Now;
        var ids = new HashSet<UUID>();
        foreach (var key in avPos.Keys) ids.Add(key.id);
        foreach (var id in ids)
        {
            if (id == client.Self.AgentID) continue;
            var pick = PickAvatarPos(SightingsFor(id), cur.Handle, now, AvCoarseExpireS);
            if (pick == null) continue;
            var sim = SimByHandle(pick.Value.Handle) ?? (pick.Value.Handle == cur.Handle ? cur : null);
            if (sim == null) continue;
            var av = sim.ObjectsAvatars.Values.FirstOrDefault(a => a != null && a.ID == id);
            var p = AvPosInCurrentFrame(pick.Value, cur.Handle);
            var d = Vector3.Distance(p, me);
            if (d <= maxDist) res.Add((id, av, sim, p, d));
        }
        return res.OrderBy(r => r.Item5).ToList();
    }

    // avatars streamed by neighbor regions (not the picked current-sim entry), position in the current frame, nearest first
    static List<(Avatar av, Simulator sim, Vector3 pos, float dist)> NeighborAvatars(float maxDist = float.MaxValue)
    {
        var cur = client?.Network?.CurrentSim;
        return TrackedAvatars(maxDist)
            .Where(t => t.av != null && cur != null && t.sim != cur)
            .Select(t => (t.av, t.sim, t.pos, t.dist))
            .ToList();
    }

    // an avatar by id: freshest stamped sighting, in the current region's frame
    static (Avatar av, Simulator sim, Vector3 pos)? FindAvatarAnySim(UUID id)
    {
        var cur = client?.Network?.CurrentSim; if (cur == null || id == UUID.Zero) return null;
        var pick = PickAvatarPos(SightingsFor(id), cur.Handle, DateTime.Now, AvCoarseExpireS);
        if (pick == null) return null;
        var sim = SimByHandle(pick.Value.Handle) ?? (pick.Value.Handle == cur.Handle ? cur : null);
        if (sim == null) return null;
        var av = sim.ObjectsAvatars.Values.FirstOrDefault(a => a != null && a.ID == id);
        return (av, sim, AvPosInCurrentFrame(pick.Value, cur.Handle));
    }

    // AgentUpdate: Movement.SendUpdate(true) always goes to CurrentSim. SendUpdate(reliable, sim) silently
    // drops the packet when that simulator has AgentMovementComplete == false (LibreMetaverse, since SL 1.40.4
    // would otherwise corrupt position). During a push we therefore keep sending to the region she is still in.
    // Sending to the neighbor before the handoff would no-op if the child circuit has not completed movement.
    // We wait briefly for the neighbor Connected + HandshakeComplete so the child agent exists before she steps off.
    // The handoff pump in Crossing.cs sends updates to the new region only after CrossedRegion / SimChanged.
    static Simulator SimByHandle(ulong handle) =>
        client.Network.Simulators.FirstOrDefault(s => s != null && s.Handle == handle);

    static async Task<bool> WaitNeighborCircuit(ulong handle, CancellationToken ct, int waitMs = 2000)
    {
        if (handle == 0) return false;
        var until = DateTime.Now.AddMilliseconds(waitMs);
        while (true)
        {
            var sim = SimByHandle(handle);
            if (sim != null && sim.Connected && sim.HandshakeComplete) return true;
            if (DateTime.Now >= until || ct.IsCancellationRequested)
            {
                Log("walk", $"neighbor circuit for handle {handle:X} not ready (connected={sim?.Connected}, handshake={sim?.HandshakeComplete}, movementComplete={sim?.AgentMovementComplete})");
                return false;
            }
            await Task.Delay(Jitter.Of(100), ct);
        }
    }

    // walk forward with her own controls (AtPos, facing well past the border) until the current region changes.
    // Shared by follow, roam, and walk_to (all call this from NeedsPush). Retries with a backoff if the handoff never fires.
    static async Task<bool> PushAcrossBorder(Vector3 target, string label, CancellationToken ct)
    {
        var cur = client.Network.CurrentSim; if (cur == null) return false;
        var h0 = cur.Handle; var mv = client.Self.Movement; var me = client.Self.SimPosition;
        var side = SimGeo.ExitBorder(me, target);
        var destHandle = SimGeo.HandleAt(h0, target);
        Simulator dest = null;
        if (destHandle != 0 && destHandle != h0)
        {
            await WaitNeighborCircuit(destHandle, ct);
            dest = SimByHandle(destHandle);
        }
        var aim = SimGeo.CrossAim(me, target);
        client.Self.AutoPilotCancel();
        // 2026-11-11 live: Dore S -> Bonifacio succeeded in 2 s (aim was well into the neighbor, CrossedRegion fired,
        // Morris/Bonifacio seed caps were already up). Ahern W and Bonifacio E failed: she stopped at x=-0.1 / x=256.1
        // (~1 m from David), TurnToward the standoff faced back into the current region, she barely moved for 6 s,
        // then we set AtPos=false (killed velocity) and follow treated "1.3 m away" as arrived. No CrossedRegion, so
        // CompleteAgentMovement on the new sim never ran. Root cause is heading + releasing controls on the line,
        // not a missing neighbor circuit (Morris still had its seed cap when she later teleported there).
        Log("walk", $"{label}: {SimGeo.ExitDist(me, target):F1} m from the {side} border: walking across with her own controls, aiming {SimGeo.CrossAimPastM:F0} m into the neighbor at {V(aim)}" +
            (dest != null ? $"; neighbor {dest.Name} connected={dest.Connected} handshake={dest.HandshakeComplete} movementComplete={dest.AgentMovementComplete}" : destHandle != 0 && destHandle != h0 ? "; neighbor circuit not in the sim list yet" : ""));
        var until = DateTime.Now.AddSeconds(12);
        DateTime? pastSince = null;
        int attempt = 0;
        try
        {
            while (DateTime.Now < until && client.Network.CurrentSim?.Handle == h0 && crossing.State != CrossingWatch.Phase.Crossing)
            {
                var p = client.Self.SimPosition;
                var aimNow = SimGeo.CrossAim(p, aim);
                if (attempt > 0 && side is "W" or "E") aimNow = new Vector3(aimNow.X, aim.Y, aimNow.Z);
                if (attempt > 0 && side is "N" or "S") aimNow = new Vector3(aim.X, aimNow.Y, aimNow.Z);
                mv.TurnToward(new Vector3(aimNow.X, aimNow.Y, p.Z));
                mv.AtPos = true; mv.SendUpdate(true);
                if (side != null && SimGeo.CrossPastBorderNoHandoff(p, side))
                {
                    pastSince ??= DateTime.Now;
                    if ((DateTime.Now - pastSince.Value).TotalSeconds >= 4 && attempt < 2)
                    {
                        attempt++;
                        var back = SimGeo.CrossBackoff(p, side, attempt - 1);
                        Log("walk", $"{label}: no handoff after {(DateTime.Now - pastSince.Value).TotalSeconds:F0} s at {V(p)}; backing off to {V(back)} and retrying (attempt {attempt})");
                        var backUntil = DateTime.Now.AddSeconds(2);
                        while (DateTime.Now < backUntil && client.Network.CurrentSim?.Handle == h0 && crossing.State != CrossingWatch.Phase.Crossing)
                        {
                            var q = client.Self.SimPosition;
                            mv.TurnToward(new Vector3(back.X, back.Y, q.Z));
                            mv.AtPos = true; mv.SendUpdate(true);
                            await Task.Delay(Jitter.Of(200), ct);
                        }
                        aim = SimGeo.CrossAim(client.Self.SimPosition, back + (aimNow - p));
                        // shift the deep aim onto the retry offset so we do not retry the exact same line
                        if (side is "W" or "E") aim = new Vector3(aim.X, back.Y, aim.Z);
                        else if (side is "N" or "S") aim = new Vector3(back.X, aim.Y, aim.Z);
                        pastSince = null;
                    }
                }
                else pastSince = null;
                await Task.Delay(Jitter.Of(200), ct);
            }
        }
        finally
        {
            // push-through (Crossing.cs, diagnostic switch, off by default): keep her walking into the new region. Live it
            // froze her at the Ahern plaza edge when controls came during the region's arrival settle, so by default she
            // lets go at the border and the walk resumes after the settle hold (ResumeMinMs)
            if (FastCrossing && PushThrough && client.Network.CurrentSim?.Handle != h0)
            {
                var t1 = DateTime.Now; var tgt = target + SimGeo.Offset(client.Network.CurrentSim.Handle, h0);
                try
                {
                    while ((DateTime.Now - t1).TotalSeconds < 2 && xline.Active && !xline.PushThroughDone(DateTime.Now))
                    {   // TurnToward also puts the camera on her: only once her position reads in the new frame
                        // no controls until the new region's first update of her (it has placed her): live, controls sent
                        // during the arrival froze her at Ahern <12.4,2.1> about one Morris -> Ahern crossing in three
                        bool placed = xline.Has("first_update");
                        var sp = client.Self.SimPosition;
                        if (placed && SimGeo.InRegion(sp)) mv.TurnToward(new Vector3(tgt.X, tgt.Y, sp.Z));
                        if (placed) { mv.AtPos = true; mv.SendUpdate(true); await Task.Delay(Jitter.Of(100), ct); }
                        else { if (mv.AtPos) { mv.AtPos = false; mv.SendUpdate(true); } await Task.Delay(Jitter.Of(20), ct); }
                    }
                }
                catch { }
            }
            // Never freeze on the line: if the handoff did not start, step back into the current region first, then
            // release AtPos. Dropping AtPos at x=256.1 (Bonifacio 16:01:41) or x=-0.1 (Ahern 15:51:05) killed velocity
            // exactly where the source sim still needed a forward walk to send CrossedRegion.
            bool handed = client.Network.CurrentSim?.Handle != h0 || crossing.State == CrossingWatch.Phase.Crossing;
            if (!handed && side != null)
            {
                var p = client.Self.SimPosition;
                if (SimGeo.CrossPastBorderNoHandoff(p, side))
                {
                    var back = SimGeo.CrossBackoff(p, side, 0);
                    Log("walk", $"{label}: handoff did not start at {V(p)}; stepping back to {V(back)} before releasing controls");
                    var backUntil = DateTime.Now.AddSeconds(1.5);
                    try
                    {
                        while (DateTime.Now < backUntil && client.Network.CurrentSim?.Handle == h0 && crossing.State != CrossingWatch.Phase.Crossing)
                        {
                            var q = client.Self.SimPosition;
                            mv.TurnToward(new Vector3(back.X, back.Y, q.Z));
                            mv.AtPos = true; mv.SendUpdate(true);
                            await Task.Delay(Jitter.Of(200), ct);
                        }
                    }
                    catch { }
                }
            }
            mv.AtPos = false; try { mv.SendUpdate(true); } catch { }
        }
        for (int i = 0; i < 20 && crossing.State == CrossingWatch.Phase.Crossing; i++) await Task.Delay(Jitter.Of(FastCrossing ? 50 : 250), ct);
        bool ok = client.Network.CurrentSim?.Handle != h0;
        Log("walk", $"{label}: {(ok ? $"crossed into {client.Network.CurrentSim?.Name}" : $"still in {cur.Name} at {V(client.Self.SimPosition)} after the crossing push")}");
        return ok;
    }

    static string RegionTag(Simulator sim)
    {
        var cur = client.Network.CurrentSim;
        return sim == null || sim == cur ? "" : $"  [{sim.Name} {SimGeo.Dir(cur.Handle, sim.Handle)}]";
    }

    // terrain height at a point in the current frame, from whichever region holds it
    static float? GroundAny(float x, float y)
    {
        var cur = client.Network.CurrentSim; if (cur == null) return null;
        var p = new Vector3(x, y, 0);
        if (SimGeo.InRegion(p)) return Ground(x, y);
        foreach (var (sim, off) in ViewSims().Skip(1))
        {
            var q = p - off;
            if (SimGeo.InRegion(q) && sim.TerrainHeightAtPoint((int)q.X, (int)q.Y, out var h)) return h;
        }
        return null;
    }

    static void HookNeighbors()
    {
        client.Settings.Agent.MultipleSims = Env("GT_MULTI_SIMS", "on") != "off";
        Log("regions", $"neighbor regions (child agents) {(client.Settings.Agent.MultipleSims ? "ON" : "OFF")} (GT_MULTI_SIMS); neighbor cap {NeighborMaxRoots} linksets per region");
        client.Network.SimConnected += (s, e) =>
        {
            var cur = client.Network.CurrentSim;
            if (cur != null && e.Simulator != cur && e.Simulator.Handle != 0)
                Log("regions", $"neighbor connected: {e.Simulator.Name} ({SimGeo.Dir(cur.Handle, e.Simulator.Handle)}) {e.Simulator.IPEndPoint}");
        };
        client.Network.SimDisconnected += (s, e) => { if (e.Simulator != null) { coarseBy.TryRemove(e.Simulator.Handle, out _); coarsePk.TryRemove(e.Simulator, out _); droppedBy.TryRemove(e.Simulator.Handle, out _); foreach (var key in avPos.Keys) if (key.handle == e.Simulator.Handle) avPos.TryRemove(key, out _); Log("regions", $"region disconnected: {e.Simulator.Name}"); } };
        client.Self.TeleportProgress += (s, e) =>
        {
            if (e.Status is TeleportStatus.Start or TeleportStatus.Progress) { teleportActive = true; teleportActiveAt = DateTime.Now; }
            else if (e.Status is TeleportStatus.Finished or TeleportStatus.Failed or TeleportStatus.Cancelled) { _ = Task.Run(async () => { await SimPace.Settle(3000); teleportActive = false; }); }
        };
        void Began(ulong to)
        {
            var cur = client.Network.CurrentSim; if (cur == null) return;
            var (ao0, seated0, follow0) = PreCrossState();
            var r = crossing.Begin(DateTime.Now, cur.Handle, to, ao0, seated0, follow0);
            if (r != null) Log("crossing", $"{r} from {cur.Name} at {V(client.Self.SimPosition)}{(followId != UUID.Zero ? $", following {followName}" : "")}");
        }
        client.Network.RegisterCallback(PacketType.CrossedRegion, (s, e) => { try { Began(((CrossedRegionPacket)e.Packet).RegionData.RegionHandle); } catch { } });
        client.Network.RegisterEventCallback("CrossedRegion", (key, msg, sim) => { try { Began(((LibreMetaverse.Messages.Linden.CrossedRegionMessage)msg).RegionHandle); } catch { } });
        client.Self.RegionCrossed += (s, e) =>
        {
            if (e.NewSimulator == null) { Log("crossing", crossing.Failed(DateTime.Now, $"the library could not enter the new region; staying in {e.OldSimulator?.Name}")); client.Self.AutoPilotCancel(); }
        };
        client.Network.SimChanged += (s, e) =>
        {
            var cur = client.Network.CurrentSim; if (cur == null) return;
            bool tp = teleportActive && (DateTime.Now - teleportActiveAt).TotalSeconds < 90;
            if (tp) { StopRoamIfOn("teleport"); FollowNoteTeleport("region change"); }
            var (ao0, seated0, follow0) = PreCrossState();
            var r = crossing.SimChanged(DateTime.Now, e.PreviousSimulator?.Handle ?? 0, cur.Handle, tp, ao0, seated0, follow0);
            if (tp || (e.PreviousSimulator != null && e.PreviousSimulator.Handle != 0 && !SimGeo.Adjacent(e.PreviousSimulator.Handle, cur.Handle)))
                _ = Task.Run(async () => { await Task.Delay(Jitter.Of(20000)); PruneFarRegions("after a teleport"); });
            if (r != null) Log("crossing", $"{r}: now in {cur.Name}{(e.PreviousSimulator != null ? $" (from {e.PreviousSimulator.Name})" : "")}");
            if (!tp && e.PreviousSimulator != null && e.PreviousSimulator.Handle != 0 && SimGeo.Adjacent(e.PreviousSimulator.Handle, cur.Handle))
                CrossingEntered(e.PreviousSimulator, cur);   // Crossing.cs: timeline + fast hand-over
            if (droppedBy.TryRemove(cur.Handle, out var dropped) && dropped.Count > 0)
            {   // objects the neighbor cap dropped while she was a child agent here: the region thinks she has them
                List<uint> ids; lock (dropped) ids = dropped.ToList();
                foreach (var chunk in ids.Chunk(200)) try { client.Objects.RequestObjects(cur, chunk.ToList()); } catch { }
                Log("regions", $"entered {cur.Name}: re-requested {ids.Count} objects dropped by the neighbor cap");
            }
        };
        client.Network.RegisterCallback(PacketType.CoarseLocationUpdate, (s, e) =>
        {
            if (e.Simulator != null) coarsePk.AddOrUpdate(e.Simulator, _ => (1, DateTime.Now), (_, v) => (v.n + 1, DateTime.Now));
        });
        client.Grid.CoarseLocationUpdate += (s, e) =>
        {
            if (e.Simulator == null || e.Simulator.Handle == 0) return;
            coarseBy[e.Simulator.Handle] = e.Positions;
            if (e.Positions != null)
                foreach (var (id, p) in e.Positions)
                    NoteAvatarSighting(id, e.Simulator.Handle, p, AvPosSource.Coarse);
            if (e.Simulator != client.Network.CurrentSim) RequestCoarseNames(e.NewEntries);   // the current region's: HookCoarse
        };
        client.Objects.AvatarUpdate += (s, e) =>
        {
            try
            {
                if (e.Avatar == null || e.Simulator == null || e.Simulator.Handle == 0) return;
                var p = PositionHelper.GetAvatarPosition(e.Simulator, e.Avatar);
                NoteAvatarSighting(e.Avatar.ID, e.Simulator.Handle, p, AvPosSource.ObjectUpdate);
            }
            catch { }
        };
        client.Objects.TerseObjectUpdate += (s, e) =>
        {
            try
            {
                if (e.Simulator == null || e.Simulator.Handle == 0 || e.Prim == null || !e.Update.Avatar) return;
                NoteAvatarSighting(e.Prim.ID, e.Simulator.Handle, e.Update.Position, AvPosSource.ObjectUpdate);
            }
            catch { }
        };
        HookCrossingTimeline();
    }

    // called every second from Ticker(): crossing state + neighbor object cap
    static int nbTick;
    static void NeighborTick()
    {
        if (!LoggedIn) return;
        var cur = client.Network.CurrentSim; if (cur == null) return;
        if (crossing.State == CrossingWatch.Phase.Idle && cur.AgentMovementComplete)
            preCross = (AoStateNow().active, client.Self.SittingOn != 0, followId, DateTime.Now);
        if (crossing.State != CrossingWatch.Phase.Idle && !(FastCrossing && xline.Active && crossing.State == CrossingWatch.Phase.Settling))   // fast: Crossing.cs checks every 50 ms
        {
            bool self = cur.ObjectsAvatars.Values.Any(a => a != null && a.ID == client.Self.AgentID);
            bool hud = false; try { hud = AoHudWorn(); } catch { }
            var r = crossing.Observe(DateTime.Now, self, hud);
            if (r != null)
            {
                Log("crossing", $"{r}; in {cur.Name} at {V(client.Self.SimPosition)}, AO {AoFlag()}, follow {(followId == UUID.Zero ? "-" : followName)}");
                if (r.Contains("settled")) XMark("settled");
                if (r.Contains("STUCK")) _ = Task.Run(CrossingRecover);
            }
        }
        if (++nbTick % 10 == 0 && MultiSims) TrimNeighborObjects();
        if (nbTick % 60 == 0 && MultiSims && crossing.State == CrossingWatch.Phase.Idle) PruneFarRegions("periodic");
    }

    // regions that are neither hers nor adjacent (left behind by a teleport; the grid closes them after a minute or so):
    // close them now, their objects are dead weight under the 768 MB cap
    static void PruneFarRegions(string why)
    {
        var cur = client.Network.CurrentSim; if (cur == null || cur.Handle == 0 || !LoggedIn) return;
        if (crossing.State != CrossingWatch.Phase.Idle) return;
        foreach (var s in SimsSnapshot())
        {
            if (s == null || s == cur || s.Handle == 0 || SimGeo.Adjacent(cur.Handle, s.Handle)) continue;
            int n = s.ObjectsPrimitives.Count;
            try { client.Network.DisconnectSim(s, true); Log("regions", $"closed {s.Name} ({why}): not adjacent to {cur.Name}, {n} objects released"); }
            catch (Exception ex) { Log("regions", $"close {s.Name} failed: {ex.GetBaseException().Message}"); }
        }
    }

    // a crossing that never finished: stop the autopilot, re-send her state to the region she is in (AgentUpdate), and
    // re-request her own object; the library has already restored the old region as current when it gave up
    static async Task CrossingRecover()
    {
        try
        {
            client.Self.AutoPilotCancel();
            client.Self.Movement.SendUpdate(true);
            await SimPace.Settle(2000);
            var cur = client.Network.CurrentSim;
            Log("crossing", $"recovery: in {cur?.Name} at {V(client.Self.SimPosition)}, movement complete {cur?.AgentMovementComplete}");
            if (cur != null && !cur.AgentMovementComplete) { client.Self.CompleteAgentMovement(cur); Log("crossing", "recovery: CompleteAgentMovement re-sent"); }
        }
        catch (Exception ex) { Log("crossing", "recovery error: " + ex.GetBaseException().Message); }
    }

    // pure: which of a neighbor's root objects to drop to stay under the cap (farthest from her first; never avatar
    // attachments or anything an avatar sits on). roots: (localId, distance, protected)
    internal static List<uint> TrimPlan(IEnumerable<(uint id, float dist, bool keep)> roots, int total, int cap)
    {
        var drop = new List<uint>();
        if (total <= cap) return drop;
        int over = total - cap;
        foreach (var r in roots.Where(r => !r.keep).OrderByDescending(r => r.dist))
        {
            if (over <= 0) break;
            drop.Add(r.id); over--;
        }
        return drop;
    }

    // keeps each neighbor's object table under GT_NEIGHBOR_MAX_ROOTS linksets: drops the farthest unattached linksets
    // locally (halved cap under heap pressure); their ids are kept and re-requested when she enters that region.
    static void TrimNeighborObjects()
    {
        int cap = NeighborMaxRoots; if (cap <= 0) return;
        long heapMb = GC.GetTotalMemory(false) / 1048576;
        if (heapMb > 448) cap /= 2;
        var me = client.Self.SimPosition;
        foreach (var (sim, off) in ViewSims().Skip(1))
        {
            var all = sim.ObjectsPrimitives.Values.Where(p => p != null).ToList();
            var rootList = all.Where(p => p.ParentID == 0).ToList();
            if (rootList.Count <= cap) continue;
            var seats = sim.ObjectsAvatars.Values.Where(a => a != null && a.ParentID != 0).Select(a => a.ParentID).ToHashSet();
            var children = all.Where(p => p.ParentID != 0).GroupBy(p => p.ParentID).ToDictionary(g => g.Key, g => g.Select(p => p.LocalID).ToList());
            var roots = rootList.Select(p => (p.LocalID, Vector3.Distance(p.Position + off, me),
                seats.Contains(p.LocalID) || (children.TryGetValue(p.LocalID, out var ch) && ch.Any(seats.Contains)))).ToList();
            var drop = TrimPlan(roots, roots.Count, cap);
            var rec = droppedBy.GetOrAdd(sim.Handle, _ => new HashSet<uint>());
            int n = 0;
            foreach (var id in drop)
            {
                if (children.TryGetValue(id, out var ch)) foreach (var c in ch) if (sim.ObjectsPrimitives.TryRemove(c, out _)) { n++; lock (rec) rec.Add(c); }
                if (sim.ObjectsPrimitives.TryRemove(id, out _)) { n++; lock (rec) rec.Add(id); }
            }
            if (n > 0) Log("regions", $"neighbor {sim.Name}: dropped {n} far objects ({drop.Count} linksets) to keep {cap} linksets (heap {heapMb} MB)");
        }
    }

    // walk_to [<region>] <x> <y> [z] -> target in the current region's frame (region = current or a connected neighbor)
    static (Vector3? t, string err) ParseWalkTo(string[] a)
    {
        const string usage = "usage: walk_to [<region>] <x> <y> [z]  (region-local; a neighbor region's name walks across the border; x/y beyond 0-256 = across the border)";
        int nNum = 0;
        for (int i = a.Length - 1; i >= 0 && nNum < 3 && F(a[i], out _); i--) nNum++;
        if (nNum < 2) return (null, usage);
        var nums = a.Skip(a.Length - nNum).Select(x => { F(x, out var f); return f; }).ToArray();
        var region = string.Join(' ', a.Take(a.Length - nNum)).Trim().Trim('"');
        var cur = client.Network.CurrentSim; if (cur == null) return (null, "not connected");
        var off = Vector3.Zero;
        if (region.Length > 0 && !region.Equals(cur.Name, StringComparison.OrdinalIgnoreCase))
        {
            var nb = ViewSims().Skip(1).FirstOrDefault(v => v.sim.Name.Equals(region, StringComparison.OrdinalIgnoreCase));
            if (nb.sim == null) return (null, $"'{region}' is not a connected neighbor region (neighbors: {string.Join(", ", ViewSims().Skip(1).Select(v => v.sim.Name))}); use teleport");
            off = nb.off;
        }
        var xy = new Vector3(nums[0], nums[1], 0) + off;
        float z = nNum == 3 ? nums[2] : (GroundAny(xy.X, xy.Y) ?? client.Self.SimPosition.Z);
        var t = new Vector3(xy.X, xy.Y, z);
        var h = SimGeo.HandleAt(cur.Handle, t);
        if (h != cur.Handle && !ViewSims().Skip(1).Any(v => v.sim.Handle == h)) return (null, $"{V(t)} is in region {h:X}, which is not a connected neighbor; use teleport");
        if (HDist(client.Self.SimPosition, t) > 400) return (null, $"{HDist(client.Self.SimPosition, t):F0} m is too far for a walk; use teleport");
        return (t, null);
    }

    static string RegionsCmd(string[] a)
    {
        if (a.Length > 0 && a[0] == "selftest") return NeighborSelfTest();
        var cur = client.Network.CurrentSim; if (cur == null) return "not connected";
        var me = client.Self.SimPosition;
        var sb = new StringBuilder();
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        sb.AppendLine($"regions: {(MultiSims ? "neighbors ON" : "neighbors OFF (GT_MULTI_SIMS=off)")}; she is in {cur.Name} at {V(me)}, {SimGeo.EdgeDist(me, cur.SizeX == 0 ? 256 : cur.SizeX, cur.SizeY == 0 ? 256 : cur.SizeY):F0} m from the nearest border; " +
                      $"draw distance {client.Self.Movement.Camera.Far:F0} m; heap {GC.GetTotalMemory(false) / 1048576} MB, rss {proc.WorkingSet64 / 1048576} MB");
        foreach (var s in SimsSnapshot().OrderBy(s => s == cur ? 0 : 1).ThenBy(s => s.Name))
        {
            var dir = s == cur ? "HERE" : s.Handle == 0 ? "?" : SimGeo.Dir(cur.Handle, s.Handle);
            var dist = s == cur ? 0 : s.Handle == 0 ? -1 : SimGeo.DistToRegion(cur.Handle, s.Handle, me);
            int coarse = coarseBy.TryGetValue(s.Handle, out var c) ? c.Count : 0;
            var pk = coarsePk.TryGetValue(s, out var pv) ? pv : (0, DateTime.Now);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  {0,-4} {1,-24} {2}  {3}  objects {4,6}  avatars {5,3} ({6})  {7}{8}",
                dir, string.IsNullOrEmpty(s.Name) ? "(no handshake yet)" : s.Name, s.Handle == 0 ? "handle ?" : $"{SimGeo.Origin(s.Handle).x / 256},{SimGeo.Origin(s.Handle).y / 256}",
                dist < 0 ? "    ?" : $"{dist,5:F0} m", s.ObjectsPrimitives.Count, s.ObjectsAvatars.Count, MapTag(coarse, pk.Item1, (DateTime.Now - pk.Item2).TotalSeconds),
                s.Connected ? "connected" : "NOT connected", s.Caps == null ? ", no caps" : ""));
        }
        sb.AppendLine($"crossing: {crossing.State} (crossings {crossing.Crossings}, failures {crossing.Failures}); last: {crossing.Last}");
        return sb.ToString().TrimEnd();
    }

    internal static string NeighborSelfTest()
    {
        var sb = new StringBuilder(); int pass = 0, fail = 0;
        void C(bool ok, string w) { if (ok) pass++; else fail++; sb.AppendLine($"{(ok ? "PASS" : "FAIL")} {w}"); }
        bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-3f;
        // a mainland-like block: region (1000, 1000) on the grid and its 8 neighbors
        ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
        ulong cur = H(1000, 1000), east = H(1001, 1000), west = H(999, 1000), north = H(1000, 1001), ne = H(1001, 1001), sw = H(999, 999), far = H(1002, 1000);
        C(SimGeo.Origin(cur) == (256000u, 256000u), "handle -> global origin (256 m grid)");
        C(Near(SimGeo.Offset(cur, east), new Vector3(256, 0, 0)) && Near(SimGeo.Offset(cur, west), new Vector3(-256, 0, 0)) && Near(SimGeo.Offset(cur, sw), new Vector3(-256, -256, 0)),
          "offset of a neighbor into the current frame: E +256 x, W -256 x, SW -256,-256");
        C(Near(SimGeo.ToCur(cur, east, new Vector3(3, 100, 25)), new Vector3(259, 100, 25)) && Near(SimGeo.ToCur(east, cur, new Vector3(250, 100, 25)), new Vector3(-6, 100, 25)),
          "a point 3 m into the east neighbor reads x 259 here; 6 m before the border reads x -6 from the east side");
        C(Near(SimGeo.ToCur(cur, east, SimGeo.ToCur(east, cur, new Vector3(17, 42, 30))), new Vector3(17, 42, 30)), "frame round trip is exact");
        C(SimGeo.HandleAt(cur, new Vector3(10, 10, 0)) == cur && SimGeo.HandleAt(cur, new Vector3(259, 10, 0)) == east && SimGeo.HandleAt(cur, new Vector3(-0.5f, 10, 0)) == west
          && SimGeo.HandleAt(cur, new Vector3(300, 300, 0)) == ne && SimGeo.HandleAt(cur, new Vector3(256, 0, 0)) == east, "which region holds a point (borders belong to the higher region)");
        C(SimGeo.HandleAt(SimGeo.Handle(0, 0), new Vector3(-1, 5, 0)) == 0, "a point west of the grid's edge has no region");
        C(SimGeo.Dir(cur, east) == "E" && SimGeo.Dir(cur, ne) == "NE" && SimGeo.Dir(cur, sw) == "SW" && SimGeo.Dir(cur, north) == "N" && SimGeo.Dir(cur, cur) == "", "compass direction of a neighbor");
        C(SimGeo.Adjacent(cur, east) && SimGeo.Adjacent(cur, ne) && SimGeo.Adjacent(cur, sw) && !SimGeo.Adjacent(cur, far) && !SimGeo.Adjacent(cur, cur), "adjacent: edges and corners, not two away, not itself");
        C(MathF.Abs(SimGeo.EdgeDist(new Vector3(250, 128, 0)) - 6) < 1e-3f && MathF.Abs(SimGeo.DistToRegion(cur, east, new Vector3(250, 128, 0)) - 6) < 1e-3f
          && SimGeo.DistToRegion(cur, east, new Vector3(260, 5, 0)) == 0 && MathF.Abs(SimGeo.DistToRegion(cur, ne, new Vector3(253, 252, 0)) - 5) < 1e-3f, "distances to the border / to a neighbor square (corner = diagonal)");
        C(SimGeo.ExitBorder(new Vector3(250, 100, 0), new Vector3(262, 100, 0)) == "E" && SimGeo.ExitBorder(new Vector3(100, 5, 0), new Vector3(100, -3, 0)) == "S"
          && SimGeo.ExitBorder(new Vector3(10, 10, 0), new Vector3(20, 20, 0)) == null && SimGeo.ExitBorder(new Vector3(250, 250, 0), new Vector3(270, 258, 0)) == "E", "exit border of a straight walk");
        C(SimGeo.NeedsPush(new Vector3(0.9f, 241, 0), new Vector3(-9.6f, 237.9f, 0)) && !SimGeo.NeedsPush(new Vector3(8, 241, 0), new Vector3(-9.6f, 237.9f, 0))
          && !SimGeo.NeedsPush(new Vector3(1, 100, 0), new Vector3(5, 100, 0)) && SimGeo.NeedsPush(new Vector3(254, 254, 0), new Vector3(262, 255, 0))
          && !SimGeo.NeedsPush(new Vector3(1, 128, 0), new Vector3(100, 300, 0)), "border push: only within 3 m of the border the walk leaves through (not another nearby edge)");
        // 2026-11-11 Ahern -> Dore: standoff ~1 m into Dore must still aim 8 m past the border, not at x≈0
        var ahernFollowAim = SimGeo.CrossAim(new Vector3(2.2f, 24.5f, 40.2f), new Vector3(-0.01f, 24.12f, 40.2f));
        C(ahernFollowAim.X <= -8f + 1e-3f && MathF.Abs(ahernFollowAim.Y - 24.12f) < 1e-3f, "cross aim: a standoff 1 m into the west neighbor is extended 8 m past the border");
        var deep = SimGeo.CrossAim(new Vector3(250f, 128f, 0), new Vector3(280f, 130f, 0));
        C(MathF.Abs(deep.X - 280f) < 1e-3f && MathF.Abs(deep.Y - 130f) < 1e-3f, "cross aim: a target already deeper than 8 m is kept");
        C(SimGeo.CrossPastBorderNoHandoff(new Vector3(-0.1f, 24.1f, 40.2f), "W")
          && !SimGeo.CrossPastBorderNoHandoff(new Vector3(2.2f, 24.5f, 40.2f), "W")
          && SimGeo.CrossPastBorderNoHandoff(new Vector3(255.8f, 10f, 0), "E"), "past-border-no-handoff: x=-0.1 on the west edge, not x=2.2");
        var back = SimGeo.CrossBackoff(new Vector3(-0.1f, 24.1f, 40.2f), "W", 0);
        C(back.X >= 2.9f && back.X <= 3.1f, "cross backoff: a few metres back into the current region");
        // walking frame shift: a target given before the crossing, re-expressed after entering the east region
        var target = new Vector3(270, 100, 25); var inEast = target + SimGeo.Offset(east, cur);
        C(Near(inEast, new Vector3(14, 100, 25)), "walk target 270,100 becomes 14,100 after crossing east");

        // crossing state machine
        var t0 = new DateTime(2026, 10, 6, 10, 0, 0); var w = new CrossingWatch(); var follow = UUID.Random();
        C(w.Begin(t0, cur, east, true, false, follow) != null && w.State == CrossingWatch.Phase.Crossing && w.Grace && w.AssumeAo, "CrossedRegion -> Crossing, grace, AO assumed");
        C(w.Begin(t0.AddSeconds(0.2), cur, east, true, false, follow) == null, "the duplicate notice (UDP + event queue) is ignored");
        C(w.SimChanged(t0.AddSeconds(1.5), cur, east, false, false, false, UUID.Zero) != null && w.State == CrossingWatch.Phase.Settling && w.AoBefore && w.FollowBefore == follow,
          "region change -> Settling; keeps the state from before the crossing (AO on, following)");
        C(w.Observe(t0.AddSeconds(2), false, false) == null && w.Grace, "still settling while her avatar object is not in the new region");
        C(w.Observe(t0.AddSeconds(3), true, false) == null && w.Grace, "AO was on: waits for the AO HUD too");
        var s1 = w.Observe(t0.AddSeconds(4), true, true);
        C(s1 != null && s1.Contains("settled") && w.State == CrossingWatch.Phase.Idle && !w.Grace && w.Crossings == 1, "avatar + HUD seen -> settled, idle");
        w.Begin(t0.AddSeconds(10), east, cur, false, false, UUID.Zero);
        C(w.Observe(t0.AddSeconds(25), false, false) == null && w.State == CrossingWatch.Phase.Crossing, "no region change for 15 s: still crossing");
        var st = w.Observe(t0.AddSeconds(41), false, false);
        C(st != null && st.Contains("STUCK") && w.State == CrossingWatch.Phase.Failed && w.Failures == 1 && !w.Grace, "no region change 30 s after CrossedRegion -> STUCK (recover)");
        C(w.Observe(t0.AddSeconds(52), false, false) != null && w.State == CrossingWatch.Phase.Idle, "failed -> idle after the hold");
        C(w.SimChanged(t0.AddSeconds(60), cur, east, false, true, false, UUID.Zero) != null && w.State == CrossingWatch.Phase.Settling && w.Crossings == 2, "adjacent region change without CrossedRegion still counts as a crossing");
        C(w.Observe(t0.AddSeconds(81), false, false)?.Contains("settle cap") == true && w.State == CrossingWatch.Phase.Idle, "settle cap: never stuck in grace");
        C(w.SimChanged(t0.AddSeconds(90), cur, far, false, true, false, UUID.Zero) == null && w.State == CrossingWatch.Phase.Idle, "non-adjacent change (teleport) is not a crossing");
        w.Begin(t0.AddSeconds(100), cur, east, true, false, UUID.Zero);
        C(w.SimChanged(t0.AddSeconds(101), cur, far, true, true, false, UUID.Zero) != null && w.State == CrossingWatch.Phase.Idle, "a teleport during a crossing resets the watch");
        w.Begin(t0.AddSeconds(110), cur, east, true, true, UUID.Zero);
        C(w.Grace && !w.AssumeAo, "seated (vehicle) crossing: grace, but no AO assumption");
        C(w.SimChanged(t0.AddSeconds(111), cur, east, false, false, true, UUID.Zero) != null && w.Observe(t0.AddSeconds(112), true, false) == null && w.Grace,
          "seated: AO was on -> waits for the HUD");
        C(w.Failed(t0.AddSeconds(113), "x") != null && w.State == CrossingWatch.Phase.Failed, "library gave up -> Failed");

        // neighbor object cap
        var roots = new List<(uint, float, bool)> { (1, 10, false), (2, 200, false), (3, 150, true), (4, 90, false), (5, 120, false) };
        C(TrimPlan(roots, 5, 10).Count == 0, "under the cap: nothing dropped");
        var tp = TrimPlan(roots, 5, 3);
        C(tp.SequenceEqual(new uint[] { 2, 5 }), "over the cap by 2: the two farthest unprotected (seats/attachments kept)");
        C(TrimPlan(roots, 5, 0).Count == 4, "cap 0: every unprotected root, never a protected one");

        // chat position from a neighbor region, and the chat dedupe
        C(Near(ChatPosInCur(cur, east, new Vector3(2, 50, 22)), new Vector3(258, 50, 22)) && ChatPosInCur(cur, cur, new Vector3(2, 50, 22)) == new Vector3(2, 50, 22)
          && ChatPosInCur(0, east, new Vector3(2, 50, 22)) == new Vector3(2, 50, 22), "chat position from a neighbor region in the current frame");
        var dd = new Dictionary<string, DateTime>(); var who = UUID.Random();
        C(!ChatDup(dd, who, "hi", t0) && ChatDup(dd, who, "hi", t0.AddSeconds(1)) && !ChatDup(dd, who, "hi", t0.AddSeconds(5)) && !ChatDup(dd, who, "hello", t0.AddSeconds(5.5)),
          "the same line from two regions within 2 s is shown once");

        // terrain of her region + its east neighbor on one grid (look renders across a border)
        float?[,] G(float v, bool holes = false) { var g = new float?[3, 3]; for (int j = 0; j < 3; j++) for (int i = 0; i < 3; i++) g[j, i] = holes && i == 1 ? null : v; return g; }
        var (mx0, my0, mh) = MergeTerrain(new() { (0, 0, G(20)), (2, 0, G(30)) }, 3);
        C(mx0 == 0 && my0 == 0 && mh.GetLength(1) == 5 && mh.GetLength(0) == 3 && mh[1, 2] == 20 && mh[1, 3] == 30 && mh[1, 0] == 20,
          "terrain merge: shared border column keeps her region's value, neighbor continues east");
        var (wx0, _, wh) = MergeTerrain(new() { (0, 0, G(20, holes: true)), (-2, 0, G(10)) }, 3);
        C(wx0 == -2 && wh[0, 0] == 10 && wh[1, 3] != null && wh.Cast<float?>().All(v => v != null), "terrain merge: west neighbor (negative origin), holes filled from neighbors");

        // environment cache: per region AND parcel (a parcel EEP override must not reuse the region's sky), 10 min
        var envT = new DateTime(2026, 10, 6, 16, 27, 0, DateTimeKind.Utc); var envC = (handle: 7UL, parcel: 3, t: envT, env: (OSD)new OSDMap());
        C(EnvCacheHit(envC, 7, 3, envT.AddMinutes(9)) && !EnvCacheHit(envC, 7, 4, envT.AddMinutes(1)) && !EnvCacheHit(envC, 8, 3, envT.AddMinutes(1))
          && !EnvCacheHit(envC, 7, 3, envT.AddMinutes(11)) && !EnvCacheHit((7UL, 3, envT, null), 7, 3, envT), "env cache: same region + parcel within 10 min only");

        // crossing timeline (Crossing.cs): first mark wins, ms after CrossedRegion, movement gap, hand-over pump stop
        var x0 = new DateTime(2026, 10, 6, 10, 0, 0); var xl = new CrossTimeline();
        C(!xl.Mark("sim_changed", x0), "timeline: no marks before Start");
        xl.Start(x0, "Ahern", "Morris", true, x0.AddMilliseconds(-150));
        xl.Mark("cam_sent", x0.AddMilliseconds(4)); xl.Mark("movement_complete", x0.AddMilliseconds(120));
        C(!xl.Mark("movement_complete", x0.AddMilliseconds(900)) && xl.Ms("movement_complete") == 120, "timeline: first mark wins (a late duplicate is ignored)");
        C(!xl.HandoffDone(x0.AddMilliseconds(300)) && xl.HandoffDone(x0.AddMilliseconds(421)), "timeline: AgentUpdate pump runs until AgentMovementComplete + 300 ms");
        var xl2 = new CrossTimeline(); xl2.Start(x0, "a", "b", true, null);
        C(!xl2.HandoffDone(x0.AddMilliseconds(2400)) && xl2.HandoffDone(x0.AddMilliseconds(2600)), "timeline: pump stops at 2.5 s without AgentMovementComplete");
        xl.Mark("moving", x0.AddMilliseconds(250));
        C(xl.MoveGapMs == 400 && xl.Summary().Contains("cam_sent +4") && xl.Summary().Contains("movement gap 0.40 s"), "timeline: summary + movement gap (last moving update in the old region -> first in the new)");
        var hA = SimGeo.Handle(256000, 256000); var hS = SimGeo.Handle(256000, 255744);   // she walks south into hS
        {   // her local id on entering a region that still holds copies of her avatar from earlier visits
            var me = new UUID("11111111-2222-3333-4444-555555555555"); var other = UUID.Random();
            var avs = new[] { (233139547u, me), (233139988u, me), (233140135u, me), (233140200u, other) };
            C(AgentManager.PickSelfLocalID(233140135u, avs, me) == 233140135u, "crossing: keeps the local id her full update already set");
            C(AgentManager.PickSelfLocalID(772676305u, avs, me) == 233140135u, "crossing: else takes her newest avatar entry, not an older copy or someone else");
            C(AgentManager.PickSelfLocalID(5u, new[] { (9u, other) }, me) == 5u, "crossing: no entry for her yet: keeps the old id until her update arrives");
        }
        {   // the border push hands over to the autopilot only once she walks in the new region
            var tl = new CrossTimeline(); var tz = new DateTime(2026, 10, 6, 10, 0, 0); tl.Start(tz, "Morris", "Ahern", true, tz.AddMilliseconds(-200));
            tl.Mark("movement_complete", tz.AddMilliseconds(70));
            C(!tl.PushThroughDone(tz.AddMilliseconds(100)), "crossing: push goes on past AgentMovementComplete");
            tl.Mark("moving", tz.AddMilliseconds(220));
            C(!tl.PushThroughDone(tz.AddMilliseconds(500)) && tl.PushThroughDone(tz.AddMilliseconds(620)), "crossing: push ends 400 ms after she moves in the new region");
            var tl2 = new CrossTimeline(); tl2.Start(tz, "A", "B", true, null);
            C(tl2.PushThroughDone(tz.AddMilliseconds(1500)), "crossing: push ends after 1.5 s even if she never moves");
            var smp = new List<(DateTime, Vector3)>();
            for (int i = 0; i <= 10; i++) smp.Add((tz.AddMilliseconds(i * 100), new Vector3(i < 4 ? 0.1f : 1.2f, 0f, i < 4 ? -2f : 0f)));
            C(Math.Abs(CrossTimeline.StillSeconds(smp) - 0.4) < 0.01, "crossing: stood-still time counts only horizontal speed below 0.3 m/s");
        }
        {   var tc = new DateTime(2026, 10, 6, 11, 0, 0);
            C(CrossingSettling(tc.AddMilliseconds(900), tc, 1600) && !CrossingSettling(tc.AddMilliseconds(1700), tc, 1600), "crossing: walks/follow hold for 1.6 s after CrossedRegion, then resume");
            C(!CrossingSettling(tc.AddMilliseconds(100), tc, 0) && !CrossingSettling(tc.AddMilliseconds(-50), tc, 1600), "crossing: no hold when switched off or before the crossing");
            C(!CrossingSettling(tc.AddMilliseconds(200), tc, 1600, true), "crossing: clear arrival = walks/follow go at her first update");
            C(CrossingSettling(tc.AddMilliseconds(200), tc, 1600, false) && CrossingSettling(tc.AddMilliseconds(200), tc, 1600, null) && !CrossingSettling(tc.AddMilliseconds(1700), tc, 1600, false), "crossing: arrival blocked or not known yet = the full 1.6 s hold");
        }
        {   // Ahern's 'half wall, darker' 2 m past the Morris border (live map 2026-10-06): 6.7 x 0.5 x 1.0 m at <11.3,3.0,39.4>, 45 deg
            var wc = new Vector3(11.3f, 3.0f, 39.4f); var wr = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 4); var ws = new Vector3(6.7f, 0.5f, 1.0f);
            C(BodyInBox(new Vector3(12.3f, 1.9f, 39.0f), wc, wr, ws), "arrival: the spot the region put her (knee-deep at <12.3,1.9,39.0>) is inside the half wall");
            C(BodyInBox(new Vector3(12.5f, 2.0f, 39.8f), wc, wr, ws), "arrival: the frozen spot <12.5,2.0,39.8> is inside the half wall");
            C(!BodyInBox(new Vector3(12.4f, 0.3f, 39.8f), wc, wr, ws), "arrival: 1.2 m south of the wall line is clear");
            C(!BodyInBox(new Vector3(42f, 2f, 42.8f), wc, wr, ws), "arrival: far away is clear");
            var fc = new Vector3(5f, 5f, 38.8f); var fs = new Vector3(10f, 10f, 0.2f);
            C(!BodyInBox(new Vector3(5f, 5f, 39.76f), fc, Quaternion.Identity, fs), "arrival: standing on a floor prim is not inside it");
            var mc = new Vector3(14.6f, 249.0f, 39.0f); var ms = new Vector3(10f, 10f, 0.8f);   // Morris's ground slab, top 39.4 (live)
            C(BodyInBox(new Vector3(14.2f, 253.8f, 39.9f), mc, Quaternion.Identity, ms), "arrival: 0.4 m sunk into Morris's ground slab overlaps it (geometry; FloorLike makes it support)");
            C(!BodyInBox(new Vector3(14.3f, 251.9f, 40.25f), mc, Quaternion.Identity, ms), "arrival: walking on that slab (z 40.2-40.3) is not");
            var tl = new CrossTimeline(); tl.Start(new DateTime(2026, 10, 6, 12, 0, 0), "Morris", "Ahern", true, null);
            tl.ArrivalChecked(true); bool? one = tl.ArrivalClear; tl.ArrivalChecked(true);
            C(one == null && tl.ArrivalClear == true, "arrival: clear only after two clear updates");
            tl.Start(new DateTime(2026, 10, 6, 12, 0, 0), "Morris", "Ahern", true, null); tl.ArrivalChecked(false); tl.ArrivalChecked(true);
            C(tl.ArrivalClear == false, "arrival: one blocked update = blocked");
            tl.ArrivalChecked(true); C(tl.ArrivalClear == true, "arrival: pushed clear (two clear updates in a row after blocked ones) = clear");
            var solids = new[] { (wc, wr, ws, "half wall") };
            C(ArrivalObstacle(solids, new Vector3(12.3f, 1.9f, 39.0f), Vector3.Zero) == "half wall" && ArrivalObstacle(solids, new Vector3(13.0f, 0.3f, 39.8f), Vector3.Zero) == null,
              "arrival: obstacle check over the solids near her");
            C(ArrivalObstacle(solids, new Vector3(13.0f, 0.3f, 39.8f), new Vector3(0f, 2f, 0f)) == "half wall", "arrival: also 0.75 m ahead along her velocity (walking north into the wall)");
            // Z jumps at a border (David): she departs at z 22; the neighbor's floor is a slab 8 m higher, or 7 m lower
            var up = new[] { (new Vector3(128f, 5f, 29.5f), Quaternion.Identity, new Vector3(20f, 10f, 1f), "raised platform") };
            C(ArrivalObstacle(up, new Vector3(128f, 2f, 22.5f), new Vector3(0f, 3f, 0f)) == null, "z jump: arriving 7.5 m under a raised platform (region snaps her up onto it) is clear");
            C(ArrivalObstacle(up, new Vector3(128f, 2f, 29.6f), new Vector3(0f, 3f, 0f)) == null, "z jump: arriving sunk into the platform's top is clear (floor = support)");
            var down = new[] { (new Vector3(128f, 5f, 14.5f), Quaternion.Identity, new Vector3(20f, 10f, 1f), "low floor") };
            C(ArrivalObstacle(down, new Vector3(128f, 2f, 22.9f), new Vector3(0f, 3f, -2f)) == null, "z jump: arriving mid-air 8 m above a lower floor is clear (she falls onto it)");
            C(ArrivalObstacle(solids.Concat(up), new Vector3(12.3f, 1.9f, 39.0f), Vector3.Zero) == "half wall", "z jump: a wall is still an obstruction next to floors");
            C(ArrivalObstacle(new[] { (mc, Quaternion.Identity, ms, "Morris slab") }, new Vector3(14.2f, 253.8f, 39.9f), Vector3.Zero) == null, "arrival: sunk 0.4 m into Morris's ground slab is support, not an obstruction");
            var wallUp = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);   // a 10 x 0.2 m panel stood on edge = wall
            C(!FloorLike(wallUp, new Vector3(10f, 10f, 0.2f)) && FloorLike(Quaternion.Identity, new Vector3(10f, 10f, 0.2f)) && !FloorLike(wr, ws), "arrival: floor = level and >= 1.5 m across both ways; a panel on edge or a thin wall is not");
            C(HDist(new Vector3(10f, 10f, 22f), new Vector3(10.9f, 10.6f, 30f)) <= AutopilotStopSlack(1.0f), "z jump: the leg-end stop check is horizontal (an 8 m step up does not hide an arrival)");
        }
        C(AutopilotStopSlack(1.0f) == 1.3f && AutopilotStopSlack(2f) == 2f, "walk: a stall 1.0-1.3 m from a leg end (the autopilot's stop distance) is arrived, not stuck");
        C(LooksFrozenAfterCrossing(4, 0.0f, 1), "crossing: no move at all through a recovery right after a crossing = frozen");
        C(!LooksFrozenAfterCrossing(4, 0.0f, 0), "crossing: first stuck alone is not frozen (could be an obstacle)");
        C(!LooksFrozenAfterCrossing(4, 0.6f, 1), "crossing: moved during the recovery = not frozen");
        C(!LooksFrozenAfterCrossing(120, 0.0f, 3), "crossing: long after a crossing = ordinary stuck");
        C(CameraIntoNewFrame(new Vector3(12.7f, 1.5f, 41f), hA, hS) == new Vector3(12.7f, 257.5f, 41f), "crossing: camera center moved into the new region's frame (south: y + 256)");
        xl.End(); C(!xl.Active && !xl.Mark("settled", x0.AddSeconds(1)), "timeline: ended = no more marks");

        sb.Insert(0, $"neighbor selftest: {pass} pass, {fail} FAIL\n");
        return sb.ToString().TrimEnd();
    }

    // pure: chat position (region-local to the region that sent it) in the current region's frame
    internal static Vector3 ChatPosInCur(ulong cur, ulong from, Vector3 p) => cur == 0 || from == 0 || cur == from || p == Vector3.Zero ? p : SimGeo.ToCur(cur, from, p);
    // pure: the same speaker + text within 2 s (a line relayed by two regions) = duplicate
    internal static bool ChatDup(Dictionary<string, DateTime> seen, UUID who, string text, DateTime now)
    {
        lock (seen)
        {
            foreach (var k in seen.Where(kv => (now - kv.Value).TotalSeconds > 10).Select(kv => kv.Key).ToList()) seen.Remove(k);
            var key = who + "\n" + text;
            if (seen.TryGetValue(key, out var t) && (now - t).TotalSeconds < 2) return true;
            seen[key] = now; return false;
        }
    }
    static readonly Dictionary<string, DateTime> chatSeen = new();
}
