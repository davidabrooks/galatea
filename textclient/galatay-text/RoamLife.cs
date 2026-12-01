// RoamLife.cs (2026-11-23, David, first live roam in Ahern 17:09-17:20 PT): roam that looks alive.
// - Next stop: a weighted random pick among all walkable spots, not the same top-16 list in a fixed order. Never a spot
//   within 5 m of the last 4 stops, never within 3 m of someone standing there now, and spots near a point of interest
//   (a sign, statue, fountain, vendor, building feature...) are preferred so a stop has a reason.
// - At a stop: look at something there (body turn + head LookAt for part of the pause, sometimes a second target),
//   or now and then glance at a nearby avatar briefly (one 4 s head turn, never tracking). Logged as [roam] look.
// - Sit detours: when a leg passes a free, non-adult seat away from other people with a safe path to it, sometimes
//   (35 %, at most once per 5 min) walk over and sit for 1-5 min, then stand (never in the middle of a seat adjust) and
//   go on roaming. The sit is the plain 'sit' command (AO off, sit guard, pose/hover checks as for any sit) run inside
//   the roam task, so Movers.cs treats it as roam's own step, and roam does not stop on its own sit. Adult seats are
//   skipped; if the seat starts a sexual pose anyway I stand at once.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    // 2026-11-30 #4/#6 (David: "just walking back and forth", then "looping is also not great, it should be more random
    // criss-crossing"): the next stop is a random spot anywhere in the roam area, at least RoamMinLegM away, not within
    // RoamRecentAvoidM of the last RoamRecentStops stops, and not heading back within RoamNoReverseDeg of the way she came.
    internal const int RoamRecentStops = 6;
    internal const float RoamRecentAvoidM = 8f, RoamAvatarClearM = 3f, RoamMinLegM = 12f, RoamNoReverseDeg = 60f;
    // 2026-11-30 evening (David: 8 m is the far end of a visit; 1.5-4 m reads as going to the thing).
    // A stop uses this range from the object's outside (RadiusM, 0 if unknown) so 1.5 m is never inside a big object.
    internal const float RoamPoiNearMinM = 1.5f, RoamPoiNearMaxM = 4f, RoamPoiBonus = 6f;
    internal const double RoamSitChance = 0.35, RoamSitCooldownS = 300;
    internal const int RoamSitMinS = 60, RoamSitMaxS = 300;
    internal const float RoamSeatLegM = 8f, RoamSeatOthersM = 4f, RoamLookAvatarChance = 0.15f;

    static volatile bool roamOwnSit;          // roam itself is sitting her (not an outside stop)
    static DateTime roamLastSitEnd = DateTime.MinValue;
    static readonly HashSet<UUID> roamSeatBad = new();
    static readonly Random roamRnd = new();
    static DateTime roamEjectAt = DateTime.MinValue; static volatile string roamEjectMsg = "";
    static readonly HashSet<(ulong handle, int parcel)> roamNoGo = new();

    // pure (tested): an alert that means this land threw me out / keeps me out
    internal static bool RoamIsEjectAlert(string msg) => !string.IsNullOrEmpty(msg) &&
        (msg.Contains("ejected", StringComparison.OrdinalIgnoreCase) || msg.Contains("banned", StringComparison.OrdinalIgnoreCase)
         || msg.Contains("not allowed to enter", StringComparison.OrdinalIgnoreCase) || msg.Contains("cannot enter", StringComparison.OrdinalIgnoreCase)
         || msg.Contains("can't enter", StringComparison.OrdinalIgnoreCase) || msg.Contains("no entry", StringComparison.OrdinalIgnoreCase));

    internal static void RoamNoteAlert(string msg)
    {
        if (!RoamOn || !RoamIsEjectAlert(msg)) return;
        roamEjectMsg = msg; roamEjectAt = DateTime.Now;
        RoamLog($"land alert while roaming: '{msg}' (re-planning, that parcel becomes no-go)");
    }

    static bool RoamParcelIsNoGo(Simulator sim, float x, float y)
    {
        lock (roamNoGo) if (roamNoGo.Count == 0) return false;
        try
        {
            int ix = Math.Clamp((int)(x / 4), 0, 63), iy = Math.Clamp((int)(y / 4), 0, 63);
            var id = sim.ParcelMap[iy, ix];
            lock (roamNoGo) return id > 0 && roamNoGo.Contains((sim.Handle, id));
        }
        catch { return false; }
    }

    // ---- next stop -----------------------------------------------------------------------------
    internal static string RoamKey(RoamCandidate c) => $"{c.Handle:X}:{c.X:F0},{c.Y:F0}";

    static float D2((double x, double y) a, (double x, double y) b) => (float)Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));

    /// <summary>Pure (tested): index of the next stop, or -1. Never a bad spot, a spot under <paramref name="minLegM"/> away
    /// (#12: the old relaxed passes dropped to 6 m, so 6-7 m legs came back whenever few spots survived) or one within 3 m of
    /// an avatar now. Strict pass: not near any stop already visited this session (<paramref name="visited"/>), not near the
    /// recent stops, and (when <paramref name="cameFrom"/> is known) not heading back within RoamNoReverseDeg of the reverse of
    /// the arrival heading. Then visited stops are allowed again (still not the recent ones), then the recent ones and the
    /// reversal rule are relaxed, only when nothing else is left. Weighted random, only gently by score and distance, so the
    /// legs criss-cross the area instead of shuttling or circling.</summary>
    internal static int RoamChooseNext(IReadOnlyList<RoamCandidate> cands, (double x, double y) me,
        IReadOnlyList<(double x, double y)> recent, IReadOnlyList<(double x, double y)> avatarsNow, ICollection<string> bad, Random r,
        float minLegM = 6f, (double x, double y)? cameFrom = null, IReadOnlyList<(double x, double y)> visited = null,
        IReadOnlyList<RoamAvatarNear> pathAvatars = null, ICollection<(int cand, RoamAvatarNear av, float ahead)> blockedByAvatar = null)
    {
        // RoamAvatarPath.cs: never a leg that walks through someone (any pass, David and followers included)
        var inWay = new (RoamAvatarNear av, float ahead, float side)?[cands.Count];
        if (pathAvatars != null && pathAvatars.Count > 0)
            for (int i = 0; i < cands.Count; i++)
            {
                inWay[i] = RoamAvatarInWay(me, (cands[i].X, cands[i].Y), pathAvatars);
                if (inWay[i] is { } h) blockedByAvatar?.Add((i, h.av, h.ahead));
            }
        for (int pass = 0; pass < 3; pass++)
        {
            var idx = new List<int>(); var w = new List<double>();
            for (int i = 0; i < cands.Count; i++)
            {
                var c = cands[i]; var p = (c.X, c.Y);
                if (bad != null && bad.Contains(RoamKey(c))) continue;
                float d = D2(p, me);
                if (d < MathF.Max(6f, minLegM)) continue;
                if (pass == 0 && visited != null && visited.Any(s => D2(p, s) < RoamRecentAvoidM)) continue;
                if (pass <= 1 && recent != null && recent.Any(s => D2(p, s) < RoamRecentAvoidM)) continue;
                if (pass <= 1 && RoamIsReversal(cameFrom, me, p)) continue;
                if (avatarsNow != null && avatarsNow.Any(a => D2(p, a) < RoamAvatarClearM)) continue;
                if (inWay[i] != null) continue;
                idx.Add(i);
                w.Add(Math.Exp(Math.Clamp(c.Score, -20f, 40f) / 20.0) * (0.5 + Math.Min(d, 30f) / 30.0));
            }
            if (idx.Count == 0) continue;
            double roll = r.NextDouble() * w.Sum();
            for (int k = 0; k < idx.Count; k++) { roll -= w[k]; if (roll <= 0) return idx[k]; }
            return idx[^1];
        }
        return -1;
    }

    /// <summary>Pure (tested): would a leg me -> next head straight back the way she came (within RoamNoReverseDeg of the
    /// reverse of the arrival heading cameFrom -> me)?</summary>
    internal static bool RoamIsReversal((double x, double y)? cameFrom, (double x, double y) me, (double x, double y) next, float deg = RoamNoReverseDeg)
    {
        if (cameFrom is not { } f) return false;
        double ax = me.x - f.x, ay = me.y - f.y, bx = next.x - me.x, by = next.y - me.y;
        double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
        if (la < 1 || lb < 1e-6) return false;
        double cos = (ax * bx + ay * by) / (la * lb);   // -1 = straight back
        return cos < -Math.Cos(deg * Math.PI / 180);
    }

    // ---- points of interest / look-at ----------------------------------------------------------
    internal readonly record struct RoamPoi(UUID Id, string Name, Vector3 Pos, float Interest, bool IsAvatar);

    // 2026-11-30 #4: plain structure and ground cover is never a point of interest ('half wall, darker' and 'Grass' were
    // looked at for 18-31 s, and a big wall drew stops right up against it)
    // ground cover is never interesting, even with a feature word in its name ('WA_floor_flower_style#4')
    static readonly string[] RoamGroundWords = { "floor", "grass", "ground", "terrain", "road", "path", "pavement", "sidewalk",
        "tile", "dirt", "sand", "lawn", "turf", "moss", "carpet", "rug" };
    // plain structure and terrain props: not interesting unless the name also names a feature ('Wall sign' still is)
    static readonly string[] RoamStructureWords = { "wall", "platform", "foundation", "ceiling", "roof", "rock", "stone", "boulder",
        "cliff", "fence", "railing", "step", "stair", "ramp", "beam", "plank", "slab", "curb", "kerb", "cube", "box", "prim",
        "plane", "block", "invisible", "blocker", "collision", "physics" };

    static readonly string[] RoamPoiWords = { "sign", "board", "info", "map", "statue", "sculpture", "fountain", "vendor", "kiosk",
        "poster", "art", "painting", "tree", "plant", "flower", "lamp", "gate", "arch", "tower", "portal", "teleport", "welcome",
        "notice", "display", "screen", "pond", "boat", "column", "pillar", "monument", "bell", "clock", "garden", "bench", "shop",
        "store", "gallery", "landmark", "guide", "help", "tutorial", "light", "waterfall", "bridge", "house", "building" };
    // 2026-12-01 Xaara: meadow / flower prims were scored as features and pulled stops off the path onto the hillside.
    // These stay look-at-able (RoamPoiInterest) but are never a reason to walk over (RoamStopPoiOf).
    static readonly string[] RoamLandscapingWords = { "meadow", "flower", "plant", "tree", "bush", "shrub", "foliage", "hedge",
        "fern", "ivy", "vine", "leaf", "leaves", "petal", "blossom", "weed", "undergrowth", "groundcover" };
    /// <summary>Pure (tested): a landscaping / ground-cover name (meadow, flowers, trees, bushes...), never a stop reason.</summary>
    internal static bool RoamIsLandscapingName(string name)
    {
        var n = (name ?? "").Trim();
        return n.Length > 0 && RoamLandscapingWords.Any(k => RoamHasWord(n, k));
    }

    /// <summary>Pure (tested): how interesting an object is to look at (0 = not). Named features score by keyword,
    /// unnamed / default-named objects only when they are big structures.</summary>
    internal static float RoamPoiInterest(string name, Vector3 scale)
    {
        var n = (name ?? "").Trim();
        float size = MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z));
        if (size < 0.3f) return 0;
        bool generic = n.Length == 0 || n.Equals("Object", StringComparison.OrdinalIgnoreCase) || n.Equals("Primitive", StringComparison.OrdinalIgnoreCase);
        if (!generic && RoamGroundWords.Any(k => RoamHasWord(n, k))) return 0;
        // #14 (17:03:44 and 17:05:40 Bonifacio: 'Ceiling light', 4 m over her head inside a building, eyes rolled up): a
        // fixture on a ceiling is never something to look at, whatever else its name says
        if (!generic && RoamHasWord(n, "ceiling")) return 0;
        bool feature = !generic && RoamPoiWords.Any(k => n.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (!generic && !feature && RoamStructureWords.Any(k => RoamHasWord(n, k))) return 0;
        if (feature) return 2f + MathF.Min(size, 10f) / 10f;
        // a big unnamed or plainly named build is something to glance at, never a reason for a stop (stops need >= 1)
        if (size >= 4f) return generic ? 0.4f : 0.5f;
        return generic ? 0 : 0.3f;
    }

    // a structure word as a word or word start ("half wall", "WA_floor_flower", "Grass"), not inside another word ("stepping stone" matches "step")
    static bool RoamHasWord(string name, string word)
    {
        int i = 0;
        while ((i = name.IndexOf(word, i, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            if (i == 0 || !char.IsLetter(name[i - 1])) return true;
            i += word.Length;
        }
        return false;
    }

    // 2026-11-30 #10 (16:15:25 and 16:15:41: 'Object' at interest 0.4 looked at for 11 s and 7 s, and 15-32 s at other
    // stops): unnamed and plain-named builds (interest under 1) are never look targets, and a look at something only
    // mildly interesting (under 2: no feature word) is short
    internal const float RoamLookMinInterest = 1f, RoamLookFeatureInterest = 2f;
    // 1 m (was 2 m) so a 1.5-4 m stop can still look at what it was for
    internal const float RoamLookNearMinM = 1f, RoamLookNearMaxM = 15f;
    internal const int RoamLookPlainMaxS = 8;
    // #14: a natural gaze: no look target more than 15 degrees above or 30 degrees below her eye line
    internal const float RoamLookMaxUpDeg = 15f, RoamLookMaxDownDeg = 30f;
    // close visits (1.5 m): a bench or low sign sits below the eyes; 55° at 1.5 m reaches ~2.1 m down (a seat on the support).
    // general looks keep 30°. the 15° up limit is unchanged (a tower overhead is still not a reason to stop).
    internal const float RoamStopLookMaxDownDeg = 55f;
    // a pillar with a sphere, looked at from a few metres: 35° up reaches the upper centre without craning at a tower overhead
    internal const float RoamStopLookMaxUpDeg = 35f;

    /// <summary>Pure (tested): slide the look point along the same heading so the pitch stays in a natural gaze band.</summary>
    internal static Vector3 RoamClampLookPitch(Vector3 me, Vector3 target, float maxUpDeg = RoamLookMaxUpDeg, float maxDownDeg = RoamLookMaxDownDeg)
    {
        float h = HDist(me, target), eye = me.Z + LookHeadAboveM, dz = target.Z - eye;
        float deg = MathF.Atan2(dz, MathF.Max(h, 0.01f)) * 180f / MathF.PI;
        if (deg > maxUpDeg) return new Vector3(target.X, target.Y, eye + MathF.Tan((maxUpDeg - 0.05f) * MathF.PI / 180f) * MathF.Max(h, 0.01f));
        if (deg < -maxDownDeg) return new Vector3(target.X, target.Y, eye - MathF.Tan((maxDownDeg - 0.05f) * MathF.PI / 180f) * MathF.Max(h, 0.01f));
        return target;
    }
    /// <summary>Pure (tested): is <paramref name="target"/> within a natural up/down gaze from her eyes (me + LookHeadAboveM)?</summary>
    internal static bool RoamLookPitchOk(Vector3 me, Vector3 target, float maxUpDeg = RoamLookMaxUpDeg, float maxDownDeg = RoamLookMaxDownDeg)
    {
        float h = HDist(me, target), dz = target.Z - (me.Z + LookHeadAboveM);
        float deg = MathF.Atan2(dz, MathF.Max(h, 0.01f)) * 180f / MathF.PI;
        return deg <= maxUpDeg && deg >= -maxDownDeg;
    }
    // #14: a look ends when she is no longer in the region it was picked in (the region frame changed under it) or when the
    // target is out of range (> 20 m) from where she stands now
    internal static bool RoamLookStillValid(ulong pickedIn, ulong nowIn, (double x, double y) target, (double x, double y) me) =>
        pickedIn == nowIn && D2(target, me) <= 20f;
    static readonly List<UUID> roamLookRecent = new();   // the last objects looked at this session (not looked at again soon)
    internal const int RoamLookRecentN = 4;
    /// <summary>Pure (tested): how long to hold a look at <paramref name="t"/> planned for <paramref name="planned"/> s.</summary>
    internal static int RoamLookHoldS(RoamPoi t, int planned) =>
        t.IsAvatar ? Math.Min(planned, 5) : t.Interest < RoamLookFeatureInterest ? Math.Min(planned, RoamLookPlainMaxS) : planned;

    /// <summary>Pure (tested): what to look at from <paramref name="me"/>. Objects 2-15 m away with interest of at least
    /// RoamLookMinInterest, weighted by interest and nearness; with <paramref name="avatarChance"/> a nearby avatar (3-12 m)
    /// instead. Skips the last target.</summary>
    internal static RoamPoi? RoamPickLookTarget(IReadOnlyList<RoamPoi> pois, IReadOnlyList<RoamPoi> avatars, Vector3 me, Random r,
        float avatarChance = RoamLookAvatarChance, UUID skip = default)
    {
        var avs = (avatars ?? Array.Empty<RoamPoi>()).Where(a => a.Id != skip && HDist(a.Pos, me) is >= 3f and <= 12f).ToList();
        if (avs.Count > 0 && r.NextDouble() < avatarChance) return avs[r.Next(avs.Count)];
        var obj = (pois ?? Array.Empty<RoamPoi>()).Where(p => p.Id != skip && p.Interest >= RoamLookMinInterest && HDist(p.Pos, me) is >= RoamLookNearMinM and <= RoamLookNearMaxM
                                                         && RoamLookPitchOk(me, p.Pos)).ToList();
        if (obj.Count == 0) return avs.Count > 0 && r.NextDouble() < 0.5 ? avs[r.Next(avs.Count)] : null;
        var w = obj.Select(p => p.Interest / (1f + HDist(p.Pos, me) / 5f)).ToList();
        double roll = r.NextDouble() * w.Sum();
        for (int i = 0; i < obj.Count; i++) { roll -= w[i]; if (roll <= 0) return obj[i]; }
        return obj[^1];
    }

    /// <summary>Pure (tested): the looks during a pause: (start s, length s). One look for ~35-60 % of the pause, and on
    /// pauses of 30 s or more sometimes a second one later. Never past the end.</summary>
    internal static List<(int at, int len)> RoamLookPlan(int pauseS, Random r)
    {
        var plan = new List<(int, int)>();
        if (pauseS < 6) return plan;
        int a = r.Next(1, 4), len = Math.Max(3, (int)(pauseS * (0.35 + r.NextDouble() * 0.25)));
        len = Math.Min(len, pauseS - a - 1); if (len < 2) return plan;
        plan.Add((a, len));
        int next = a + len + r.Next(3, 8);
        if (pauseS >= 30 && r.NextDouble() < 0.5 && pauseS - next >= 6)
            plan.Add((next, Math.Min(pauseS - next - 1, Math.Max(4, (int)(pauseS * 0.25)))));
        return plan;
    }

    static List<RoamPoi> RoamPoisNear(Simulator sim, Vector3 me, float radius, Func<Vector3, float> supportAt = null)
    {
        var res = new List<RoamPoi>();
        if (sim == null) return res;
        try
        {
            foreach (var p in sim.ObjectsPrimitives.Values)
            {
                if (p == null || p.ParentID != 0 || p.PrimData.PCode != PCode.Prim) continue;
                if (HDist(p.Position, me) > radius) continue;
                var vis = SeatLinksetVisibility(sim, p, supportAt);
                if (!RoamSeatPrimsVisible(vis)) continue;
                float it = RoamPoiInterest(p.Properties?.Name, p.Scale);
                if (it <= 0) continue;
                var lookPrims = vis.Select(v => new RoamLookPrim(v.pos, v.scale, !RoamPrimUnseen(v.scale, v.pos, v.supportZ, v.te, v.clickSit))).ToList();
                res.Add(new RoamPoi(p.ID, p.Properties?.Name ?? "", RoamVisibleLookPoint(lookPrims, p.Position), it, false));
            }
        }
        catch { }
        return res;
    }

    static List<RoamPoi> RoamAvatarPois()
    {
        var res = new List<RoamPoi>();
        try { foreach (var a in Avatars()) if (a.av != null && a.av.ID != client.Self.AgentID && a.dist >= 0) res.Add(new RoamPoi(a.av.ID, a.av.Name, a.pos, 1f, true)); }
        catch { }
        return res;
    }

    // the pause at a stop, with looks (ends early on chat / sit / follow / logout like the old pause)
    static async Task RoamPauseWithLooks(int pause, CancellationToken ct, RoamStopPoi? stopPoi = null, IReadOnlyDictionary<ulong, RoamRegionView> views = null)
    {
        var t0 = DateTime.Now; var plan = RoamLookPlan(pause, roamRnd); int step = 0; UUID last = UUID.Zero;
        (RoamPoi poi, DateTime until, ulong handle, (double x, double y) g)? looking = null; DateTime lastSend = DateTime.MinValue;
        try
        {
        while ((DateTime.Now - t0).TotalSeconds < pause && !ct.IsCancellationRequested)
        {
            if (roamPause == "chat") break;
            if (client.Self.SittingOn != 0 || followId != UUID.Zero || !LoggedIn) break;
            double el = (DateTime.Now - t0).TotalSeconds;
            if (looking == null && step < plan.Count && el >= plan[step].at)
            {
                var (at, len) = plan[step++];
                var me = client.Self.SimPosition;
                var lookSim = client.Network.CurrentSim;
                var supportAt = RoamSupportFn(lookSim, views, me.Z);
                var pois = RoamPoisNear(lookSim, me, 15f, supportAt);
                try { await EnsureProperties(lookSim, lookSim.ObjectsPrimitives.Values.Where(p => p != null && p.ParentID == 0 && HDist(p.Position, me) <= 15f && p.Properties == null).Take(40).ToList()); } catch { }
                pois = RoamPoisNear(lookSim, me, 15f, supportAt);
                lock (roamLookRecent) pois = pois.Where(q => !roamLookRecent.Contains(q.Id)).ToList();
                // RoamPoiStops.cs: the first look is at what the stop was chosen for, when it can be seen from here
                RoamPoi? pick = null;
                if (step == 1 && stopPoi is { } sp && lookSim is { } simL)
                {
                    var spLocal = RoamFromGlobal(simL.Handle, sp.X, sp.Y, float.IsNaN(sp.Z) ? me.Z : sp.Z);
                    if (sp.Id != UUID.Zero) spLocal = RoamObjectLookPoint(simL, sp.Id, spLocal, supportAt);
                    spLocal = RoamClampLookPitch(me, spLocal, RoamStopLookMaxUpDeg, RoamStopLookMaxDownDeg);
                    List<UUID> recentNow; lock (roamLookRecent) recentNow = roamLookRecent.ToList();
                    pick = RoamFirstLook(sp, spLocal, me, RoamAvatarPois(), recentNow, RoamStopLookMaxUpDeg);
                    if (pick == null) RoamLog($"look: the stop's {sp.Kind} '{sp.Name}' is not in view from here ({HDist(spLocal, me):F0} m); picking another");
                }
                bool forStop = pick != null;
                pick ??= RoamPickLookTarget(pois, RoamAvatarPois(), me, roamRnd, skip: last);
                if (pick is { } t)
                {
                    last = t.Id;
                    if (!t.IsAvatar)
                    {
                        var lookPt = RoamClampLookPitch(me, t.Pos, forStop ? RoamStopLookMaxUpDeg : RoamLookMaxUpDeg,
                            forStop ? RoamStopLookMaxDownDeg : RoamLookMaxDownDeg);
                        t = t with { Pos = lookPt };
                        pick = t;
                    }
                    int hold = RoamLookHoldS(t, len);
                    looking = (t, DateTime.Now.AddSeconds(hold), lookSim?.Handle ?? 0, lookSim == null ? (0, 0) : RoamToGlobal(lookSim.Handle, t.Pos.X, t.Pos.Y));
                    if (!t.IsAvatar) lock (roamLookRecent) { roamLookRecent.Add(t.Id); while (roamLookRecent.Count > RoamLookRecentN) roamLookRecent.RemoveAt(0); }
                    if (!t.IsAvatar)
                    {
                        try
                        {
                            // turn in place only: drop any leftover walk / nudge so the body turn cannot step into a follower
                            var mv = client.Self.Movement;
                            WalkApplyFlags(WalkStopFlags(mv.AgentControls, hold: false));
                            mv.TurnToward(new Vector3(t.Pos.X, t.Pos.Y, me.Z));
                        }
                        catch { }
                    }
                    RoamLog($"look: {(t.IsAvatar ? "glance at avatar" : "object")} '{t.Name}' {HDist(t.Pos, me):F0} m away for {hold} s{(forStop ? " (what this stop was for)" : "")} " +
                            $"({(t.IsAvatar ? "brief head turn, no body turn, not tracked" : $"interest {t.Interest:F1}, body turn + head look")}; look {step}/{plan.Count} of a {pause} s pause)");
                    if (t.IsAvatar) HeadTurnTo(t.Id, "roam glance");
                    lastSend = DateTime.Now;
                    if (!t.IsAvatar && looking is { } l0) HeadTurnToGlobal(l0.g.x, l0.g.y, t.Pos.Z, "roam look");
                }
                else RoamLog($"look: nothing of interest within 15 m (look {step}/{plan.Count})");
            }
            if (looking is { } lk)
            {
                var simNow = client.Network.CurrentSim; var pNow = client.Self.SimPosition;
                bool valid = simNow != null && RoamLookStillValid(lk.handle, simNow.Handle, lk.g, RoamToGlobal(simNow.Handle, pNow.X, pNow.Y));
                if (DateTime.Now >= lk.until || !valid)
                {
                    looking = null;
                    if (!lk.poi.IsAvatar) HeadLookClear(valid ? "roam look done" : "roam look ended (region or distance changed)");
                }
                else if (!lk.poi.IsAvatar && (DateTime.Now - lastSend).TotalSeconds >= 2) { HeadTurnToGlobal(lk.g.x, lk.g.y, lk.poi.Pos.Z, "roam look"); lastSend = DateTime.Now; }
            }
            await Task.Delay(Jitter.Of(500), ct);
        }
        }
        finally
        {   // a pause cut short (chat, sit, cancel) never leaves her eyes on the last target
            if (looking is { } lf && !lf.poi.IsAvatar) HeadLookClear("roam look stopped");
        }
    }

    // ---- sit detours ---------------------------------------------------------------------------
    internal readonly record struct RoamSeatSeen(UUID Id, string Name, Vector3 Pos, bool Occupied, bool Adult,
        float NearestOtherAvM, float DistToLegM, bool PathOk, bool InArea, bool Visible = true);

    internal static float RoamDistToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = new Vector2(b.X - a.X, b.Y - a.Y); var ap = new Vector2(p.X - a.X, p.Y - a.Y);
        float l2 = ab.LengthSquared();
        float t = l2 < 1e-6f ? 0 : Math.Clamp(Vector2.Dot(ap, ab) / l2, 0f, 1f);
        return (ap - ab * t).Length();
    }

    /// <summary>Pure (tested): why a seen seat is not a roam sit (null = fine).</summary>
    internal static string RoamSeatSkipReason(RoamSeatSeen s, bool knownBad = false)
    {
        if (!IsRealSeatName(s.Name)) return "not a seat";
        if (!s.Visible) return "not visible";
        if (knownBad) return "refused me before";
        if (s.Adult) return "adult seat";
        if (s.Occupied) return "occupied";
        if (!s.InArea) return "outside the roam area";
        if (s.DistToLegM > RoamSeatLegM) return $"{s.DistToLegM:F0} m off the leg";
        if (s.NearestOtherAvM < RoamSeatOthersM) return $"someone {s.NearestOtherAvM:F1} m from it";
        if (!s.PathOk) return "no safe path";
        return null;
    }

    /// <summary>Pure (tested): sit this time? Only after the cooldown, and then with the given chance.</summary>
    internal static bool RoamSitRoll(double roll, double sinceLastSitS, double chance = RoamSitChance, double cooldownS = RoamSitCooldownS) =>
        sinceLastSitS >= cooldownS && roll < chance;

    internal static int RoamSitDurationS(Random r) => r.Next(RoamSitMinS, RoamSitMaxS + 1);

    /// <summary>Before a leg: maybe detour to a seat near it. True when she sat (and stood again) or the detour walk
    /// moved her, so the caller re-plans from where she is now.</summary>
    // pure (tested): one check of a roam sit, each second while seated. An adult pose is never kept in roam (after a short
    // grace for the seat's own animation to settle); someone standing her, or a logout, ends the sit without a stand.
    internal enum RoamSeated { Stay, LoggedOut, StoodUp, AdultPose }
    internal const double RoamSitAdultGraceS = 4;
    internal const int RoamSeatAdjustWaitMaxTicks = 60;
    internal static RoamSeated RoamSeatedCheck(bool loggedIn, bool sitting, double seatedS, Func<bool> adultPoseRunning) =>
        !loggedIn ? RoamSeated.LoggedOut
        : !sitting ? RoamSeated.StoodUp
        : seatedS > RoamSitAdultGraceS && adultPoseRunning() ? RoamSeated.AdultPose
        : RoamSeated.Stay;

    // waits (one tick at a time, at most maxTicks) while busy() holds; returns the ticks waited
    internal static async Task<int> RoamWaitWhile(Func<bool> busy, Func<Task> tick, int maxTicks)
    {
        int i = 0;
        for (; i < maxTicks && busy(); i++) await tick();
        return i;
    }

    static async Task<bool> RoamMaybeSitDetour(Vector3 legTo, IReadOnlyDictionary<ulong, RoamRegionView> views, CancellationToken ct)
    {
        var sim = client.Network.CurrentSim; if (sim == null) return false;
        var me = client.Self.SimPosition;
        List<Primitive> near;
        try { near = sim.ObjectsPrimitives.Values.Where(p => p != null && p.ParentID == 0 && p.PrimData.PCode == PCode.Prim && RoamDistToSegment(p.Position, me, legTo) <= RoamSeatLegM + 4f).Take(200).ToList(); }
        catch { return false; }
        if (near.Count == 0) return false;
        try { await EnsureProperties(sim, near.Where(p => p.Properties == null).Take(60).ToList()); } catch { }
        var sitters = Sitters(sim);
        var others = Avatars().Where(a => a.av != null && a.av.ID != client.Self.AgentID && a.dist >= 0).Select(a => a.pos).ToList();
        var seen = new List<(RoamSeatSeen s, string why, Primitive p)>();
        foreach (var p in near)
        {
            var name = p.Properties?.Name ?? "";
            if (!IsRealSeatName(name)) continue;
            float nearest = others.Count == 0 ? 999f : others.Min(o => HDist(o, p.Position));
            var g = RoamToGlobal(sim.Handle, p.Position.X, p.Position.Y);
            var reg = RoamRegionAt(views, g.x, g.y, out var loc);
            bool pathOk = reg != null && RoamSeatPathOk(views, me, p.Position, sim.Handle);
            var supportAt = RoamSupportFn(sim, views, me.Z);
            bool visible = RoamSeatPrimsVisible(SeatLinksetVisibility(sim, p, supportAt));
            var s = new RoamSeatSeen(p.ID, name, p.Position, sitters.ContainsKey(p.LocalID), PoseSeatIsAdult(p.ID.ToString(), name) || PoseAdultSeatName(name),
                nearest, RoamDistToSegment(p.Position, me, legTo), pathOk, reg != null && Math.Abs(p.Position.Z - me.Z) < 2.5f, visible);
            bool bad; lock (roamSeatBad) bad = roamSeatBad.Contains(p.ID);
            seen.Add((s, RoamSeatSkipReason(s, bad), p));
        }
        if (seen.Count == 0) return false;
        var ok = seen.Where(x => x.why == null).OrderBy(x => x.s.DistToLegM).ToList();
        double since = (DateTime.Now - roamLastSitEnd).TotalSeconds, roll = roamRnd.NextDouble();
        bool go = ok.Count > 0 && RoamSitRoll(roll, since);
        RoamLog($"sit check: {seen.Count} seat(s) near the leg: " + string.Join("; ", seen.Select(x => $"'{x.s.Name}' {HDist(x.s.Pos, me):F0} m {(x.why ?? "ok")}")) +
                (ok.Count == 0 ? " -> no sit" : go ? $" -> sitting (roll {roll:F2} < {RoamSitChance:F2})"
                    : since < RoamSitCooldownS ? $" -> not now (last roam sit {since:F0} s ago, cooldown {RoamSitCooldownS:F0} s)" : $" -> not this time (roll {roll:F2})"));
        if (!go) return false;

        var (seat, _, prim) = ok[0];
        int stay = RoamSitDurationS(roamRnd);
        var dir = new Vector3(seat.Pos.X - me.X, seat.Pos.Y - me.Y, 0); dir = dir.Length() > 0.01f ? Vector3.Normalize(dir) : Vector3.UnitX;
        var stop = seat.Pos - dir * 1.2f; stop = new Vector3(stop.X, stop.Y, seat.Pos.Z);
        RoamLog($"sit: walking to '{seat.Name}' {seat.Id} at {V(seat.Pos)} to sit for {stay} s");
        if (HDist(me, stop) > 1.5f && await PilotWalkTo(RoamToGlobal(sim.Handle, stop.X, stop.Y), me.Z, 1.5f, $"roam sit '{seat.Name}'", ct, avoidAvatars: true) != PilotResult.Arrived)
        { lock (roamSeatBad) roamSeatBad.Add(seat.Id); RoamLog($"sit: could not reach '{seat.Name}'; skipping it from now on"); return true; }
        if (Sitters(sim).ContainsKey(prim.LocalID)) { RoamLog($"sit: '{seat.Name}' got taken; going on"); return true; }
        roamOwnSit = true;
        bool sat = false;
        try
        {
            var (sok, r) = await TrySitOn(prim);   // the 'sit' command: inside the roam task, so Movers.cs counts it as roam's own step
            if (!sok) { lock (roamSeatBad) roamSeatBad.Add(seat.Id); RoamLog($"sit: '{seat.Name}' did not take me ({r}); going on"); return true; }
            sat = true;
            RoamLog($"sit: seated on '{seat.Name}' for {stay} s");
            var t0 = DateTime.Now;
            while ((DateTime.Now - t0).TotalSeconds < stay)
            {
                await Task.Delay(Jitter.Of(1000), ct);
                bool on = LoggedIn;
                var step = RoamSeatedCheck(on, on && client.Self.SittingOn != 0, (DateTime.Now - t0).TotalSeconds, SexualPoseRunningNow);
                if (step == RoamSeated.LoggedOut) return true;
                if (step == RoamSeated.StoodUp) { RoamLog("sit: I'm standing already (someone or something stood me); going on"); return true; }
                if (step == RoamSeated.AdultPose) { RoamLog("sit: the seat started an adult pose; standing now (never in roam)"); break; }
            }
            await RoamWaitWhile(() => SeatAdjustBusy, () => Task.Delay(Jitter.Of(1000), ct), RoamSeatAdjustWaitMaxTicks);   // never stand in the middle of a seat adjust
            var sr = await Exec("stand");
            await UntilStood(5000, ct);
            RoamLog($"sit: stood up after {(DateTime.Now - t0).TotalSeconds:F0} s ({sr}); roaming on");
            var dv = Avatars().FirstOrDefault(t => t.av?.ID == DavidId && t.dist >= 0 && t.dist <= 20f);
            if (dv.av != null) try { client.Self.Movement.TurnToward(new Vector3(dv.pos.X, dv.pos.Y, client.Self.SimPosition.Z)); } catch { }
            return true;
        }
        catch (OperationCanceledException) { if (sat) RoamLog("sit: roam stopped while I sit; staying seated"); throw; }
        finally { roamOwnSit = false; if (sat) roamLastSitEnd = DateTime.Now; }
    }


    static bool RoamSeatPathOk(IReadOnlyDictionary<ulong, RoamRegionView> views, Vector3 me, Vector3 seat, ulong frame)
    {
        try
        {
            var a = RoamToGlobal(frame, me.X, me.Y); var b = RoamToGlobal(frame, seat.X, seat.Y);
            float len = MathF.Max(0, D2(a, b) - 1.2f);   // up to the stop point before the seat
            (double x, double y) At(float d) { float t = D2(a, b) < 1e-3f ? 1 : d / D2(a, b); return (a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t); }
            var res = RoamPathCheckAlong(len,
                d => { var p = At(d); var r = RoamRegionAt(views, p.x, p.y, out var l); return r == null ? me.Z : RoamSupportAt(r, l, me.Z); },
                d => { var p = At(d); var r = RoamRegionAt(views, p.x, p.y, out var l); return r != null && RoamWaterAt(r, l, me.Z); },
                d => { var p = At(d); return RoamRegionAt(views, p.x, p.y, out _) == null; });
            if (res != RoamPathReject.Ok) return false;
            var stopG = At(len);
            // the seat itself (and the furniture around it) is where she is going: ignore boxes that hold the seat point
            return !RoamWalkHitsObstacle(views, a, stopG, me.Z, o =>
            {
                var r = RoamRegionAt(views, b.x, b.y, out var loc);
                return loc.X >= o.X0 - 0.5f && loc.X <= o.X1 + 0.5f && loc.Y >= o.Y0 - 0.5f && loc.Y <= o.Y1 + 0.5f;
            });
        }
        catch { return false; }
    }
}
