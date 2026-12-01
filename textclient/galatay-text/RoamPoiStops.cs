// RoamPoiStops.cs (2026-11-30, David, 17:35 Xaara: "why did you choose to stop there?" -> "yes" to stopping only near
// something worth seeing). The 17:35:12 scan kept 65 spots, only 15 of them near a point of interest; the weighted pick
// chose a plain spot at (47.1,147.8) and the look there found "nothing of interest within 15 m".
// Now a stop is ALWAYS near a point of interest (a seat, a sign or board, a named feature or build, or a small gathering
// of people below the crowd limit), the stop remembers which one, the arrival look starts with it, and when no stop near
// one is reachable the search widens (1.5x, then 2x the radius) before roam reports it and stops. Never a blank spot.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const string RoamPoiSeat = "seat", RoamPoiSign = "sign", RoamPoiFeature = "feature", RoamPoiGathering = "gathering";
    internal const string RoamRejNoPoi = "no_poi";
    internal const float RoamStopPoiMinInterest = 1f, RoamSeatPoiInterest = 1.5f;
    internal const float RoamGatheringRadiusM = 5f;
    internal const int RoamGatheringMin = 2;
    internal static readonly float[] RoamPoiWidenSteps = { 1f, 1.5f, 2f };
    internal const float RoamPoiWidenMaxM = 200f;

    /// <summary>A reason for a stop: global X/Y, absolute Z (NaN = unknown, e.g. a gathering), what it is.</summary>
    internal readonly record struct RoamStopPoi(double X, double Y, float Z, string Name, string Kind, float Interest, UUID Id = default);

    static readonly string[] RoamSignWords = { "sign", "board", "info", "map", "notice", "poster", "welcome", "kiosk", "guide", "help", "tutorial", "landmark" };

    /// <summary>Pure (tested): what kind of stop reason a named object is (null = none) and how interesting.
    /// Seats count (non-adult, real seats only); signs and boards; other named features (RoamPoiInterest at least 1).</summary>
    internal static (string kind, float interest)? RoamStopPoiOf(string name, Vector3 scale, bool adultSeat)
    {
        var n = (name ?? "").Trim();
        float it = RoamPoiInterest(n, scale);
        if (IsRealSeatName(n) && !adultSeat && !RoamHasWord(n, "ceiling")) return (RoamPoiSeat, MathF.Max(it, RoamSeatPoiInterest));
        if (it < RoamStopPoiMinInterest) return null;
        if (RoamSignWords.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase))) return (RoamPoiSign, it);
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

    /// <summary>Pure (tested): the point of interest a stop at (x, y, support z) is for: RoamPoiNearMinM..RoamPoiNearMaxM away
    /// and (when its height is known) within a natural gaze from her eyes there. Most interesting first, then nearest.</summary>
    internal static (RoamStopPoi poi, float dist)? RoamBestStopPoi(IReadOnlyList<RoamStopPoi> pois, double x, double y, float supportZ)
    {
        if (pois == null) return null;
        var eye = new Vector3(0, 0, supportZ + RoamStandAgentZ);   // her agent position, ~0.9 m above the support (RoamLookPitchOk adds the eyes)
        (RoamStopPoi poi, float dist)? best = null;
        foreach (var q in pois)
        {
            float d = D2((x, y), (q.X, q.Y));
            if (d < RoamPoiNearMinM || d > RoamPoiNearMaxM) continue;
            if (!float.IsNaN(q.Z) && !RoamLookPitchOk(eye, new Vector3(d, 0, q.Z))) continue;
            if (best is not { } b || q.Interest > b.poi.Interest + 1e-3f || (MathF.Abs(q.Interest - b.poi.Interest) <= 1e-3f && d < b.dist)) best = (q, d);
        }
        return best;
    }
    internal const float RoamStandAgentZ = 0.9f;

    /// <summary>Pure (tested): the first look at a stop: the stop's own point of interest when it can be seen from where she
    /// stands (2-15 m, natural gaze; <paramref name="poiLocal"/> in her current region's frame), or for a gathering the
    /// avatar of it nearest to her (3-12 m). Null = let the normal pick choose.</summary>
    internal static RoamPoi? RoamFirstLook(RoamStopPoi? stop, Vector3 poiLocal, Vector3 me, IReadOnlyList<RoamPoi> avatars, ICollection<UUID> recentLooks = null)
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
        if (d < 2f || d > 15f || !RoamLookPitchOk(me, poiLocal)) return null;
        return new RoamPoi(s.Id, s.Name, poiLocal, s.Interest, false);
    }

    internal static string RoamPoiWhy(RoamStopPoi p, float dist) => $"{p.Kind} '{p.Name}' {dist:F1} m from the stop";
    /// <summary>Pure (tested): "60 point(s) of interest (feature 52, seat 5, sign 2, gathering 1)".</summary>
    internal static string RoamPoiSummary(IReadOnlyCollection<RoamStopPoi> pois) =>
        $"{pois.Count} point(s) of interest" + (pois.Count == 0 ? "" :
        " (" + string.Join(", ", pois.GroupBy(q => q.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}")) + ")");

    // live: every stop reason in the roam area within `radius` of the centre (all region views, neighbors too), minus the
    // objects looked at most recently (no repeat of the last RoamLookRecentN look targets), plus the small gatherings
    static async Task<List<RoamStopPoi>> RoamCollectStopPois(IEnumerable<Simulator> sims, (double x, double y) centre, float radius,
        IReadOnlyList<(double x, double y)> othersG)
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
                    var g = RoamToGlobal(sim.Handle, p.Position.X, p.Position.Y);
                    res.Add(new RoamStopPoi(g.x, g.y, p.Position.Z, name, k.kind, k.interest, p.ID));
                }
                catch { }
            }
        }
        res.AddRange(RoamGatherings(othersG).Where(q => D2((q.X, q.Y), centre) <= radius + 10f));
        return res;
    }
}
