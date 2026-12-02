// RoamPoiStops.cs (2026-11-30, David, 17:35 Xaara: "why did you choose to stop there?" -> "yes" to stopping only near
// something worth seeing). The 17:35:12 scan kept 65 spots, only 15 of them near a point of interest; the weighted pick
// chose a plain spot at (47.1,147.8) and the look there found "nothing of interest within 15 m".
// Now a stop is ALWAYS near a point of interest (a seat, a sign or board, a named feature or build, or a small gathering
// of people below the crowd limit), the stop remembers which one, the arrival look starts with it, and when no stop near
// one is reachable the search widens (1.5x, then 2x the radius) before roam reports it and stops. Never a blank spot.
// 2026-11-30 evening (David: "is 8m close enough?" -> "sure" to 1.5-4 m): the stop is 1.5-4 m from the object's outside
// (RadiusM from its bounding size when known) so a 1.5 m stop is never inside a big object, and never within 1 m of an avatar.
// 2026-12-01 Xaara: landscaping names are not stop reasons; fully transparent, tiny, buried, or pure sit-target prims
// (the unseen 'Xaara Sky Classroom Cushion' seats) are skipped too.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const string RoamPoiSeat = "seat", RoamPoiSign = "sign", RoamPoiFeature = "feature", RoamPoiGathering = "gathering";
    internal const string RoamRejNoPoi = "no_poi", RoamRejStopAvatar = "stop_avatar";
    internal const float RoamStopPoiMinInterest = 1f, RoamSeatPoiInterest = 1.5f;
    internal const float RoamGatheringRadiusM = 5f;
    internal const int RoamGatheringMin = 2;
    internal static readonly float[] RoamPoiWidenSteps = { 1f, 1.5f, 2f };
    internal const float RoamPoiWidenMaxM = 200f;
    internal const float RoamStopAvatarClearM = 1f;
    internal const int RoamPoiStopBearings = 12;

    /// <summary>Pure (tested): horizontal radius of a prim from its scale, for standing outside it. 0 if unknown or tiny.</summary>
    internal static float RoamPoiRadiusM(Vector3 scale) => 0.5f * MathF.Max(0, MathF.Max(scale.X, scale.Y));
    /// <summary>Pure (tested): 1.5-4 m from the object's outside (from its position when RadiusM is 0).</summary>
    internal static float RoamPoiStopMinM(RoamStopPoi p) => p.RadiusM + RoamPoiNearMinM;
    internal static float RoamPoiStopMaxM(RoamStopPoi p) => p.RadiusM + RoamPoiNearMaxM;
    internal static bool RoamStopTooCloseToAvatar(double x, double y, IReadOnlyList<(double x, double y)> avatars, float clearM = RoamStopAvatarClearM) =>
        avatars != null && avatars.Any(a => D2((x, y), a) < clearM);

    /// <summary>A reason for a stop: global X/Y, absolute Z (NaN = unknown, e.g. a gathering), what it is.</summary>
    internal readonly record struct RoamStopPoi(double X, double Y, float Z, string Name, string Kind, float Interest, UUID Id = default, float RadiusM = 0);

    static readonly string[] RoamSignWords = { "sign", "board", "info", "map", "notice", "poster", "welcome", "kiosk", "guide", "help", "tutorial", "landmark" };

    /// <summary>Pure (tested): what kind of stop reason a named object is (null = none) and how interesting.
    /// Seats count (non-adult, real seats only); signs and boards; other named features (RoamPoiInterest at least 1).</summary>
    internal static (string kind, float interest)? RoamStopPoiOf(string name, Vector3 scale, bool adultSeat)
    {
        var n = (name ?? "").Trim();
        float it = RoamPoiInterest(n, scale);
        if (RoamIsFixtureName(n)) return null;   // 2026-12-02: streetlights, lamps. Vendors were also excluded, then put back the same day (David: don't exclude any vendor).
        if (IsRealSeatName(n) && !adultSeat && !RoamHasWord(n, "ceiling")) return (RoamPoiSeat, MathF.Max(it, RoamSeatPoiInterest));
        if (RoamIsLandscapingName(n)) return null;
        if (it < RoamStopPoiMinInterest) return null;
        if (RoamSignWords.Any(w => RoamHasWord(n, w))) return (RoamPoiSign, it);   // 2026-12-02: a word, so 'Design' is no sign
        return (RoamPoiFeature, it);
    }

    /// <summary>Pure (tested): small gatherings of people (global positions, David and me left out by the caller): at least
    /// RoamGatheringMin within RoamGatheringRadiusM of one of them, and fewer than a crowd (RoamCrowdMin), which roam avoids.</summary>
    internal static List<RoamStopPoi> RoamGatherings(IReadOnlyList<(double x, double y)> others, int min = RoamGatheringMin, float radius = RoamGatheringRadiusM)
    {
        var res = new List<RoamStopPoi>();
        if (others == null || others.Count < min) return res;
        var crowds = RoamCrowds(others);
        foreach (var a in others)
        {
            var near = others.Where(b => D2(a, b) <= radius).ToList();
            if (near.Count < min || near.Count >= RoamCrowdMin) continue;
            var c = (x: near.Average(b => b.x), y: near.Average(b => b.y));
            if (crowds.Any(k => D2((k.X, k.Y), c) < RoamCrowdStopM)) continue;   // part of a crowd: never a reason to go there
            int i = res.FindIndex(k => D2((k.X, k.Y), c) < radius);
            var g = new RoamStopPoi(c.x, c.y, float.NaN, $"{near.Count} people", RoamPoiGathering, 1f + 0.2f * near.Count);
            if (i >= 0) { if (g.Interest > res[i].Interest) res[i] = g; continue; }
            res.Add(g);
        }
        return res;
    }

    /// <summary>Pure (tested): the point of interest a stop at (x, y, support z) is for: 1.5-4 m from its outside
    /// (RoamPoiStopMinM..RoamPoiStopMaxM) and (when its height is known) within a natural gaze from her eyes there.
    /// Most interesting first, then nearest.</summary>
    internal static (RoamStopPoi poi, float dist)? RoamBestStopPoi(IReadOnlyList<RoamStopPoi> pois, double x, double y, float supportZ)
    {
        if (pois == null) return null;
        var eye = new Vector3(0, 0, supportZ + RoamStandAgentZ);   // her agent position, ~0.9 m above the support (RoamLookPitchOk adds the eyes)
        (RoamStopPoi poi, float dist)? best = null;
        foreach (var q in pois)
        {
            float d = D2((x, y), (q.X, q.Y));
            if (d < RoamPoiStopMinM(q) - 0.001f || d > RoamPoiStopMaxM(q) + 0.001f) continue;
            if (!float.IsNaN(q.Z) && !RoamLookPitchOk(eye, new Vector3(d, 0, q.Z), maxDownDeg: RoamStopLookMaxDownDeg)) continue;
            if (best is not { } b || q.Interest > b.poi.Interest + 1e-3f || (MathF.Abs(q.Interest - b.poi.Interest) <= 1e-3f && d < b.dist)) best = (q, d);
        }
        return best;
    }

    /// <summary>Pure (tested): candidate stand points around a point of interest, on the 1.5-4 m (outside) ring, that
    /// still fall inside the roam radius. The 6 m scan grid alone often misses a 2.5 m-wide ring.</summary>
    internal static List<(double x, double y)> RoamPoiStopSamples(RoamStopPoi q, (double x, double y) centre, float radius)
    {
        var res = new List<(double x, double y)>();
        float minD = RoamPoiStopMinM(q), maxD = RoamPoiStopMaxM(q);
        if (maxD < minD - 1e-4f) return res;
        foreach (float t in new[] { 0f, 0.5f, 1f })
        {
            float d = minD + t * (maxD - minD);
            for (int i = 0; i < RoamPoiStopBearings; i++)
            {
                double ang = i * (2 * Math.PI / RoamPoiStopBearings);
                double x = q.X + d * Math.Cos(ang), y = q.Y + d * Math.Sin(ang);
                if (D2((x, y), centre) <= radius + 0.01f) res.Add((x, y));
            }
        }
        return res;
    }
    internal const float RoamStandAgentZ = 0.9f;

    /// <summary>Pure (tested): the first look at a stop: the stop's own point of interest when it can be seen from where she
    /// stands (RoamLookNearMinM-RoamLookNearMaxM, natural gaze; <paramref name="poiLocal"/> in her current region's frame), or for a gathering the
    /// avatar of it nearest to her (3-12 m). Null = let the normal pick choose.</summary>
    internal static RoamPoi? RoamFirstLook(RoamStopPoi? stop, Vector3 poiLocal, Vector3 me, IReadOnlyList<RoamPoi> avatars, ICollection<UUID> recentLooks = null,
        float maxUpDeg = RoamLookMaxUpDeg)
    {
        if (stop is not { } s) return null;
        if (s.Kind == RoamPoiGathering)
        {
            var av = (avatars ?? Array.Empty<RoamPoi>()).Where(a => HDist(a.Pos, poiLocal) <= RoamGatheringRadiusM + 1f && HDist(a.Pos, me) is >= 3f and <= 12f)
                .OrderBy(a => HDist(a.Pos, me)).ToList();
            return av.Count > 0 ? av[0] : null;
        }
        if (s.Id != UUID.Zero && recentLooks != null && recentLooks.Contains(s.Id)) return null;
        float d = HDist(poiLocal, me);
        if (d < RoamLookNearMinM || d > RoamLookNearMaxM || !RoamLookPitchOk(me, poiLocal, maxUpDeg, RoamStopLookMaxDownDeg)) return null;
        return new RoamPoi(s.Id, s.Name, poiLocal, s.Interest, false);
    }

    internal static string RoamPoiWhy(RoamStopPoi p, float dist) => $"{p.Kind} '{p.Name}' {dist:F1} m from the stop";
    /// <summary>Pure (tested): "60 point(s) of interest (feature 52, seat 5, sign 2, gathering 1)".</summary>
    internal static string RoamPoiSummary(IReadOnlyCollection<RoamStopPoi> pois) =>
        $"{pois.Count} point(s) of interest" + (pois.Count == 0 ? "" :
        " (" + string.Join(", ", pois.GroupBy(q => q.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}")) + ")");

    internal const float RoamPoiMinSizeM = 0.3f, RoamPrimBuriedFrac = 0.5f, RoamTextureInvisibleA = 0.05f, RoamSitTargetThinM = 0.08f;

    /// <summary>Pure (tested): a face is invisible when its colour alpha is ~0 or it uses the standard SL transparent texture
    /// (UUID TextureTransparent), even if the colour alpha is 1 (official viewers hide that texture; we used to miss it).</summary>
    internal static bool RoamFaceInvisible(Primitive.TextureEntryFace f) =>
        f != null && (f.RGBA.A <= RoamTextureInvisibleA || f.TextureID == TextureTransparent);

    /// <summary>Pure (tested): every known TextureEntry face is fully transparent (alpha ~0 or the SL transparent texture).
    /// Unknown (no entry yet) is not.</summary>
    internal static bool RoamTexturesFullyTransparent(Primitive.TextureEntry te)
    {
        if (te == null) return false;
        bool any = false;
        if (te.DefaultTexture != null)
        {
            any = true;
            if (!RoamFaceInvisible(te.DefaultTexture)) return false;
        }
        var faces = te.FaceTextures;
        if (faces != null)
        {
            for (int i = 0; i < faces.Length; i++)
            {
                if (faces[i] == null) continue;
                any = true;
                if (!RoamFaceInvisible(faces[i])) return false;
            }
        }
        return any;
    }

    /// <summary>Pure (tested): too small to be a thing a person would walk over to (largest axis under 0.3 m).</summary>
    internal static bool RoamPrimTooSmall(Vector3 scale)
    {
        float mx = MathF.Max(MathF.Abs(scale.X), MathF.Max(MathF.Abs(scale.Y), MathF.Abs(scale.Z)));
        return mx < RoamPoiMinSizeM;
    }

    /// <summary>Pure (tested): most of the prim sits at or below the support surface (terrain or floor), so it is buried.</summary>
    internal static bool RoamPrimMostlyBuried(Vector3 pos, Vector3 scale, float supportZ)
    {
        float hz = MathF.Abs(scale.Z) * 0.5f;
        float bottom = pos.Z - hz, top = pos.Z + hz;
        if (top <= supportZ + 0.02f) return true;
        float height = MathF.Max(1e-4f, top - bottom);
        return supportZ - bottom >= RoamPrimBuriedFrac * height;
    }

    /// <summary>Pure (tested): a prim a person cannot see, or a pure sit-target sliver: fully transparent, tiny, mostly
    /// buried, or a ClickAction.Sit pad thinner than RoamSitTargetThinM. Not a stop reason and not a sit detour.</summary>
    internal static bool RoamPrimUnseen(Vector3 scale, Vector3 pos, float supportZ, Primitive.TextureEntry te, bool clickSit = false)
    {
        if (RoamPrimTooSmall(scale) || RoamPrimMostlyBuried(pos, scale, supportZ) || RoamTexturesFullyTransparent(te)) return true;
        if (clickSit)
        {
            float thin = MathF.Min(MathF.Abs(scale.X), MathF.Min(MathF.Abs(scale.Y), MathF.Abs(scale.Z)));
            if (thin < RoamSitTargetThinM) return true;
        }
        return false;
    }

    /// <summary>Pure (tested): a seat (or its linkset) is visible if any prim is not unseen. Empty / null is not visible.</summary>
    internal static bool RoamSeatPrimsVisible(IEnumerable<(Vector3 scale, Vector3 pos, float supportZ, Primitive.TextureEntry te, bool clickSit)> prims) =>
        prims != null && prims.Any(p => !RoamPrimUnseen(p.scale, p.pos, p.supportZ, p.te, p.clickSit));

    /// <summary>Live: is the object she is sitting on visible? null = cannot tell (no region / no prim yet).</summary>
    internal static bool? SeatObjectVisible(GridClient c)
    {
        try
        {
            var sim = c?.Network?.CurrentSim; if (sim == null || c.Self.SittingOn == 0) return null;
            if (!sim.ObjectsPrimitives.TryGetValue(c.Self.SittingOn, out var seat) || seat == null) return null;
            return RoamSeatPrimsVisible(SeatLinksetVisibility(sim, seat));
        }
        catch { return null; }
    }

    /// <summary>Support height at a region-local point: roam's prim-floor + terrain view when we have one, else the sim terrain, else the point's z.</summary>
    internal static Func<Vector3, float> RoamSupportFn(Simulator sim, IReadOnlyDictionary<ulong, RoamRegionView> views, float avatarZ) =>
        worldPos =>
        {
            try
            {
                if (sim != null && views != null)
                {
                    var g = RoamToGlobal(sim.Handle, worldPos.X, worldPos.Y);
                    var r = RoamRegionAt(views, g.x, g.y, out var loc);
                    if (r != null) return RoamSupportAt(r, loc, avatarZ);
                }
                if (sim != null && sim.TerrainHeightAtPoint((int)MathF.Floor(worldPos.X), (int)MathF.Floor(worldPos.Y), out var th))
                    return th;
            }
            catch { }
            return worldPos.Z;
        };

    /// <summary>Pure (tested): a named object is a stop / look reason only when RoamStopPoiOf accepts it and at least one
    /// linkset prim is visible (not fully transparent, tiny, buried, or a thin sit-target pad).</summary>
    internal static bool RoamObjectIsStopPoi(string name, Vector3 scale, bool adult,
        IEnumerable<(Vector3 scale, Vector3 pos, float supportZ, Primitive.TextureEntry te, bool clickSit)> linkset) =>
        RoamStopPoiOf(name, scale, adult) != null && RoamSeatPrimsVisible(linkset);

    /// <summary>Pure (tested): the look point for a linkset is the upper centre of its visible prims (the sphere on a
    /// pillar, not the root at the base). Fallback when nothing visible.</summary>
    internal readonly record struct RoamLookPrim(Vector3 Pos, Vector3 Scale, bool Visible);
    internal static Vector3 RoamVisibleLookPoint(IReadOnlyList<RoamLookPrim> prims, Vector3 fallback)
    {
        if (prims == null) return fallback;
        bool any = false;
        float x0 = 0, y0 = 0, z0 = 0, x1 = 0, y1 = 0, z1 = 0;
        foreach (var p in prims)
        {
            if (!p.Visible) continue;
            float hx = MathF.Abs(p.Scale.X) * 0.5f, hy = MathF.Abs(p.Scale.Y) * 0.5f, hz = MathF.Abs(p.Scale.Z) * 0.5f;
            float px0 = p.Pos.X - hx, py0 = p.Pos.Y - hy, pz0 = p.Pos.Z - hz;
            float px1 = p.Pos.X + hx, py1 = p.Pos.Y + hy, pz1 = p.Pos.Z + hz;
            if (!any) { x0 = px0; y0 = py0; z0 = pz0; x1 = px1; y1 = py1; z1 = pz1; any = true; }
            else { x0 = MathF.Min(x0, px0); y0 = MathF.Min(y0, py0); z0 = MathF.Min(z0, pz0); x1 = MathF.Max(x1, px1); y1 = MathF.Max(y1, py1); z1 = MathF.Max(z1, pz1); }
        }
        if (!any) return fallback;
        float cx = 0.5f * (x0 + x1), cy = 0.5f * (y0 + y1), midZ = 0.5f * (z0 + z1);
        return new Vector3(cx, cy, 0.5f * (midZ + z1));
    }

    /// <summary>Live: the visible look point of an in-world object (linkset), in the region's frame.</summary>
    internal static Vector3 RoamObjectLookPoint(Simulator sim, UUID id, Vector3 fallback, Func<Vector3, float> supportAt = null)
    {
        try
        {
            if (sim == null || id == UUID.Zero || !sim.ObjectsPrimitives.TryGetValue(FindPrimLocal(sim, id), out var p) || p == null)
                return fallback;
            var vis = SeatLinksetVisibility(sim, p, supportAt);
            var look = vis.Select(v => new RoamLookPrim(v.pos, v.scale, !RoamPrimUnseen(v.scale, v.pos, v.supportZ, v.te, v.clickSit))).ToList();
            return RoamVisibleLookPoint(look, fallback);
        }
        catch { return fallback; }
    }

    static uint FindPrimLocal(Simulator sim, UUID id)
    {
        if (sim?.ObjectsPrimitives == null) return 0;
        foreach (var p in sim.ObjectsPrimitives.Values)
            if (p != null && p.ID == id) return p.LocalID;
        return 0;
    }

    internal static List<(Vector3 scale, Vector3 pos, float supportZ, Primitive.TextureEntry te, bool clickSit)> SeatLinksetVisibility(Simulator sim, Primitive seat, Func<Vector3, float> supportAt = null)
    {
        var res = new List<(Vector3, Vector3, float, Primitive.TextureEntry, bool)>();
        if (sim == null || seat == null) return res;
        Primitive root = seat.ParentID == 0 ? seat : (sim.ObjectsPrimitives.TryGetValue(seat.ParentID, out var r) ? r : seat);
        void Add(Primitive p, Vector3 worldPos)
        {
            float supportZ = worldPos.Z;
            if (supportAt != null)
            {
                try { supportZ = supportAt(worldPos); } catch { }
            }
            else
            {
                try
                {
                    if (sim.TerrainHeightAtPoint((int)MathF.Floor(worldPos.X), (int)MathF.Floor(worldPos.Y), out var th))
                        supportZ = th;
                }
                catch { }
            }
            res.Add((p.Scale, worldPos, supportZ, p.Textures, p.ClickAction == ClickAction.Sit));
        }
        Add(root, root.Position);
        try
        {
            foreach (var c in sim.ObjectsPrimitives.Values)
            {
                if (c == null || c.ParentID != root.LocalID) continue;
                Add(c, root.Position + c.Position * root.Rotation);
            }
        }
        catch { }
        return res;
    }

    // live: every stop reason in the roam area within `radius` of the centre (all region views, neighbors too), minus the
    // objects looked at most recently (no repeat of the last RoamLookRecentN look targets), plus the small gatherings
    static async Task<List<RoamStopPoi>> RoamCollectStopPois(IEnumerable<Simulator> sims, (double x, double y) centre, float radius,
        IReadOnlyList<(double x, double y)> othersG, IReadOnlyDictionary<ulong, RoamRegionView> views = null, float avatarZ = 0)
    {
        var res = new List<RoamStopPoi>();
        HashSet<UUID> recent; lock (roamLookRecent) recent = new HashSet<UUID>(roamLookRecent);
        var found = new List<(Simulator sim, List<Primitive> near)>();
        foreach (var sim in sims)
        {
            if (sim == null) continue;
            try
            {
                found.Add((sim, sim.ObjectsPrimitives.Values.Where(p => p != null && p.ParentID == 0 && p.PrimData.PCode == PCode.Prim
                    && D2(RoamToGlobal(sim.Handle, p.Position.X, p.Position.Y), centre) <= radius + 10f).ToList()));
            }
            catch { }
        }
        // names first, all regions at once (a start plan waits on this; RoamStartWaitMs)
        try { await Task.WhenAll(found.Select(f => EnsureProperties(f.sim, f.near.Where(p => p.Properties == null).Take(150).ToList()))); } catch { }
        foreach (var (sim, near) in found)
        {
            foreach (var p in near)
            {
                try
                {
                    if (recent.Contains(p.ID)) continue;
                    var name = p.Properties?.Name;
                    if (name == null) continue;
                    bool adult = IsRealSeatName(name) && (PoseSeatIsAdult(p.ID.ToString(), name) || PoseAdultSeatName(name));
                    if (RoamStopPoiOf(name, p.Scale, adult) is not { } k) continue;
                    // the whole linkset, with roam's support surface (prim floor + terrain) when the views are in: a
                    // sit-check "not visible" seat must not enter the POI set (10:51 / 10:54 Xaara cushions).
                    var supportAt = RoamSupportFn(sim, views, avatarZ != 0 ? avatarZ : p.Position.Z);
                    if (!RoamSeatPrimsVisible(SeatLinksetVisibility(sim, p, supportAt))) continue;
                    var g = RoamToGlobal(sim.Handle, p.Position.X, p.Position.Y);
                    res.Add(new RoamStopPoi(g.x, g.y, p.Position.Z, name, k.kind, k.interest, p.ID, RoamPoiRadiusM(p.Scale)));
                }
                catch { }
            }
        }
        res.AddRange(RoamGatherings(othersG).Where(q => D2((q.X, q.Y), centre) <= radius + 10f));
        return res;
    }
}
