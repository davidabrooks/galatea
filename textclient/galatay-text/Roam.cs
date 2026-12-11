// Roam.cs (2026-11-11, David): roaming on non-home sims (Peronaut home wander is unchanged).
// MCP / command: roam on|off|status [radius_m=40]. Picks open walkable targets from terrain, prim
// floors, and optional map tiles of the start region plus directly adjacent connected neighbors
// (same owner or a Linden/public area) within radius_m of the start, in global coordinates.
// Walks with z = the support surface (terrain or the highest prim/floor under the point, at most
// avatar height + 2 m). Arrival is horizontal (walk_to / WalkLeg); z is never required.
// Stairs are walkable (fine ~0.5 m samples near height changes, steps up to ~0.5 m, overall
// rise/fall allowed). Reject only a wall jump > ~0.6 m up, a drop > ~1.0 m, water, or an 8 m
// margin on a void / non-connected / restricted edge. Pause 20-60 s between legs; pause for
// nearby chat within 5 m (not IMs or far chat). Stop on teleport, sit, leash/follow, come here,
// or logout. Walked border crossings continue (wait for the handoff); a failed crossing is stuck.
using System.Globalization;
using System.Net.Http;
using System.Text;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const float RoamDefaultRadiusM = 40f;
    internal const float RoamEdgeMarginM = 8f;
    internal const float RoamStepUpMaxM = 0.6f;
    internal const float RoamDropMaxM = 1.0f;
    internal const float RoamStepTypicalM = 0.5f;
    internal const float RoamSampleCoarseM = 2f;
    internal const float RoamSampleFineM = 0.5f;
    internal const float RoamSupportAboveAvatarM = 2f;
    internal const float RoamChatQuietS = 60f;
    internal const int RoamPauseMinS = 20;
    internal const int RoamPauseMaxS = 60;
    // 2026-11-30 roam issue #3 (Ahern 15:41, walked into 'half wall, darker'): measured clearance from walls and obstacles.
    // A stop keeps RoamStopClearM from any blocking obstacle and from any wall / ledge step in the support surface; a path keeps
    // RoamPathClearM (body centre to obstacle) and its two side lines RoamPathSideM out must not climb a wall or drop a ledge.
    internal const float RoamStopClearM = 1.0f, RoamPathClearM = 0.7f, RoamPathSideM = 0.5f, RoamPathSideSkipM = 1.5f;
    internal const string RoamRejWallClear = "wall_clearance", RoamRejPathSide = "path_side";
    internal const float RoamArriveTolM = 2.0f;   // a leg ends within this horizontal distance of its spot
    // #9/#10/#13: no stop within this of a region border (on either side): the stop 0.1 m past the Morris/Ahern line put her
    // through the hand-over and straight into a stop; void edges keep their own RoamEdgeMarginM
    internal const float RoamBorderStopMarginM = 3f;

    // 2026-11-30 David: "when roaming, avoid large groups of people, there may be events going on" (then: event-sized crowds,
    // about 6 or more within about 15 m; small groups are fine to pass). A crowd = at least RoamCrowdMin avatars (David and
    // she left out by the caller) within RoamCrowdRadiusM of one of them. No stop within RoamCrowdStopM of its centre, and no
    // path that takes her closer than RoamCrowdPathM to it than she already is.
    internal const int RoamCrowdMin = 6;
    internal const float RoamCrowdRadiusM = 15f, RoamCrowdStopM = 20f, RoamCrowdPathM = 12f;
    internal const string RoamRejCrowd = "crowd";
    internal readonly record struct RoamCrowd(double X, double Y, int Count);
    /// <summary>Pure (tested): the crowds among these avatars (global positions).</summary>
    internal static List<RoamCrowd> RoamCrowds(IReadOnlyList<(double x, double y)> avatars, int min = RoamCrowdMin, float radius = RoamCrowdRadiusM)
    {
        var res = new List<RoamCrowd>();
        if (avatars == null || avatars.Count < min) return res;
        foreach (var a in avatars)
        {
            var near = avatars.Where(b => D2(a, b) <= radius).ToList();
            if (near.Count < min) continue;
            var c = (x: near.Average(b => b.x), y: near.Average(b => b.y));
            int i = res.FindIndex(k => D2((k.X, k.Y), c) < radius);
            if (i >= 0) { if (near.Count > res[i].Count) res[i] = new RoamCrowd(c.x, c.y, near.Count); continue; }
            res.Add(new RoamCrowd(c.x, c.y, near.Count));
        }
        return res;
    }
    /// <summary>Pure (tested): would a stop at <paramref name="to"/>, walked to from <paramref name="from"/>, go near a crowd?</summary>
    internal static bool RoamNearCrowd(IReadOnlyList<RoamCrowd> crowds, (double x, double y) from, (double x, double y) to)
    {
        if (crowds == null) return false;
        foreach (var c in crowds)
        {
            if (D2(to, (c.X, c.Y)) < RoamCrowdStopM) return true;
            double dx = to.x - from.x, dy = to.y - from.y, l2 = dx * dx + dy * dy;
            double t = l2 < 1e-6 ? 0 : Math.Clamp(((c.X - from.x) * dx + (c.Y - from.y) * dy) / l2, 0, 1);
            float closest = D2((from.x + dx * t, from.y + dy * t), (c.X, c.Y));
            if (closest < RoamCrowdPathM && closest < D2(from, (c.X, c.Y)) - 0.5f) return true;
        }
        return false;
    }
    internal const string RoamRejBorder = "border";
    internal static bool RoamNearRegionBorder(float lx, float ly, uint sx, uint sy, float margin = RoamBorderStopMarginM) =>
        lx < margin || ly < margin || lx > sx - margin || ly > sy - margin;
    // Governor Linden (mainland / welcome-area owner). 2026-11-23: was ...-7227138161bb (wrong); the Ahern
    // welcome-area parcel owner in the log, and world.secondlife.com/resident/<id>, are ...-722652995cf1.
    internal static readonly UUID RoamGovernorLinden = new("3d6181b0-6a4b-97ef-18d8-722652995cf1");

    internal static CancellationTokenSource roamCts;   // internal: RoamLoopTests drive StopRoamIfOn
    internal static Task roamTask;
    static volatile string roamPause; // null | "chat"
    static DateTime roamQuietSince = DateTime.MinValue, roamStartedAt;
    static float roamRadius = RoamDefaultRadiusM;
    static ulong roamStartHandle;
    static (double x, double y) roamStartGlobal;
    static readonly HashSet<ulong> roamHandles = new();
    static readonly List<string> roamCandidatesLog = new();
    static readonly HashSet<string> roamBad = new(StringComparer.Ordinal);
    static readonly object roamLock = new();
    static readonly HashSet<int> roamParcelsLogged = new();

    internal static bool RoamOn => roamTask != null && !roamTask.IsCompleted;

    internal enum RoamMapCell { Open, Water, Build }
    internal enum RoamPathReject { Ok, Wall, Ledge, Water, Edge, Restricted }
    // X0..Y1 is the axis-aligned footprint (fast reject). 2026-11-30 #13: when Hx >= 0 the real footprint is the box turned
    // by (CosYaw, SinYaw) with half sizes Hx, Hy around the centre: the Ahern welcome area is built at 45 degrees, and the
    // axis-aligned bounds of the upright prims in the Ahern / Morris scene exports covered 2.8 times their real area.
    internal readonly record struct RoamPrim(float X0, float Y0, float X1, float Y1, float Top, float CosYaw = 1, float SinYaw = 0, float Hx = -1, float Hy = -1)
    {
        internal bool Contains(float x, float y) => RoamFootprintDist(X0, Y0, X1, Y1, CosYaw, SinYaw, Hx, Hy, x, y) <= 0;
    }
    internal readonly record struct RoamPathSample(float Dist, float Z, bool Water, bool NearVoidEdge);

    // pure (tested): a prim footprint expressed in another region's frame. Regions sit on an
    // axis-aligned grid, so only the bounds move — yaw and half sizes are unchanged (the rotated
    // footprint's centre is the bounds' centre, see RoamFootprintDist).
    internal static RoamPrim RoamPrimShift(RoamPrim p, Vector3 off) =>
        new(p.X0 + off.X, p.Y0 + off.Y, p.X1 + off.X, p.Y1 + off.Y, p.Top, p.CosYaw, p.SinYaw, p.Hx, p.Hy);

    // ---- coordinates (global metres on the 256 m region grid) ---------------------------------
    internal static (double x, double y) RoamToGlobal(ulong handle, float lx, float ly)
    {
        var o = SimGeo.Origin(handle);
        return (o.x + (double)lx, o.y + (double)ly);
    }
    internal static Vector3 RoamFromGlobal(ulong handle, double gx, double gy, float z = 0)
    {
        var o = SimGeo.Origin(handle);
        return new Vector3((float)(gx - o.x), (float)(gy - o.y), z);
    }

    // pure (tested, 2026-11-30): how far she ended from the picked spot, in GLOBAL metres. The spot is picked in global
    // coordinates; after a border crossing her position is local to the new region (live 15:38:12: "256.2 m from the spot"
    // compared Ahern-frame <33.5,-6.4> with Morris-frame <33.1,249.8>, really 0.4 m apart).
    internal static float RoamArrivalDistM(ulong arrivedHandle, Vector3 arrivedLocal, double spotGx, double spotGy)
    {
        var g = RoamToGlobal(arrivedHandle, arrivedLocal.X, arrivedLocal.Y);
        double dx = g.x - spotGx, dy = g.y - spotGy;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    // ---- region / edge / parcel / owner -------------------------------------------------------
    internal static bool RoamIsLindenOwner(UUID owner) => owner != UUID.Zero && owner == RoamGovernorLinden;

    // region type from the handshake (RegionInfo3.ProductName), e.g. "Mainland / Full Region"
    internal static bool RoamIsMainland(string productName) =>
        !string.IsNullOrEmpty(productName) && productName.Contains("Mainland", StringComparison.OrdinalIgnoreCase);

    internal static bool RoamNeighborAllowed(UUID startOwner, UUID neighborOwner, bool connected, bool adjacent,
        bool startMainland = false, bool neighborMainland = false) =>
        connected && adjacent && (
            (startOwner != UUID.Zero && startOwner == neighborOwner)
            || RoamIsLindenOwner(startOwner)
            || RoamIsLindenOwner(neighborOwner)
            || startMainland || neighborMainland);

    static string RoamOwnerTag(UUID owner, string product) =>
        $"owner {(RoamIsLindenOwner(owner) ? "Governor Linden" : owner == UUID.Zero ? "unknown(zero)" : owner.ToString())}, type '{product}'";

    // 8 m margin applies only on an edge that is void, or a non-connected / restricted neighbor
    internal static bool RoamTooCloseToVoidEdge(float localX, float localY, uint sx, uint sy, float margin,
        bool hasWest, bool hasEast, bool hasSouth, bool hasNorth)
    {
        if (localX < margin && !hasWest) return true;
        if (sx - localX < margin && !hasEast) return true;
        if (localY < margin && !hasSouth) return true;
        if (sy - localY < margin && !hasNorth) return true;
        return false;
    }

    // unknown parcel = allowed (only refuse when we know it is restricted or we are banned)
    // 2026-11-30 17:09 Xaara (David teleported her into 'Xaara Community', access=group): every spot was refused
    // ("rejected parcel=125") though she stood in it. A restricted parcel is allowed when she is standing in it (she was let
    // in) or, for group access, when her active group is the parcel's group. The access list itself is not sent to visitors.
    internal static bool RoamParcelAllowsEntry(bool known, bool accessGroup, bool accessList, bool banned, bool standingInIt = false, bool inGroup = false) =>
        !known || standingInIt || (!banned && ((!accessGroup && !accessList) || (accessGroup && inGroup)));
    static (ulong handle, int localId) roamStartParcel;

    // ---- support surface (terrain vs prim/floor tops) -----------------------------------------
    internal static float RoamSupportZ(float x, float y, float? terrain, float avatarZ, IEnumerable<RoamPrim> prims, float aboveAv = RoamSupportAboveAvatarM)
    {
        float cap = avatarZ + aboveAv;
        float? best = null;
        if (prims != null)
        {
            foreach (var p in prims)
            {
                if (x < p.X0 || x > p.X1 || y < p.Y0 || y > p.Y1) continue;
                if (p.Hx >= 0 && !p.Contains(x, y)) continue;
                if (p.Top > cap) continue;
                if (best == null || p.Top > best.Value) best = p.Top;
            }
        }
        if (terrain is float t && t <= cap)
            best = best == null ? t : MathF.Max(best.Value, t);
        return best ?? terrain ?? avatarZ;
    }

    /// <summary>Pure (tested): is the support at (x, y) a prim floor (a built path, plaza, or floor), not bare terrain?</summary>
    internal static bool RoamSupportIsPrim(float x, float y, float? terrain, float avatarZ, IEnumerable<RoamPrim> prims, float aboveAv = RoamSupportAboveAvatarM)
    {
        float z = RoamSupportZ(x, y, terrain, avatarZ, prims, aboveAv);
        if (prims == null) return false;
        float cap = avatarZ + aboveAv;
        foreach (var p in prims)
        {
            if (x < p.X0 || x > p.X1 || y < p.Y0 || y > p.Y1) continue;
            if (p.Hx >= 0 && !p.Contains(x, y)) continue;
            if (p.Top > cap) continue;
            if (MathF.Abs(p.Top - z) <= 0.02f) return true;
        }
        return false;
    }

    /// <summary>Pure (tested): score adjustment for the surface under a stop: a prim floor is preferred; a steep grade
    /// and a height drop/rise off the start (or path) surface are penalized.</summary>
    internal static float RoamSurfaceScore(float grade, float heightDelta, bool onPrim)
    {
        float s = onPrim ? RoamPrimFloorBonus : 0f;
        s -= RoamGradeScoreScale * Math.Clamp(grade / MathF.Max(1e-4f, RoamMaxStopGrade), 0f, 1f);
        s -= RoamHeightDevScale * MathF.Min(MathF.Abs(heightDelta), 4f);
        return s;
    }

    /// <summary>Pure (tested): how close the straight segment a->b comes to point p, in the XY plane (global metres).</summary>
    internal static float RoamDistToSegment2((double x, double y) p, (double x, double y) a, (double x, double y) b)
    {
        double abx = b.x - a.x, aby = b.y - a.y, apx = p.x - a.x, apy = p.y - a.y;
        double l2 = abx * abx + aby * aby;
        double t = l2 < 1e-12 ? 0 : Math.Clamp((apx * abx + apy * aby) / l2, 0, 1);
        double dx = apx - abx * t, dy = apy - aby * t;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Pure (tested): the straight walk from->to cuts through the point of interest's bounding radius
    /// (plus body clearance). The stop itself sits outside that radius, so a hit means the leg goes through the object.</summary>
    internal static bool RoamPathHitsPoi((double x, double y) from, (double x, double y) to, RoamStopPoi poi, float grow = RoamPathClearM)
    {
        float r = MathF.Max(0, poi.RadiusM) + grow;
        return RoamDistToSegment2((poi.X, poi.Y), from, to) < r - 1e-3f;
    }

    // pure (tested): world floor box of a (possibly rotated) prim: null when it is no floor (under 0.8 m across, or tilted
    // more than ~10 degrees so its top is a slope or a wall). Footprint = the rotated box's axis-aligned bounds.
    internal static RoamPrim? RoamPrimWorldBox(Vector3 pos, Quaternion rot, Vector3 scale)
    {
        var ax = Vector3.UnitX * rot * scale.X * 0.5f; var ay = Vector3.UnitY * rot * scale.Y * 0.5f; var az = Vector3.UnitZ * rot * scale.Z * 0.5f;
        float hx = MathF.Abs(ax.X) + MathF.Abs(ay.X) + MathF.Abs(az.X);
        float hy = MathF.Abs(ax.Y) + MathF.Abs(ay.Y) + MathF.Abs(az.Y);
        float hz = MathF.Abs(ax.Z) + MathF.Abs(ay.Z) + MathF.Abs(az.Z);
        // the face pointing up must be one of the box's faces, nearly level
        float best = 0; float thin = 0; int upAxis = -1;
        var axes = new[] { (ax, scale.X * 0.5f, (scale.Y, scale.Z)), (ay, scale.Y * 0.5f, (scale.X, scale.Z)), (az, scale.Z * 0.5f, (scale.X, scale.Y)) };
        for (int i = 0; i < 3; i++)
        {
            var (v, half, other) = axes[i];
            if (half < 1e-4f) continue;
            float up = MathF.Abs(v.Z) / half;
            if (up > best) { best = up; thin = MathF.Min(other.Item1, other.Item2); upAxis = i; }
        }
        if (best < 0.985f || thin < 0.8f) return null;
        var (c, sn, h1, h2) = RoamUprightFootprint(axes[(upAxis + 1) % 3].Item1, axes[(upAxis + 2) % 3].Item1);
        return new RoamPrim(pos.X - hx, pos.Y - hy, pos.X + hx, pos.Y + hy, pos.Z + hz, c, sn, h1, h2);
    }

    // the turned footprint of an upright box from its two horizontal half axes: (cos, sin) of the first one's heading and
    // the two half sizes measured in the horizontal plane
    static (float cos, float sin, float h1, float h2) RoamUprightFootprint(Vector3 a1, Vector3 a2)
    {
        float l1 = MathF.Sqrt(a1.X * a1.X + a1.Y * a1.Y), l2 = MathF.Sqrt(a2.X * a2.X + a2.Y * a2.Y);
        if (l1 < 1e-5f) return (1, 0, MathF.Abs(a2.X) + 1e-3f, MathF.Abs(a2.Y) + 1e-3f);
        return (a1.X / l1, a1.Y / l1, l1, l2);
    }

    // pure (tested): how far (x, y) is outside a footprint (0 or less = inside); axis-aligned when hx < 0
    internal static float RoamFootprintDist(float x0, float y0, float x1, float y1, float cos, float sin, float hx, float hy, float x, float y)
    {
        float dx, dy;
        if (hx < 0) { dx = MathF.Max(x0 - x, x - x1); dy = MathF.Max(y0 - y, y - y1); }
        else
        {
            float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f, rx = x - cx, ry = y - cy;
            float lx = rx * cos + ry * sin, ly = -rx * sin + ry * cos;
            dx = MathF.Abs(lx) - hx; dy = MathF.Abs(ly) - hy;
        }
        if (dx <= 0 && dy <= 0) return MathF.Max(dx, dy);
        float ox = MathF.Max(0, dx), oy = MathF.Max(0, dy);
        return MathF.Sqrt(ox * ox + oy * oy);
    }

    // ---- path check (stairs ok; walls / long drops / water / void edge are not) --------------
    // Coarse 2 m samples; when the support height changes, refine to ~0.5 m so a staircase
    // reads as many small rises (~0.5 m) instead of one jump.
    internal static List<float> RoamSampleDistances(float length, Func<float, float> zAt,
        float coarse = RoamSampleCoarseM, float fine = RoamSampleFineM, float refineIf = 0.25f)
    {
        length = MathF.Max(0, length);
        var ds = new List<float>();
        for (float d = 0; d < length - 1e-3f; d += coarse)
        {
            ds.Add(d);
            float n = MathF.Min(d + coarse, length);
            if (MathF.Abs(zAt(n) - zAt(d)) >= refineIf)
            {
                for (float e = d + fine; e < n - 1e-3f; e += fine) ds.Add(e);
            }
        }
        ds.Add(length);
        ds.Sort();
        // unique
        var uniq = new List<float>(ds.Count);
        foreach (var d in ds)
            if (uniq.Count == 0 || MathF.Abs(d - uniq[^1]) > 1e-3f) uniq.Add(d);
        return uniq;
    }

    internal static RoamPathReject RoamPathCheck(IReadOnlyList<RoamPathSample> samples, float stepUp = RoamStepUpMaxM, float drop = RoamDropMaxM) =>
        RoamPathCheck(samples, out _, stepUp, drop);

    // as above, plus the index of the sample that tripped the reject (-1 when Ok), so a caller can
    // log where the path failed (come-here path check, 2026-12-11)
    internal static RoamPathReject RoamPathCheck(IReadOnlyList<RoamPathSample> samples, out int badIndex, float stepUp = RoamStepUpMaxM, float drop = RoamDropMaxM)
    {
        badIndex = -1;
        if (samples == null || samples.Count == 0) return RoamPathReject.Ok;
        for (int i = 0; i < samples.Count; i++)
        {
            if (samples[i].NearVoidEdge) { badIndex = i; return RoamPathReject.Edge; }
            if (samples[i].Water) { badIndex = i; return RoamPathReject.Water; }
            if (i == 0) continue;
            float dz = samples[i].Z - samples[i - 1].Z;
            if (dz > stepUp) { badIndex = i; return RoamPathReject.Wall; }
            if (dz < -drop) { badIndex = i; return RoamPathReject.Ledge; }
        }
        return RoamPathReject.Ok;
    }

    internal static RoamPathReject RoamPathCheckAlong(float length, Func<float, float> zAt, Func<float, bool> waterAt, Func<float, bool> edgeAt)
    {
        // 0.5 m everywhere (was 2 m coarse): a 1 m wide wall or ledge between two coarse samples was never seen
        var ds = RoamSampleDistances(length, zAt, coarse: RoamSampleFineM);
        var samples = ds.Select(d => new RoamPathSample(d, zAt(d), waterAt?.Invoke(d) == true, edgeAt?.Invoke(d) == true)).ToList();
        return RoamPathCheck(samples);
    }

    // ---- map pixel heuristic (optional; live fetch is best-effort) ----------------------------
    internal static RoamMapCell RoamClassifyMapPixel(byte r, byte g, byte b)
    {
        if (b > 80 && b >= g + 15 && b >= r + 25 && r < 140) return RoamMapCell.Water;
        int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        if (max - min < 28 && (max < 70 || max > 170) && !(g > r + 15 && g > b)) return RoamMapCell.Build;
        return RoamMapCell.Open;
    }

    // ---- chat pause (nearby local chat only; never IMs or far / unknown-position chat) --------
    internal static bool RoamChatShouldPause(bool im, float dist) =>
        !im && dist >= 0f && dist <= WanderChatPauseRangeM;

    // ---- target scoring: prefer spots a few metres from other avatars, inside the radius -----
    internal static float RoamTargetScore(double gx, double gy, (double x, double y) start, float radius, IReadOnlyList<(double x, double y)> avatars)
    {
        float dx = (float)(gx - start.x), dy = (float)(gy - start.y);
        float fromStart = MathF.Sqrt(dx * dx + dy * dy);
        if (fromStart > radius) return float.NegativeInfinity;
        float best = 0;
        if (avatars != null)
        {
            foreach (var a in avatars)
            {
                float adx = (float)(gx - a.x), ady = (float)(gy - a.y);
                float d = MathF.Sqrt(adx * adx + ady * ady);
                // prefer ~6-20 m from someone; standing on them is bad
                float s = d < 3f ? -20f : d <= 20f ? 20f - MathF.Abs(d - 10f) : MathF.Max(0, 30f - d);
                if (s > best) best = s;
            }
        }
        return best + (radius - fromStart) * 0.02f;
    }

    static volatile string roamLastLog = "";
    static void RoamLog(string m) { roamLastLog = m; Log("roam", m); }

    // ---- the main loop's decisions, pure (tested in RoamLoopTests) -----------------------------------------
    // 2026-11-23: pulled out of RoamCmd / RoamLoop unchanged so the loop's stop, re-plan and give-up rules are testable.
    internal enum RoamStop { None, LoggedOut, SatDown, Follow, Leashed, NoRegion, LeftArea }

    // checked at the top of every loop pass, in this order; a roam-owned sit (RoamLife.cs) is not a stop
    internal static RoamStop RoamStopCheck(bool loggedIn, bool sitting, bool roamOwnSit, bool following, bool leashed, bool hasRegion, bool inArea) =>
        !loggedIn ? RoamStop.LoggedOut
        : sitting && !roamOwnSit ? RoamStop.SatDown
        : following ? RoamStop.Follow
        : leashed ? RoamStop.Leashed
        : !hasRegion ? RoamStop.NoRegion
        : !inArea ? RoamStop.LeftArea
        : RoamStop.None;

    // why `roam on` is refused (null = start). ao/status are read only when that check is reached.
    internal static string RoamStartRefusal(bool loggedIn, bool roamOn, Func<string> status, bool wanderOn, bool inPeronaut,
        bool sitting, bool leashed, Func<(bool active, string why)> ao)
    {
        if (!loggedIn) return "not logged in";
        if (roamOn) return "roam already running (" + status() + ")";
        if (wanderOn) return "wander is running; 'wander stop' first (roam is for non-home sims)";
        if (inPeronaut) return "roam is for sims other than home (Peronaut); use wander there";
        if (sitting) return "refused: sitting; stand first";
        if (leashed) return "refused: leashed; not starting a roam";
        if (!sitting && !ao().active) return "refused: AO not active (" + ao().why + "); not starting a roam";
        return null;
    }

    // the loop's leg bookkeeping: an eject or two failed legs in a row re-plan from where she is (each eject once);
    // a good leg resets both counters; too many re-plans without a good leg, or too many failed legs, stop the roam.
    internal sealed class RoamLegBook
    {
        internal const int ReplanAfterFails = 2, MaxReplans = 4, MaxFails = 12;
        DateTime ejectSeen;
        internal int Fails { get; private set; }
        internal int Replans { get; private set; }
        internal RoamLegBook(DateTime ejectSeenAtStart) => ejectSeen = ejectSeenAtStart;
        internal bool Ejected(DateTime ejectAt) => ejectAt > ejectSeen;
        internal bool ReplanDue(DateTime ejectAt) => Ejected(ejectAt) || Fails == ReplanAfterFails;
        internal void EjectHandled(DateTime ejectAt) => ejectSeen = ejectAt;
        internal bool ReplanLimitHit() => ++Replans > MaxReplans;   // counts this re-plan; true = stop instead
        internal void Replanned() => Fails = 0;
        internal void LegFailed() => Fails++;
        internal bool TooManyFails => Fails > MaxFails;
        internal void LegOk() { Fails = 0; Replans = 0; }
    }

    internal static void StopRoamIfOn(string why)
    {
        if (!RoamOn) return;
        try
        {
            roamCts?.Cancel();
            WalkStopNow("roam stop: " + why);   // #8: AGENT_CONTROL_STOP, not the forward-key cancel
            RoamLog("stopped: " + why);
        }
        catch (Exception ex) { RoamLog("stop error: " + ex.Message); }
    }

    static void RoamNoteChat(bool im, float dist, string name)
    {
        if (!RoamOn) return;
        if (!RoamChatShouldPause(im, dist)) return;
        roamPause = "chat";
        roamQuietSince = DateTime.Now;
        RoamLog($"chat pause: nearby chat from {name} ({dist:F0} m); resume after {RoamChatQuietS:0} s quiet");
    }

    // ---- command / MCP -----------------------------------------------------------------------
    static string RoamStatus()
    {
        if (!RoamOn) return "roam off";
        var sim = client.Network.CurrentSim;
        var me = client.Self.SimPosition;
        var g = sim != null ? RoamToGlobal(sim.Handle, me.X, me.Y) : (0, 0);
        string regions;
        lock (roamLock) regions = roamHandles.Count == 0 ? "-" : string.Join(",", roamHandles.Select(h =>
        {
            var o = SimGeo.Origin(h);
            return $"{o.x / 256},{o.y / 256}";
        }));
        var cand = "";
        lock (roamLock) cand = roamCandidatesLog.Count == 0 ? "no candidates" : string.Join("; ", roamCandidatesLog.Take(12));
        return $"roam on; region={sim?.Name ?? "?"} pos={V(me)} global=({g.x:F1},{g.y:F1}) radius={roamRadius:F0} m pause={(roamPause ?? "none")} " +
               $"area=[{regions}] started {roamStartedAt:HH:mm:ss} PT; candidates: {cand}";
    }

    static async Task<string> RoamCmd(string[] a)
    {
        var act = a.Length > 0 ? a[0].ToLowerInvariant() : "status";
        if (act is "status" or "") return RoamStatus();
        if (act is "off" or "stop") { if (!RoamOn) return "roam was not running"; StopRoamIfOn("command"); return "roam off"; }
        if (act is not ("on" or "start")) return "usage: roam on|off|status [radius_m=40]";
        { var no = RoamStartRefusal(LoggedIn, RoamOn, RoamStatus, WanderOn, InPeronaut, LoggedIn && client.Self.SittingOn != 0,
              leash is { mode: "leash" }, () => { var s = AoStateNow(); return (s.active, s.why); }); if (no != null) return no; }
        { var mr = MoverClaim(MoverKind.Roam, "roam on"); if (mr != null) return mr; }   // Movers.cs: stops a follow / walk / wander sit
        float radius = RoamDefaultRadiusM;
        if (a.Length > 1 && F(a[1], out var r)) radius = Math.Clamp(r, 10f, 200f);
        roamRadius = radius;
        roamCts = new CancellationTokenSource();
        roamPause = null; roamBad.Clear(); lock (roamSeatBad) roamSeatBad.Clear(); lock (roamNoGo) roamNoGo.Clear(); roamOwnSit = false; roamCandidatesLog.Clear(); roamParcelsLogged.Clear();
        roamStartedAt = DateTime.Now;
        var ct = roamCts.Token;
        roamTask = Task.Run(() => { moverSelf.Value = MoverKind.Roam; return RoamLoop(radius, ct); });
        // 17:09 Xaara: the roam stopped at its first plan while the reply said "roam on". Wait for the start plan (a few
        // seconds) and say so when it ended there.
        var started = roamTask;
        await Task.WhenAny(started, Task.Delay(Jitter.Of(RoamStartWaitMs)));
        if (started.IsCompleted) return $"roam NOT running: it stopped at the start: {roamLastLog}";
        return $"roam on, radius {radius:F0} m (watching [roam] lines; 'roam status' / 'roam off')";
    }

    static List<(Simulator sim, bool allowed)> RoamCollectRegions(Simulator start, UUID startOwner)
    {
        var list = new List<(Simulator sim, bool allowed)>();
        if (start == null) return list;
        list.Add((start, true));
        RoamLog($"start region {start.Name}: {RoamOwnerTag(startOwner, start.ProductName)}");
        try
        {
            foreach (var (sim, _) in ViewSims(true))
            {
                if (sim == null || sim.Handle == start.Handle) continue;
                bool adj = SimGeo.Adjacent(start.Handle, sim.Handle, start.SizeX == 0 ? 256u : (uint)start.SizeX, sim.SizeX == 0 ? 256u : (uint)sim.SizeX);
                bool ok = RoamNeighborAllowed(startOwner, sim.SimOwner, sim.Connected, adj,
                    RoamIsMainland(start.ProductName), RoamIsMainland(sim.ProductName));
                RoamLog($"neighbor {sim.Name} ({SimGeo.Dir(start.Handle, sim.Handle)}): {RoamOwnerTag(sim.SimOwner, sim.ProductName)}, " +
                        $"connected={sim.Connected} adjacent={adj} -> {(ok ? "in the roam area" : "left out")}");
                if (ok) list.Add((sim, true));
            }
        }
        catch (Exception ex) { RoamLog("neighbor list: " + ex.Message); }
        return list;
    }

    static List<RoamPrim> RoamPrimsFromSim(Simulator sim, float avatarZ)
    {
        var boxes = new List<RoamPrim>();
        if (sim == null) return boxes;
        try
        {
            var all = sim.ObjectsPrimitives;
            foreach (var p in all.Values)
            {
                if (p == null || p.PrimData.PCode != PCode.Prim) continue;
                if ((p.Flags & PrimFlags.Phantom) != 0) continue;
                // 2026-11-23 Ahern: the plaza floor is a linkset child; roots only gave terrain (~39.4) under feet at ~40.
                Vector3 pos = p.Position; Quaternion rot = p.Rotation;
                if (p.ParentID != 0)
                {
                    if (!all.TryGetValue(p.ParentID, out var root) || root == null || root.ParentID != 0) continue;
                    pos = root.Position + p.Position * root.Rotation; rot = p.Rotation * root.Rotation;
                }
                var box = RoamPrimWorldBox(pos, rot, p.Scale);
                if (box is not { } b) continue; // walls / posts / tilted parts are not floors
                if (b.Top > avatarZ + RoamSupportAboveAvatarM) continue;
                boxes.Add(b);
            }
        }
        catch { }
        return boxes;
    }

    // pure (tested): world axis-aligned bounds of a (possibly rotated) prim
    internal static RoamObstacle RoamPrimBounds(Vector3 pos, Quaternion rot, Vector3 scale)
    {
        var ax = Vector3.UnitX * rot * scale.X * 0.5f; var ay = Vector3.UnitY * rot * scale.Y * 0.5f; var az = Vector3.UnitZ * rot * scale.Z * 0.5f;
        float hx = MathF.Abs(ax.X) + MathF.Abs(ay.X) + MathF.Abs(az.X);
        float hy = MathF.Abs(ax.Y) + MathF.Abs(ay.Y) + MathF.Abs(az.Y);
        float hz = MathF.Abs(ax.Z) + MathF.Abs(ay.Z) + MathF.Abs(az.Z);
        // #13: an upright box (one axis within ~10 degrees of vertical: walls, posts, fences) keeps its turned footprint
        var axes = new[] { (ax, scale.X * 0.5f), (ay, scale.Y * 0.5f), (az, scale.Z * 0.5f) };
        int up = -1; float best = 0;
        for (int i = 0; i < 3; i++) { if (axes[i].Item2 < 1e-4f) continue; float u = MathF.Abs(axes[i].Item1.Z) / axes[i].Item2; if (u > best) { best = u; up = i; } }
        if (best >= 0.985f)
        {
            var (c, s, h1, h2) = RoamUprightFootprint(axes[(up + 1) % 3].Item1, axes[(up + 2) % 3].Item1);
            return new RoamObstacle(pos.X - hx, pos.Y - hy, pos.X + hx, pos.Y + hy, pos.Z - hz, pos.Z + hz, c, s, h1, h2);
        }
        return new RoamObstacle(pos.X - hx, pos.Y - hy, pos.X + hx, pos.Y + hy, pos.Z - hz, pos.Z + hz);
    }

    // #9/#10 (16:12 "walked into a tree", 16:15 "ran into a bush"): Linden plants (PCode Tree / NewTree) were never
    // obstacles, because only PCode.Prim was read. Neither spot had any ordinary prim in the scene exports taken there (the
    // exports leave Linden plants out too), and she ended 2 m up on the bush. Linden grass (PCode.Grass) is phantom and stays
    // out. A Linden plant's position is its base and its scale its whole size; the solid part is narrower than the crown, so
    // the footprint is the middle half of the scale (at least 0.5 m across), from the base to the top.
    internal const float RoamPlantSolidFrac = 0.5f, RoamPlantMinM = 0.5f;
    internal static RoamObstacle? RoamPlantObstacle(PCode code, Vector3 pos, Vector3 scale)
    {
        if (code is not (PCode.Tree or PCode.NewTree)) return null;
        float hx = MathF.Max(RoamPlantMinM, scale.X * RoamPlantSolidFrac) * 0.5f, hy = MathF.Max(RoamPlantMinM, scale.Y * RoamPlantSolidFrac) * 0.5f;
        float h = MathF.Max(0.5f, scale.Z);
        return new RoamObstacle(pos.X - hx, pos.Y - hy, pos.X + hx, pos.Y + hy, pos.Z - h * 0.5f, pos.Z + h);
    }

    // solid prims near her height that are not walkable floors (floors are in RoamPrimsFromSim): walls, posts, fences,
    // furniture, signs, and (#9/#10) Linden trees and bushes. 2026-12-01: visible phantom prims count too (the jail cart
    // was phantom decor, so the path went straight through it). Tiny, buried, or fully transparent prims stay out.
    // Upright boxes keep their turned footprint (#13); anything tilted keeps its axis-aligned bounds.
    static List<RoamObstacle> RoamObstaclesFromSim(Simulator sim, float avatarZ)
    {
        var res = new List<RoamObstacle>();
        if (sim == null) return res;
        try
        {
            var all = sim.ObjectsPrimitives;
            foreach (var p in all.Values)
            {
                if (p == null) continue;
                if (p.ParentID == 0 && RoamPlantObstacle(p.PrimData.PCode, p.Position, p.Scale) is { } plant)
                {
                    if (plant.Top >= avatarZ - 6f && plant.Bottom <= avatarZ + 4f) res.Add(plant);
                    continue;
                }
                if (p.PrimData.PCode != PCode.Prim) continue;
                Vector3 pos = p.Position; Quaternion rot = p.Rotation;
                if (p.ParentID != 0)
                {
                    if (!all.TryGetValue(p.ParentID, out var root) || root == null || root.ParentID != 0) continue;
                    pos = root.Position + p.Position * root.Rotation; rot = p.Rotation * root.Rotation;
                }
                float supportZ = avatarZ;
                try
                {
                    if (sim.TerrainHeightAtPoint((int)MathF.Floor(pos.X), (int)MathF.Floor(pos.Y), out var th))
                        supportZ = th;
                }
                catch { }
                if (RoamPrimUnseen(p.Scale, pos, supportZ, p.Textures, p.ClickAction == ClickAction.Sit)) continue;
                var b = RoamPrimBounds(pos, rot, p.Scale);
                // a thin slab or a step she can walk onto is a floor, not a wall. A 1 m plinth / pillar base / low
                // wall has a level top so it used to be skipped as a floor, and wall_clearance never saw it
                // (10:55:38 Xaara, walked into a wall/corner at Kensington Pillar 2).
                if (RoamPrimWorldBox(pos, rot, p.Scale) is { } && RoamFloorIsWalkableStep(b.Top, b.Bottom, supportZ)) continue;
                if (b.Top < avatarZ - 6f || b.Bottom > avatarZ + 4f) continue;
                if (b.X1 - b.X0 > 64f || b.Y1 - b.Y0 > 64f) continue;   // terrain-like megaprims: the support height covers them
                // 2026-12-02 (David: walk through doors and gates, open closed ones first): a door-like panel is tagged
                if (RoamDoorPanel(p, all, p.Scale)) b = b with { DoorId = p.ID };
                res.Add(b);
            }
        }
        catch { }
        return res;
    }

    static bool RoamParcelOkAt(Simulator sim, Vector3 local)
    {
        try
        {
            if (sim?.Parcels == null || sim.Parcels.IsEmpty) return true;
            // the region's 4 m parcel map first (exact); the parcels' bounding boxes overlap, so they are only the fallback
            var mapped = ParcelUnderMe(sim, local);
            foreach (var p in mapped != null ? new[] { mapped } : sim.Parcels.Values.ToArray())
            {
                if (p == null) continue;
                if (mapped != null || (local.X >= p.AABBMin.X && local.X <= p.AABBMax.X && local.Y >= p.AABBMin.Y && local.Y <= p.AABBMax.Y))
                {
                    var f = DecodeParcelFlags(p.Flags, p.MusicURL, p.Media.MediaURL);
                    bool standing = roamStartParcel == (sim.Handle, p.LocalID);
                    if (!standing && sim == client.Network.CurrentSim) { var under = ParcelUnderMe(sim, client.Self.SimPosition); standing = under != null && under.LocalID == p.LocalID; }
                    bool inGroup = p.GroupID != UUID.Zero && client.Self.ActiveGroup == p.GroupID;
                    bool ok = RoamParcelAllowsEntry(true, f.AccessGroup, f.AccessList, false, standing, inGroup);
                    lock (roamLock)
                    {
                        if (roamParcelsLogged.Add(p.LocalID))
                            RoamLog(ParcelInfoLine(p.Name, p.OwnerID.ToString(), p.Area, p.LocalID, f)
                                 + (!f.AccessRestricted ? "" : ok ? (standing ? " (restricted, but I am in it: allowed)" : " (restricted to my active group: allowed)")
                                                              : " (skip: restricted access and I am not in it)"));
                    }
                    return ok;
                }
            }
        }
        catch { }
        return true; // unknown = do not refuse
    }

    // ---- target selection (pure, tested; 2026-11-23) ------------------------------------------
    // 2026-11-23 17:09 Ahern: roam from <7,8> (SW corner) stopped at once with "no walkable candidates".
    // (1) The path check sampled the start itself, which sat inside the 8 m void-edge margin, so every
    //     path was refused as "Edge". The margin now only refuses a path that goes deeper toward a void
    //     edge than she already stands; walking away from the edge is always fine. Targets still keep 8 m.
    // (2) No neighbor was accepted (area "Ahern" only, though Dore / Morris / Bonifacio were connected):
    //     the Governor Linden UUID was wrong, so mainland never counted as Linden. Fixed, and mainland
    //     regions (ProductName "Mainland ...") also count as public, connected Linden land.
    internal sealed record RoamRegionView(ulong Handle, uint Sx, uint Sy, float Water,
        Func<float, float, float?> Terrain, IReadOnlyList<RoamPrim> Prims, Func<float, float, bool> ParcelOk,
        IReadOnlyList<RoamObstacle> Obstacles = null)
    {
        // support / water per 0.25 m cell (the path checks sample the same ground many times; prims are scanned once)
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<(int x, int y, int az), (float z, bool water)> Memo = new();
    }
    // a solid object she would walk into (region-local axis-aligned bounds)
    // X0..Y1: axis-aligned bounds; Hx >= 0: the real turned footprint (see RoamPrim, #13)
    internal readonly record struct RoamObstacle(float X0, float Y0, float X1, float Y1, float Bottom, float Top, float CosYaw = 1, float SinYaw = 0, float Hx = -1, float Hy = -1, UUID DoorId = default)
    {
        // 2026-12-02 (RoamIndoor.cs): a door or gate panel. Still solid for straight legs; the route planner may pass it after opening it
        internal bool IsDoor => DoorId != UUID.Zero;
        internal float DistTo(float x, float y) => RoamFootprintDist(X0, Y0, X1, Y1, CosYaw, SinYaw, Hx, Hy, x, y);
    }
    internal const float RoamBodyRadiusM = 0.3f, RoamBodyHeightM = 1.8f;

    // pure (tested): where a straight walk a->b first enters the box grown by the body radius (t in 0..1), or null
    internal static float? RoamSegmentEntersBox(Vector2 a, Vector2 b, RoamObstacle o, float grow = RoamBodyRadiusM)
    {
        float x0 = o.X0 - grow, x1 = o.X1 + grow, y0 = o.Y0 - grow, y1 = o.Y1 + grow;
        if (o.Hx >= 0)
        {   // #13: in the box's own frame
            var c = new Vector2((o.X0 + o.X1) * 0.5f, (o.Y0 + o.Y1) * 0.5f);
            Vector2 L(Vector2 p) { var r = p - c; return new Vector2(r.X * o.CosYaw + r.Y * o.SinYaw, -r.X * o.SinYaw + r.Y * o.CosYaw); }
            a = L(a); b = L(b);
            x0 = -o.Hx - grow; x1 = o.Hx + grow; y0 = -o.Hy - grow; y1 = o.Hy + grow;
        }
        float t0 = 0, t1 = 1; var d = b - a;
        bool Clip(float p, float q) { if (MathF.Abs(p) < 1e-9f) return q >= 0; float r = q / p; if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; } else { if (r < t0) return false; if (r < t1) t1 = r; } return true; }
        if (Clip(-d.X, a.X - x0) && Clip(d.X, x1 - a.X) && Clip(-d.Y, a.Y - y0) && Clip(d.Y, y1 - a.Y)) return t0;
        return null;
    }

    // pure (tested): an obstacle blocks a walk when it stands in the body's height band where she would meet it:
    // its top above a step (0.6 m over the ground there) and its bottom below her head. Starting inside one is ignored.
    internal static bool RoamObstacleBlocks(RoamObstacle o, float groundZ) =>
        o.Top > groundZ + RoamStepUpMaxM && o.Bottom < groundZ + RoamBodyHeightM;

    /// <summary>Pure (tested): omit from the obstacle list only a real walkable floor — a thin slab, or a top no higher
    /// than a step above the support. A tall box with a level top (plinth, pillar base, low wall) stays an obstacle.</summary>
    internal static bool RoamFloorIsWalkableStep(float top, float bottom, float supportZ) =>
        top <= supportZ + RoamStepUpMaxM + 0.05f || top - bottom <= RoamStepUpMaxM + 0.05f;

    /// <summary>Pure (tested): the stop is on the approach side of the POI (the object is ahead or beside when she
    /// arrives, not walked past). 10:52:26 Xaara: the stop for 'Kensington Pillar with sphere' was past the pillar.</summary>
    internal static bool RoamStopOnApproachSide((double x, double y) from, (double x, double y) stop, (double x, double y) poi)
    {
        // the half-space of the POI that faces the approach start: a side stop is kept, a stop past the object is not
        double fx = poi.x - from.x, fy = poi.y - from.y;
        double sx = stop.x - poi.x, sy = stop.y - poi.y;
        return sx * fx + sy * fy <= 1e-4;
    }

    internal const float RoamArriveShortM = 0.5f, RoamArrivePressM = 0.5f, RoamArriveBackoffM = 1.5f;

    /// <summary>Pure (tested): arrived short of the spot and standing pressed into a wall / obstacle (10:55:47:
    /// arrived 1.0 m from the Kensington Pillar 2 stop, in a corner). Back off rather than pause there.</summary>
    internal static bool RoamArrivedPressedIntoWall(float distFromSpot, float nearestBlockM) =>
        distFromSpot >= RoamArriveShortM && nearestBlockM < RoamArrivePressM;

    /// <summary>Pure (tested): a point  backM metres back along the original approach (opposite the walk direction),
    /// so a short arrival and an overshoot into a wall both move away from the wall.</summary>
    internal static (double x, double y) RoamBackoffAlongApproach((double x, double y) me, (double x, double y) from, (double x, double y) dest, float backM = RoamArriveBackoffM)
    {
        double dx = dest.x - from.x, dy = dest.y - from.y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3) { dx = dest.x - me.x; dy = dest.y - me.y; len = Math.Sqrt(dx * dx + dy * dy); }
        if (len < 1e-3) return me;
        return (me.x - dx / len * backM, me.y - dy / len * backM);
    }

    internal static float RoamNearestBlockingObstacleM(IReadOnlyDictionary<ulong, RoamRegionView> regions, double gx, double gy, float z, float avatarZ)
    {
        float best = float.PositiveInfinity;
        if (regions == null) return best;
        foreach (var r in regions.Values)
        {
            if (r.Obstacles == null) continue;
            var l = RoamFromGlobal(r.Handle, gx, gy);
            foreach (var o in r.Obstacles)
            {
                if (!RoamObstacleBlocks(o, z) && !RoamObstacleBlocks(o, avatarZ)) continue;
                float d = o.DistTo(l.X, l.Y);
                if (d < best) best = d;
            }
        }
        return best;
    }
    internal readonly record struct RoamCandidate(double X, double Y, float Z, ulong Handle, float Score, string Why, RoamStopPoi? Poi = null, float PoiDistM = 0,
        RoamRoute Route = null)
    {
        // RoamIndoor.cs: the first point she walks toward (a waypoint of the route, else the stop itself)
        internal (double x, double y) FirstAim => Route is { Via.Count: > 0 } r ? r.Via[0] : (X, Y);
    }

    internal const string RoamRejOutside = "outside_area", RoamRejEdge = "edge_margin", RoamRejWater = "water",
        RoamRejMap = "map", RoamRejParcel = "parcel", RoamRejPathWall = "path_wall", RoamRejPathLedge = "path_ledge",
        RoamRejPathWater = "path_water", RoamRejPathEdge = "path_edge", RoamRejPathError = "path_error",
        RoamRejPathObstacle = "path_obstacle", RoamRejPathPoi = "path_poi", RoamRejPoiFar = "poi_far";
    // 2026-12-01 Xaara: prefer prim floors / paths and penalize sloped natural terrain and height drops off the start surface.
    internal const float RoamPrimFloorBonus = 3f, RoamGradeScoreScale = 10f, RoamHeightDevScale = 2.5f, RoamPathGradeScale = 8f;

    internal sealed class RoamRejectCounts
    {
        readonly SortedDictionary<string, int> n = new(StringComparer.Ordinal);
        public int Considered;
        public void Add(string why) => n[why] = Get(why) + 1;
        public int Get(string why) => n.TryGetValue(why, out var c) ? c : 0;
        public int Total => n.Values.Sum();
        public override string ToString() => n.Count == 0 ? "none" : string.Join(" ", n.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    // how far a point is inside the margin of each void (not allowed) edge; 0 = not inside that margin
    internal static (float w, float e, float s, float n) RoamVoidEdgeDepth(float x, float y, uint sx, uint sy, float margin,
        bool hasWest, bool hasEast, bool hasSouth, bool hasNorth) =>
        (hasWest ? 0 : MathF.Max(0, margin - x), hasEast ? 0 : MathF.Max(0, margin - (sx - x)),
         hasSouth ? 0 : MathF.Max(0, margin - y), hasNorth ? 0 : MathF.Max(0, margin - (sy - y)));

    // a path sample is too close to a void edge only when it is deeper in that edge's margin than the start
    internal static bool RoamPathDeeperIntoEdge((float w, float e, float s, float n) sample, (float w, float e, float s, float n) start, float slack = 0.05f) =>
        sample.w > start.w + slack || sample.e > start.e + slack || sample.s > start.s + slack || sample.n > start.n + slack;

    internal static (bool w, bool e, bool s, bool n) RoamAllowedEdges(ulong handle, ICollection<ulong> allowed)
    {
        var o = SimGeo.Origin(handle);
        bool has(int dx, int dy)
        {
            long x = (long)o.x + dx * 256L, y = (long)o.y + dy * 256L;
            if (x < 0 || y < 0) return false;
            return allowed.Contains(SimGeo.Handle((uint)x, (uint)y));
        }
        return (has(-1, 0), has(1, 0), has(0, -1), has(0, 1));
    }

    static RoamRegionView RoamRegionAt(IReadOnlyDictionary<ulong, RoamRegionView> regions, double gx, double gy, out Vector3 local)
    {
        foreach (var r in regions.Values)
        {
            var loc = RoamFromGlobal(r.Handle, gx, gy);
            if (SimGeo.InRegion(loc, r.Sx, r.Sy)) { local = loc; return r; }
        }
        local = default;
        return null;
    }

    // a straight walk between two global points runs into a solid object (walls, posts, fences, furniture...)
    // pure (tested, #7 15:52 Morris hill): terrain height between the 1 m heightfield posts. The planner read the post at
    // (int)x,(int)y, up to 1.4 m away: on a 25 % slope that is ~0.3 m off. (Her z in the log is her body centre, ~0.9 m
    // above the ground she stands on; that part of the "1 m low" is not an error.)
    internal static float? RoamTerrainBilinear(Func<int, int, float?> post, float x, float y, uint sx = 256, uint sy = 256)
    {
        if (x < 0 || y < 0 || x >= sx || y >= sy) return null;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        int x1 = Math.Min(x0 + 1, (int)sx - 1), y1 = Math.Min(y0 + 1, (int)sy - 1);
        float fx = x - x0, fy = y - y0;
        var h00 = post(x0, y0);
        if (h00 is not float a) return null;
        float b = post(x1, y0) ?? a, c = post(x0, y1) ?? a, d = post(x1, y1) ?? a;
        return a * (1 - fx) * (1 - fy) + b * fx * (1 - fy) + c * (1 - fx) * fy + d * fx * fy;
    }

    // #7: the steepest a stop may be (support-surface gradient over RoamStopClearM): ~14 degrees. Standing on a steeper hill
    // she slides and the walk animation keeps playing.
    internal const float RoamMaxStopGrade = 0.25f;
    internal const string RoamRejSteep = "steep";
    // pure (tested): the ground gradient at a stop from support samples RoamStopClearM east/west/north/south
    internal static float RoamStopGrade(IReadOnlyDictionary<ulong, RoamRegionView> regions, double gx, double gy, float z, float avatarZ, float r = RoamStopClearM)
    {
        float S(double dx, double dy) { var rr = RoamRegionAt(regions, gx + dx, gy + dy, out var l); return rr == null ? z : RoamSupportAt(rr, l, avatarZ); }
        float ge = (S(r, 0) - S(-r, 0)) / (2 * r), gn = (S(0, r) - S(0, -r)) / (2 * r);
        return MathF.Sqrt(ge * ge + gn * gn);
    }

    /// <summary>Pure (tested): the steepest support-surface grade along the straight walk, sampled every 2 m.</summary>
    internal static float RoamPathMaxGrade(IReadOnlyDictionary<ulong, RoamRegionView> regions, (double x, double y) a, (double x, double y) b, float avatarZ)
    {
        float len = D2(a, b);
        if (len < 1e-3f) return 0;
        float max = 0;
        int n = Math.Max(1, (int)MathF.Ceiling(len / 2f));
        for (int i = 0; i <= n; i++)
        {
            float t = i / (float)n;
            var p = (a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t);
            var r = RoamRegionAt(regions, p.Item1, p.Item2, out var l);
            if (r == null) continue;
            float z = RoamSupportAt(r, l, avatarZ);
            max = MathF.Max(max, RoamStopGrade(regions, p.Item1, p.Item2, z, avatarZ));
        }
        return max;
    }

    // pure (tested): a stop keeps RoamStopClearM from every blocking obstacle, and the ground on a ring that far out has no
    // wall (step up) or ledge (drop) next to it
    internal static bool RoamStopClear(IReadOnlyDictionary<ulong, RoamRegionView> regions, double gx, double gy, float z, float avatarZ, float clear = RoamStopClearM) =>
        RoamStopClearWhy(regions, gx, gy, z, avatarZ, clear) == null;

    // #13 (measuring the starvation): which part of the clearance test refused a stop: a blocking object within `clear`
    // (RoamRejWallClear) or a wall / ledge step in the ground on the ring around it (RoamRejStepClear); null = clear
    internal const string RoamRejStepClear = "step_clearance";
    internal static string RoamStopClearWhy(IReadOnlyDictionary<ulong, RoamRegionView> regions, double gx, double gy, float z, float avatarZ, float clear = RoamStopClearM)
    {
        foreach (var r in regions.Values)
        {
            if (r.Obstacles == null) continue;
            var l = RoamFromGlobal(r.Handle, gx, gy);
            foreach (var o in r.Obstacles)
            {
                if (o.DistTo(l.X, l.Y) < clear && RoamObstacleBlocks(o, z)) return RoamRejWallClear;
            }
        }
        for (int k = 0; k < 8; k++)
        {
            double a = k * Math.PI / 4;
            double px = gx + Math.Cos(a) * clear, py = gy + Math.Sin(a) * clear;
            var rr = RoamRegionAt(regions, px, py, out var lp);
            if (rr == null) continue;
            float dz = RoamSupportAt(rr, lp, avatarZ) - z;
            if (dz > RoamStepUpMaxM || dz < -RoamDropMaxM) return RoamRejStepClear;
        }
        return null;
    }

    // pure (tested): the lines RoamPathSideM either side of a straight walk climb no wall and drop no ledge (the first
    // RoamPathSideSkipM is skipped: she may be standing next to a wall when she sets off)
    internal static bool RoamPathSidesClear(IReadOnlyDictionary<ulong, RoamRegionView> regions, (double x, double y) a, (double x, double y) b, float avatarZ)
    {
        double dx = b.x - a.x, dy = b.y - a.y; float len = (float)Math.Sqrt(dx * dx + dy * dy);
        if (len <= RoamPathSideSkipM + 0.5f) return true;
        double ux = dx / len, uy = dy / len;
        foreach (int side in new[] { -1, 1 })
        {
            double sx = a.x + ux * RoamPathSideSkipM - uy * side * RoamPathSideM, sy = a.y + uy * RoamPathSideSkipM + ux * side * RoamPathSideM;
            float At(float d)
            {
                var rr = RoamRegionAt(regions, sx + ux * d, sy + uy * d, out var lp);
                if (rr != null) return RoamSupportAt(rr, lp, avatarZ);
                // off the area (a void edge): use the ground on the walk line itself, so the edge is not read as a wall
                var rc = RoamRegionAt(regions, sx + uy * side * RoamPathSideM + ux * d, sy - ux * side * RoamPathSideM + uy * d, out var lc);
                return rc != null ? RoamSupportAt(rc, lc, avatarZ) : avatarZ;
            }
            var res = RoamPathCheckAlong(len - RoamPathSideSkipM, At, null, null);
            if (res is RoamPathReject.Wall or RoamPathReject.Ledge) return false;
            // prim walls / corners beside the path (path_side used to check only support-height jumps)
            double sx0 = a.x + ux * RoamPathSideSkipM - uy * side * RoamPathSideM, sy0 = a.y + uy * RoamPathSideSkipM + ux * side * RoamPathSideM;
            double sx1 = b.x - uy * side * RoamPathSideM, sy1 = b.y + ux * side * RoamPathSideM;
            if (RoamWalkHitsObstacle(regions, (sx0, sy0), (sx1, sy1), avatarZ, grow: RoamPathClearM)) return false;
        }
        return true;
    }

    internal static bool RoamWalkHitsObstacle(IReadOnlyDictionary<ulong, RoamRegionView> regions, (double x, double y) a, (double x, double y) b,
        float avatarZ, Func<RoamObstacle, bool> ignore = null, float grow = RoamBodyRadiusM)
    {
        foreach (var r in regions.Values)
        {
            if (r.Obstacles == null || r.Obstacles.Count == 0) continue;
            var la = RoamFromGlobal(r.Handle, a.x, a.y); var lb = RoamFromGlobal(r.Handle, b.x, b.y);
            var a2 = new Vector2(la.X, la.Y); var b2 = new Vector2(lb.X, lb.Y);
            foreach (var o in r.Obstacles)
            {
                if (ignore != null && ignore(o)) continue;
                var t = RoamSegmentEntersBox(a2, b2, o, grow);
                if (t is not float tt || tt <= 1e-4f) continue;   // starting inside / against it: she is already there
                var hit = a2 + (b2 - a2) * tt;
                float g = RoamSupportAt(r, new Vector3(hit.X, hit.Y, 0), avatarZ);
                if (RoamObstacleBlocks(o, g)) return true;
            }
        }
        return false;
    }

    static (float z, bool water) RoamGroundAt(RoamRegionView r, Vector3 local, float avatarZ)
    {
        var key = ((int)MathF.Floor(local.X * 4), (int)MathF.Floor(local.Y * 4), (int)MathF.Floor(avatarZ * 2));
        if (r.Memo.TryGetValue(key, out var hit)) return hit;
        float? terrain = null;
        try { terrain = r.Terrain?.Invoke(local.X, local.Y); } catch { }
        float z = RoamSupportZ(local.X, local.Y, terrain, avatarZ, r.Prims);
        var v = (z, z <= r.Water + 0.15f && (terrain == null || terrain <= r.Water + 0.15f));
        r.Memo[key] = v;
        return v;
    }
    static float RoamSupportAt(RoamRegionView r, Vector3 local, float avatarZ) => RoamGroundAt(r, local, avatarZ).z;
    static bool RoamWaterAt(RoamRegionView r, Vector3 local, float avatarZ) => RoamGroundAt(r, local, avatarZ).water;

    internal static List<RoamCandidate> RoamSelectTargets(
        (double x, double y) start, float radius, float avatarZ,
        IReadOnlyDictionary<ulong, RoamRegionView> regions,
        IReadOnlyList<(double x, double y)> avatars,
        Func<(double x, double y, ulong handle), RoamMapCell> mapAt,
        RoamRejectCounts rejects, int keep = 16, IReadOnlyList<RoamStopPoi> pois = null, (double x, double y)? from = null,
        IReadOnlyList<RoamCrowd> crowds = null)
    {
        // start = the centre of the roam area (the grid and the radius); from = where the walk starts (default: the centre).
        // 2026-11-30 #6: planned again from every stop, so spots out of sight of the first corner open up as she moves.
        rejects ??= new RoamRejectCounts();
        var scored = new List<RoamCandidate>();
        var allowed = regions.Keys.ToList();
        var centre = start;
        start = from ?? centre;
        var startRegion = RoamRegionAt(regions, start.x, start.y, out var startLocal);
        var startDepth = (0f, 0f, 0f, 0f);
        if (startRegion != null)
        {
            var se = RoamAllowedEdges(startRegion.Handle, allowed);
            startDepth = RoamVoidEdgeDepth(startLocal.X, startLocal.Y, startRegion.Sx, startRegion.Sy, RoamEdgeMarginM, se.w, se.e, se.s, se.n);
        }
        const float step = 6f;
        var samples = new List<(double gx, double gy)>();
        for (float ox = -radius; ox <= radius; ox += step)
        for (float oy = -radius; oy <= radius; oy += step)
        {
            if (MathF.Sqrt(ox * ox + oy * oy) > radius) continue;
            samples.Add((centre.x + ox, centre.y + oy));
        }
        // 1.5-4 m rings around each point of interest: the 6 m grid often misses a 2.5 m-wide ring
        if (pois != null)
            foreach (var q in pois)
                samples.AddRange(RoamPoiStopSamples(q, centre, radius));
        var seen = new HashSet<(int, int)>();
        RoamNavGrid navGrid = null; int routeBudget = RoamRouteBudget;
        foreach (var (gx, gy) in samples)
        {
            int kx = (int)Math.Round(gx * 4), ky = (int)Math.Round(gy * 4);
            if (!seen.Add((kx, ky))) continue;
            float dist = D2(start, (gx, gy));
            if (dist < RoamMinLegM) continue;   // #12: a stop closer than the minimum leg is never walked to
            rejects.Considered++;
            var region = RoamRegionAt(regions, gx, gy, out var local);
            if (region == null) { rejects.Add(RoamRejOutside); continue; }
            var edges = RoamAllowedEdges(region.Handle, allowed);
            if (RoamTooCloseToVoidEdge(local.X, local.Y, region.Sx, region.Sy, RoamEdgeMarginM, edges.w, edges.e, edges.s, edges.n))
            { rejects.Add(RoamRejEdge); continue; }
            float z = RoamSupportAt(region, local, avatarZ);
            if (RoamWaterAt(region, local, avatarZ)) { rejects.Add(RoamRejWater); continue; }
            if (mapAt != null && mapAt((gx, gy, region.Handle)) is RoamMapCell.Water or RoamMapCell.Build) { rejects.Add(RoamRejMap); continue; }
            bool parcelOk = true;
            try { parcelOk = region.ParcelOk?.Invoke(local.X, local.Y) ?? true; } catch { }
            if (!parcelOk) { rejects.Add(RoamRejParcel); continue; }
            if (RoamNearRegionBorder(local.X, local.Y, region.Sx, region.Sy)) { rejects.Add(RoamRejBorder); continue; }
            if (RoamNearCrowd(crowds, start, (gx, gy))) { rejects.Add(RoamRejCrowd); continue; }
            if (RoamStopClearWhy(regions, gx, gy, z, avatarZ) is string clearWhy
                && !(clearWhy == RoamRejWallClear && pois != null && RoamStopClearWhy(regions, gx, gy, z, avatarZ, RoamIndoorStopClearM) == null
                     && RoamIsIndoors(regions, gx, gy, z)))   // RoamIndoor.cs: shops and libraries are tighter
            { rejects.Add(clearWhy); continue; }
            if (RoamStopGrade(regions, gx, gy, z, avatarZ) > RoamMaxStopGrade) { rejects.Add(RoamRejSteep); continue; }
            // RoamPoiStops.cs: with a list of points of interest (the live roam always passes one) a stop must be near one;
            // null (geometry tests) = no POI rule
            var why = pois == null ? null : RoamBestStopPoi(pois, gx, gy, z);
            if (pois != null && why == null) { rejects.Add(RoamRejNoPoi); continue; }
            if (RoamStopTooCloseToAvatar(gx, gy, avatars)) { rejects.Add(RoamRejStopAvatar); continue; }
            if (why is { } wa && !RoamStopOnApproachSide(start, (gx, gy), (wa.poi.X, wa.poi.Y))) { rejects.Add(RoamRejPoiFar); continue; }
            // RoamIndoor.cs (09:49 Xaara: the stop for a vendor was outside the shop, the vendor behind its wall): she must see it
            if (why is { } wv && wv.poi.Kind != RoamPoiGathering
                && !RoamLineOfSight(regions, (gx, gy), z + RoamStandAgentZ + LookHeadAboveM, (wv.poi.X, wv.poi.Y), float.IsNaN(wv.poi.Z) ? z + 1f : wv.poi.Z, out _))
            { rejects.Add(RoamRejPoiHidden); continue; }

            float pathLen = dist;
            (double x, double y) At(float d)
            {
                float t = pathLen < 1e-3f ? 1 : d / pathLen;
                return (start.x + (gx - start.x) * t, start.y + (gy - start.y) * t);
            }
            RoamPathReject path;
            try
            {
                path = RoamPathCheckAlong(pathLen,
                    d => { var p = At(d); var r = RoamRegionAt(regions, p.x, p.y, out var l); return r == null ? z : RoamSupportAt(r, l, avatarZ); },
                    d => { var p = At(d); var r = RoamRegionAt(regions, p.x, p.y, out var l); return r != null && RoamWaterAt(r, l, avatarZ); },
                    d =>
                    {
                        var p = At(d);
                        var r = RoamRegionAt(regions, p.x, p.y, out var l);
                        if (r == null) return true; // off the allowed area
                        var e = RoamAllowedEdges(r.Handle, allowed);
                        var depth = RoamVoidEdgeDepth(l.X, l.Y, r.Sx, r.Sy, RoamEdgeMarginM, e.w, e.e, e.s, e.n);
                        var from = startRegion != null && r.Handle == startRegion.Handle ? startDepth : (0f, 0f, 0f, 0f);
                        return RoamPathDeeperIntoEdge(depth, from);
                    });
            }
            catch { path = RoamPathReject.Restricted; rejects.Add(RoamRejPathError); continue; }
            string straightWhy = null;
            if (path == RoamPathReject.Ok && RoamWalkHitsObstacle(regions, start, (gx, gy), avatarZ, grow: RoamPathClearM)) straightWhy = RoamRejPathObstacle;
            else if (path == RoamPathReject.Ok && !RoamPathSidesClear(regions, start, (gx, gy), avatarZ)) straightWhy = RoamRejPathSide;
            else if (path == RoamPathReject.Wall) straightWhy = RoamRejPathWall;
            RoamRoute route = null;
            if (straightWhy != null)
            {
                // RoamIndoor.cs (David 2026-12-02: go through doors and gates): a way round with waypoints, through openings
                if (why != null && routeBudget > 0)
                {
                    routeBudget--;
                    navGrid ??= new RoamNavGrid(regions, start, MathF.Min(radius + RoamRouteMarginM, RoamRouteMaxHalfM), avatarZ);
                    route = RoamPlanRoute(navGrid, start, (gx, gy));
                    if (route != null && (!RoamRouteLengthOk(route.LengthM, dist) || route.Via.Count == 0)) route = null;
                    if (route != null && why is { } wr && RoamPathHitsPoi(route.Via[^1], (gx, gy), wr.poi)) route = null;
                }
                if (route == null) { rejects.Add(straightWhy); continue; }
                path = RoamPathReject.Ok;
            }
            if (path != RoamPathReject.Ok)
            {
                rejects.Add(path switch
                {
                    RoamPathReject.Wall => RoamRejPathWall,
                    RoamPathReject.Ledge => RoamRejPathLedge,
                    RoamPathReject.Water => RoamRejPathWater,
                    RoamPathReject.Edge => RoamRejPathEdge,
                    _ => RoamRejPathError,
                });
                continue;
            }
            if (route == null && why is { } wp && RoamPathHitsPoi(start, (gx, gy), wp.poi)) { rejects.Add(RoamRejPathPoi); continue; }
            float score = RoamTargetScore(gx, gy, centre, radius, avatars);
            if (why is { } w) score += RoamPoiBonus + w.poi.Interest;
            float? terr = null;
            try { terr = region.Terrain?.Invoke(local.X, local.Y); } catch { }
            bool onPrim = RoamSupportIsPrim(local.X, local.Y, terr, avatarZ, region.Prims);
            float startZ = z;
            if (startRegion != null) startZ = RoamSupportAt(startRegion, startLocal, avatarZ);
            float grade = RoamStopGrade(regions, gx, gy, z, avatarZ);
            float pathGrade = route == null ? RoamPathMaxGrade(regions, start, (gx, gy), avatarZ) : 0f;
            score += RoamSurfaceScore(grade, z - startZ, onPrim);
            score -= RoamPathGradeScale * Math.Clamp(pathGrade / MathF.Max(1e-4f, RoamMaxStopGrade), 0f, 1f);
            scored.Add(new RoamCandidate(gx, gy, z, region.Handle, score, $"score={score:F1} z={z:F2}{(why != null ? " poi" : "")}{(onPrim ? " floor" : "")}" +
                $"{(route != null ? $" route {route.Via.Count} waypoint(s){(route.Doors.Count > 0 ? $", {route.Doors.Count} door(s)/gate(s)" : "")}, {route.LengthM:F0} m" : "")}", why?.poi, why?.dist ?? 0, route));
        }
        return scored.OrderByDescending(c => c.Score).ThenBy(c => c.X).ThenBy(c => c.Y).Take(keep).ToList();
    }

    static Dictionary<ulong, RoamRegionView> RoamViews(Dictionary<ulong, (Simulator sim, List<RoamPrim> prims, float water, uint sx, uint sy)> regions, float avatarZ)
    {
        var views = new Dictionary<ulong, RoamRegionView>();
        foreach (var (h, inf) in regions)
        {
            var sim = inf.sim;
            views[h] = new RoamRegionView(h, inf.sx, inf.sy, inf.water,
                (x, y) => sim == null ? null : RoamTerrainBilinear((ix, iy) => sim.TerrainHeightAtPoint(ix, iy, out var th) ? th : null, x, y, inf.sx, inf.sy),
                inf.prims,
                (x, y) => sim == null || (RoamParcelOkAt(sim, new Vector3(x, y, 0)) && !RoamParcelIsNoGo(sim, x, y)),
                RoamObstaclesFromSim(sim, avatarZ));
        }
        return views;
    }

    internal const int RoamStartWaitMs = 6000;
    static async Task RoamLoop(float radius, CancellationToken ct)
    {
        var startSim = client.Network.CurrentSim;
        if (startSim == null) { RoamLog("no current region; not starting"); return; }
        try { var up = ParcelUnderMe(startSim, client.Self.SimPosition); roamStartParcel = (startSim.Handle, up?.LocalID ?? -1); } catch { roamStartParcel = (startSim.Handle, -1); }
        roamStartHandle = startSim.Handle;
        var me0 = client.Self.SimPosition;
        roamStartGlobal = RoamToGlobal(startSim.Handle, me0.X, me0.Y);
        var startOwner = startSim.SimOwner;
        var collected = RoamCollectRegions(startSim, startOwner);
        lock (roamLock)
        {
            roamHandles.Clear();
            foreach (var (sim, ok) in collected) if (ok) roamHandles.Add(sim.Handle);
        }
        RoamLog($"start in {startSim.Name} at {V(me0)} global ({roamStartGlobal.x:F1},{roamStartGlobal.y:F1}), radius {radius:F0} m; " +
             $"area {string.Join(", ", collected.Where(c => c.allowed).Select(c => c.sim.Name))}");

        // best-effort combined map tiles
        try { await RoamFetchMapTiles(collected.Where(c => c.allowed).Select(c => c.sim), ct); }
        catch (Exception ex) { RoamLog("map tiles: " + ex.Message + " (continuing with terrain + prims)"); }

        var regions = new Dictionary<ulong, (Simulator sim, List<RoamPrim> prims, float water, uint sx, uint sy)>();
        foreach (var (sim, ok) in collected)
        {
            if (!ok || sim == null) continue;
            uint sx = sim.SizeX == 0 ? 256u : (uint)sim.SizeX, sy = sim.SizeY == 0 ? 256u : (uint)sim.SizeY;
            regions[sim.Handle] = (sim, RoamPrimsFromSim(sim, me0.Z), sim.WaterHeight, sx, sy);
        }

        var avatars = new List<(double x, double y)>();
        var othersG = new List<(double x, double y)>();
        try
        {
            foreach (var a in Avatars())
            {
                if (a.av == null || a.av.ID == client.Self.AgentID) continue;
                var sim = client.Network.CurrentSim;
                var g = RoamToGlobal(sim.Handle, a.pos.X, a.pos.Y); // Avatars() positions are in current-region frame (neighbors already offset)
                avatars.Add(g);
                if (a.av.ID != DavidId) othersG.Add(g);
            }
        }
        catch { }

        var rejects = new RoamRejectCounts();
        var views = RoamViews(regions, me0.Z);
        // RoamPoiStops.cs: every stop is near a point of interest, collected again before every plan (all regions of the area)
        var areaSims = collected.Where(c => c.allowed && c.sim != null).Select(c => c.sim).ToList();
        var stopPois = new List<RoamStopPoi>();
        float planRadius = radius;
        var lastOthers = othersG;
        var crowds = new List<RoamCrowd>();
        void NoteCrowds(List<(double x, double y)> others)
        {
            var was = crowds.Count;
            lastOthers = others;
            crowds = RoamCrowds(others);
            if (crowds.Count > 0 || was > 0)
                RoamLog($"crowds (>= {RoamCrowdMin} avatars within {RoamCrowdRadiusM:F0} m, David left out): " +
                        (crowds.Count == 0 ? "none now" : string.Join("; ", crowds.Select(c => $"{c.Count} around global ({c.X:F0},{c.Y:F0})"))));
        }
        List<RoamCandidate> Plan((double x, double y) center, float az, string why, (double x, double y)? from, bool verbose, bool logEmpty)
        {
            var rj = new RoamRejectCounts();
            var cs = RoamSelectTargets(center, planRadius, az, views, avatars, null, rj, keep: 200, pois: stopPois, from: from, crowds: crowds);
            lock (roamLock)
            {
                roamCandidatesLog.Clear();
                foreach (var c in cs)
                {
                    var loc = RoamFromGlobal(c.Handle, c.X, c.Y, c.Z);
                    var o = SimGeo.Origin(c.Handle);
                    roamCandidatesLog.Add($"({loc.X:F1},{loc.Y:F1},{c.Z:F2}) grid {o.x / 256},{o.y / 256} {c.Why}{(c.Poi is { } q ? $" '{q.Name}' ({q.Kind}, {c.PoiDistM:F1} m)" : "")}");
                }
            }
            var scan = $"radius {planRadius:F0} m, scanned {rj.Considered} grid spots, kept {cs.Count} (every one near a point of interest); rejected {rj}; " +
                       $"area {string.Join(", ", collected.Select(c => c.sim.Name))}; {RoamPoiSummary(stopPois)}";
            if (cs.Count == 0) { if (logEmpty) RoamLog($"no walkable stop near a point of interest ({why}) ({scan})"); return cs; }
            RoamLog($"candidate scan ({why}): " + scan);
            if (!verbose) return cs;
            RoamLog("candidates: " + string.Join(" | ", roamCandidatesLog.Take(16)) + (roamCandidatesLog.Count > 16 ? $" | ... {roamCandidatesLog.Count - 16} more" : ""));
            return cs;
        }
        // never a blank spot: no stop near a point of interest within the radius -> widen (1.5x, 2x); still none -> empty
        async Task<List<RoamCandidate>> PlanNearPoi(float az, string why, (double x, double y)? from = null, bool verbose = true)
        {
            float baseR = planRadius;
            for (int i = 0; i < RoamPoiWidenSteps.Length; i++)
            {
                float r = MathF.Min(radius * RoamPoiWidenSteps[i], RoamPoiWidenMaxM);
                if (r < baseR - 0.01f) continue;   // already widened this session: start there
                planRadius = r;
                stopPois = await RoamCollectStopPois(areaSims, roamStartGlobal, r, lastOthers, views, az);
                bool last = i == RoamPoiWidenSteps.Length - 1 || r >= RoamPoiWidenMaxM;
                var cs = Plan(roamStartGlobal, az, r > radius + 0.01f ? $"{why}, widened to {r:F0} m" : why, from, verbose, logEmpty: last || verbose);
                if (cs.Count > 0)
                {
                    if (r > baseR + 0.01f) RoamLog($"no stop near a point of interest within {baseR:F0} m ({why}); widened the search to {r:F0} m");
                    return cs;
                }
                if (r >= RoamPoiWidenMaxM) break;
            }
            planRadius = baseR;
            return new List<RoamCandidate>();
        }
        NoteCrowds(othersG);
        var cands = await PlanNearPoi(me0.Z, "start");
        if (cands.Count == 0)
        {
            RoamLog($"no stop near a point of interest within {MathF.Min(radius * RoamPoiWidenSteps[^1], RoamPoiWidenMaxM):F0} m of the start " +
                    $"({RoamPoiSummary(stopPois)}); stopping instead of walking to a blank spot");
            return;
        }
        var book = new RoamLegBook(roamEjectAt);
        Vector3 lastStop = me0; ulong lastStopHandle = startSim.Handle;

        int legs = 0, avatarWaits = 0, blockedLegs = 0;
        var blockedBad = new HashSet<string>();   // spots skipped only because people blocked them (freed again later)
        var recent = new List<(double x, double y)> { roamStartGlobal };
        var visited = new List<(double x, double y)> { roamStartGlobal };   // #12: every stop of this session, not only the last 6
        (double x, double y)? cameFrom = null;   // where the last good leg started: the next leg must not head straight back
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool loggedIn = LoggedIn;
                var cur = loggedIn ? client.Network.CurrentSim : null;
                bool inArea; lock (roamLock) inArea = cur != null && roamHandles.Contains(cur.Handle);
                switch (RoamStopCheck(loggedIn, loggedIn && client.Self.SittingOn != 0, roamOwnSit, followId != UUID.Zero,
                            leash is { mode: "leash" }, cur != null, inArea))
                {
                    case RoamStop.LoggedOut: RoamLog("logged out; stopping"); return;
                    case RoamStop.SatDown: RoamLog("sat down; stopping"); return;
                    case RoamStop.Follow: RoamLog("follow started; stopping"); return;
                    case RoamStop.Leashed: RoamLog("leashed; stopping"); return;
                    case RoamStop.NoRegion: RoamLog("no region; stopping"); return;
                    case RoamStop.LeftArea: RoamLog($"left the roam area ({cur.Name}); stopping (teleport or unexpected region)"); return;
                }

                if (roamPause == "chat")
                {
                    var quiet = (DateTime.Now - roamQuietSince).TotalSeconds;
                    if (quiet >= RoamChatQuietS) { roamPause = null; RoamLog($"resume after {quiet:F0} s quiet"); }
                    else { await Task.Delay(Jitter.Of(1000), ct); continue; }
                }

                var meNow = client.Self.SimPosition;
                var meG = RoamToGlobal(cur.Handle, meNow.X, meNow.Y);

                // 17:20:41 Peacock Park live: "You have been ejected from this land." moved her 25 m and 11 m down; roam kept
                // walking back toward the ejecting parcel (3 legs x 90 s timeouts). Now: that parcel is no-go for this roam
                // and the spots are planned again from where she is. Two failed legs in a row also re-plan from here.
                if (book.ReplanDue(roamEjectAt))
                {
                    string why;
                    if (book.Ejected(roamEjectAt))
                    {
                        book.EjectHandled(roamEjectAt);
                        var lsim = client.Network.Simulators.ToArray().FirstOrDefault(x => x.Handle == lastStopHandle);
                        var par = lsim != null ? ParcelUnderMe(lsim, lastStop) : null;
                        if (lsim != null && par != null) lock (roamNoGo) roamNoGo.Add((lsim.Handle, par.LocalID));
                        why = $"ejected ('{roamEjectMsg}') from parcel '{par?.Name ?? "?"}' (local {par?.LocalID.ToString() ?? "?"}), no-go for this roam";
                    }
                    else why = "two failed legs in a row";
                    if (book.ReplanLimitHit()) { RoamLog($"{why}; re-planned {RoamLegBook.MaxReplans} times without a good leg; stopping"); return; }
                    RoamLog($"{why}; re-planning from {V(meNow)}");
                    cands = await PlanNearPoi(meNow.Z, "re-plan", meG);
                    if (cands.Count == 0) { RoamLog($"re-plan: no reachable stop near a point of interest ({RoamPoiSummary(stopPois)}); stopping"); return; }
                    roamBad.Clear(); book.Replanned();
                }
                var avNow = new List<(double x, double y)>();
                var othersNow = new List<(double x, double y)>();
                try
                {
                    foreach (var a in Avatars())
                        if (a.av != null && a.av.ID != client.Self.AgentID && a.dist >= 0)
                        {
                            var ag = RoamToGlobal(cur.Handle, a.pos.X, a.pos.Y);
                            avNow.Add(ag);
                            if (a.av.ID != DavidId) othersNow.Add(ag);
                        }
                }
                catch { }
                NoteCrowds(othersNow);
                // #6: every leg is planned from where she stands now (straight, obstacle- and slope-checked from HERE), over the
                // whole roam area around the start; if nothing is reachable from here, the last list is used
                if (legs > 0)
                {
                    // #9/#11: the objects around her NOW (objects of a neighbor region arrive as she nears it; the start
                    // snapshot had none of them, so a leg into the next region was checked against an empty region)
                    try
                    {
                        foreach (var h in regions.Keys.ToList())
                        {
                            var r0 = regions[h];
                            regions[h] = (r0.sim, RoamPrimsFromSim(r0.sim, meNow.Z), r0.water, r0.sx, r0.sy);
                        }
                        views = RoamViews(regions, meNow.Z);
                    }
                    catch (Exception ex) { RoamLog("object refresh error (using the last view): " + ex.GetBaseException().Message); }
                    var fresh = await PlanNearPoi(meNow.Z, $"from stop {legs}", meG, verbose: false);
                    if (fresh.Count > 0) cands = fresh;
                }
                // the viewer aims at the ground + pelvis-to-foot (llagent.cpp L2204-2218): measure her height above the support
                // she stands on here (standing still between legs) and aim each leg at that height above its spot
                {
                    var regMe = RoamRegionAt(views, meG.x, meG.y, out var locMe);
                    if (regMe != null) PilotNoteStandOff(meNow.Z, RoamSupportAt(regMe, locMe, meNow.Z));
                }
                // RoamAvatarPath.cs: everyone at my level, David and followers included, for the path check
                var pathAvs = RoamAvatarsForPath();
                var blockedBy = new List<(int cand, RoamAvatarNear av, float ahead)>();
                var sideSteps = new Dictionary<int, (double x, double y)>();
                var viewsNow = views; float zNow = meNow.Z;
                int pi = RoamChooseNext(cands, meG, recent.TakeLast(RoamRecentStops).ToList(), avNow, roamBad, roamRnd, RoamMinLegM, cameFrom, visited, pathAvs, blockedBy,
                    sideSteps, (a, b) => !RoamWalkHitsObstacle(viewsNow, a, b, zNow, grow: RoamBodyRadiusM));
                if (blockedBy.Count > 0)
                {
                    var nearest = blockedBy.OrderBy(b => b.ahead).First();
                    RoamLog($"avatar in the way: skipped {blockedBy.Count} leg(s) that would walk through someone (nearest '{nearest.av.Name}' {nearest.ahead:F1} m ahead on one); " +
                            (pi >= 0 ? "picked a leg clear of them" : "no clear leg"));
                }
                if (pi < 0 && blockedBy.Count > 0)
                {
                    // 2026-12-02 (David: never turn roam off because people are in the way): keep waiting and planning again. The wait
                    // ends the moment one of them moves or leaves; else it stretches a little each time (4..20 s x server pace, jittered).
                    avatarWaits++;
                    var before = blockedBy.Select(b => b.av).DistinctBy(a => a.Name).ToList(); var wt0 = DateTime.Now;
                    int waitMs = Jitter.Of((int)(RoamAvatarBackoffS(avatarWaits) * 1000));
                    RoamLog($"waiting for the people in my way to move (up to {waitMs / 1000.0:F0} s; wait {avatarWaits}; roam stays on)");
                    bool moved = await SimPace.Until(() => RoamAvatarsMoved(before, RoamAvatarsForPath()), waitMs, ct);
                    RoamLog(moved ? $"someone in my way moved after {(DateTime.Now - wt0).TotalSeconds:F1} s: planning again" : $"nobody moved in {(DateTime.Now - wt0).TotalSeconds:F1} s: planning again");
                    if (avatarWaits % 3 == 0) { foreach (var k in blockedBad) roamBad.Remove(k); blockedBad.Clear(); }   // spots people blocked earlier may be free now
                    continue;
                }
                if (pi >= 0) avatarWaits = 0;
                if (pi < 0)
                {
                    int near = cands.Count(c => D2((c.X, c.Y), meG) < RoamMinLegM);
                    RoamLog($"no usable stop: {cands.Count} candidate(s), {near} closer than the {RoamMinLegM:F0} m minimum leg, the rest marked bad or taken; stopping");
                    return;
                }
                if (sideSteps.TryGetValue(pi, out var sideWp))
                {
                    var c0 = cands[pi]; var r0 = c0.Route;
                    var via = new List<(double x, double y)> { sideWp }; if (r0 != null) via.AddRange(r0.Via);
                    var blocker = RoamAvatarInWay(meG, c0.FirstAim, pathAvs);
                    cands[pi] = c0 with { Route = new RoamRoute(via, r0?.Doors ?? Array.Empty<RoamDoorCross>(), (r0?.LengthM ?? D2(meG, (c0.X, c0.Y))) + 1f) };
                    RoamLog($"side step: '{blocker?.av.Name ?? "someone"}' is {blocker?.ahead ?? 0:F1} m in front on this leg; starting it {D2(meG, sideWp):F1} m to the side to walk around them");
                }
                var pick = cands[pi];
                var key = RoamKey(pick);
                float supportZ = pick.Z;
                float avatarZ = meNow.Z;
                var reg = RoamRegionAt(views, pick.X, pick.Y, out var locOn);
                if (reg != null) supportZ = RoamSupportAt(reg, locOn, avatarZ);
                float targetZ = PilotTargetZ(supportZ, PilotStandOff, PilotStandOffDefaultM);
                var destLocal = RoamFromGlobal(cur.Handle, pick.X, pick.Y, supportZ);

                // RoamLife.cs: sometimes sit on a free seat near this leg first, then plan again from there
                try { if (await RoamMaybeSitDetour(destLocal, views, ct)) continue; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { RoamLog("sit check error: " + ex.GetBaseException().Message); }

                await OutfitSettledBeforeWalk("roam leg", ct);   // OutfitSettle.cs
                legs++;
                var legFrom = RoamToGlobal(cur.Handle, meNow.X, meNow.Y);
                RoamLog($"walk to {V(destLocal)} (leg {legs}, support z {supportZ:F2}, aim z {targetZ:F2} = support + {targetZ - supportZ:F2} measured, {HDist(meNow, destLocal):F0} m{(pick.Poi is { } why0 ? $", for the {RoamPoiWhy(why0, pick.PoiDistM)}" : "")}" +
                        $"{(pick.Handle != cur.Handle ? $", in {reg?.Handle.ToString("X") ?? "?"} (neighbor region)" : "")})");
                bool ok = false;
                try
                {
                    // #8-#12: one target per leg, walked by the ported viewer autopilot (ClientPilot.cs) with her own movement
                    // controls, full speed to the slow zone, across any region border in the same loop; a stall of 1.5 s
                    // stops it (STOP) and re-plans (spot marked bad) instead of shuffling on a hill. 2 m arrival: open spots.
                    var res = pick.Route is { } route
                        ? await RoamWalkRoute(route, (pick.X, pick.Y), targetZ, views, avatarZ, legs, ct)
                        : await PilotWalkTo((pick.X, pick.Y), targetZ, RoamArriveTolM, $"roam leg {legs}", ct, avoidAvatars: true);
                    if (res is PilotResult.Refused or PilotResult.AoLost) { RoamLog($"walk {res}: AO not active; stopping"); return; }
                    if (res == PilotResult.Blocked)
                    {   // not the spot's fault and no step back (someone may be right behind me): pick another leg from here
                        roamBad.Add(key); blockedBad.Add(key); cameFrom = null; blockedLegs++;
                        RoamLog($"leg {legs} given up: someone stayed in my path; picking another leg ({key} skipped this roam)");
                        if (blockedLegs >= RoamAvatarWaitsMax * 2)
                        {   // 2026-12-02: never stop roaming because of people; give them a moment, then plan again
                            int w = Jitter.Of((int)(RoamAvatarBackoffS(blockedLegs / 2) * 1000));
                            RoamLog($"people kept blocking my legs; waiting up to {w / 1000.0:F0} s, then planning again (roam stays on)");
                            var bAvs = RoamAvatarsForPath();
                            await SimPace.Until(() => RoamAvatarsMoved(bAvs, RoamAvatarsForPath()), w, ct);
                            foreach (var k in blockedBad) roamBad.Remove(k); blockedBad.Clear(); blockedLegs = 0;
                        }
                        continue;
                    }
                    blockedLegs = 0;
                    ok = res == PilotResult.Arrived;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { RoamLog("walk error: " + ex.Message); ok = false; }
                if (ct.IsCancellationRequested) return;
                if (!ok)
                {
                    book.LegFailed();
                    roamBad.Add(key); cameFrom = null;
                    RoamLog($"stuck or failed at {V(client.Self.SimPosition)}; stepping back, marking this target bad ({key})");
                    try
                    {
                        var simB = client.Network.CurrentSim;
                        var me = client.Self.SimPosition;
                        if (simB != null)
                        {
                            var meB = RoamToGlobal(simB.Handle, me.X, me.Y);
                            float bx = (float)(pick.X - meB.x), by = (float)(pick.Y - meB.y), bl = MathF.Sqrt(bx * bx + by * by);
                            var back = (meB.x - bx / bl * 1.5, meB.y - by / bl * 1.5);
                            var avs = RoamAvatarsForPath();
                            if (bl > 0.01f && RoamStepBackBlocked(meB, back, avs))
                            {
                                var who = RoamAvatarInWay(meB, back, avs);
                                RoamLog($"no step back: {(who is { } b ? $"'{b.av.Name}' is {b.ahead:F1} m behind me" : "someone is close behind or on the back step")}");
                            }
                            else if (bl > 0.01f) await PilotWalkTo(back, me.Z, 1.0f, "roam step back", ct, avoidAvatars: true);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                    if (book.TooManyFails) { RoamLog("too many failed legs; stopping"); return; }
                    continue;
                }
                book.LegOk();
                recent.Add((pick.X, pick.Y)); if (recent.Count > 12) recent.RemoveAt(0);
                visited.Add((pick.X, pick.Y));
                cameFrom = meG;
                int pause = roamRnd.Next(RoamPauseMinS, RoamPauseMaxS + 1);
                var arrived = client.Self.SimPosition;
                lastStop = arrived; lastStopHandle = client.Network.CurrentSim?.Handle ?? lastStopHandle;
                try
                {
                    var arrG = RoamToGlobal(lastStopHandle, arrived.X, arrived.Y);
                    float arrDist = RoamArrivalDistM(lastStopHandle, arrived, pick.X, pick.Y);
                    float wallD = RoamNearestBlockingObstacleM(views, arrG.x, arrG.y, arrived.Z, arrived.Z);
                    if (RoamArrivedPressedIntoWall(arrDist, wallD))
                    {
                        var back = RoamBackoffAlongApproach(arrG, legFrom, (pick.X, pick.Y));
                        var avs = RoamAvatarsForPath();
                        if (RoamStepBackBlocked(arrG, back, avs))
                            RoamLog($"arrived {arrDist:F1} m from the spot, pressed into a wall ({wallD:F1} m); no step back (someone behind)");
                        else
                        {
                            RoamLog($"arrived {arrDist:F1} m from the spot, pressed into a wall ({wallD:F1} m); stepping back");
                            await PilotWalkTo(back, arrived.Z, 1.0f, "roam wall backoff", ct, avoidAvatars: true);
                            arrived = client.Self.SimPosition;
                            lastStop = arrived; lastStopHandle = client.Network.CurrentSim?.Handle ?? lastStopHandle;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                RoamLog($"arrived at {V(arrived)} ({RoamArrivalDistM(lastStopHandle, arrived, pick.X, pick.Y):F1} m from the spot); pausing {pause} s; {PilotSimStats(client.Network.CurrentSim)}");
                await RoamPauseWithLooks(pause, ct, pick.Poi, views);
            }
        }
        catch (OperationCanceledException) { RoamLog("cancelled"); }
        catch (Exception ex) { RoamLog("loop error: " + ex.GetBaseException().Message); }
        finally
        {
            WalkStopNow("roam off");
            RoamLog("off");
        }
    }

    static async Task RoamFetchMapTiles(IEnumerable<Simulator> sims, CancellationToken ct)
    {
        var dir = "/workspace/secondlife/research/tiles";
        try { Directory.CreateDirectory(dir); } catch { return; }
        using var http = new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(8);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("galatay-roam/1");
        foreach (var sim in sims)
        {
            if (sim == null) continue;
            ct.ThrowIfCancellationRequested();
            var o = SimGeo.Origin(sim.Handle);
            uint gx = o.x / 256, gy = o.y / 256;
            var url = $"https://secondlife-maps-cdn.akamaized.net/map-1-{gx}-{gy}-objects.jpg";
            var dest = Path.Combine(dir, $"map-1-{gx}-{gy}-objects.jpg");
            try
            {
                if (File.Exists(dest) && DateTime.UtcNow - File.GetLastWriteTimeUtc(dest) < TimeSpan.FromHours(12))
                { RoamLog($"map tile cached {sim.Name} ({gx},{gy})"); continue; }
                var data = await http.GetByteArrayAsync(url, ct);
                var tmp = dest + ".tmp";
                await File.WriteAllBytesAsync(tmp, data, ct);
                File.Move(tmp, dest, true);
                RoamLog($"map tile {sim.Name} ({gx},{gy}) {data.Length} bytes");
            }
            catch (Exception ex) { RoamLog($"map tile {sim.Name} ({gx},{gy}): {ex.GetType().Name} {ex.Message}"); }
        }
    }
}
