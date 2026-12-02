// RoamIndoor.cs (2026-12-02, David after the Xaara retest: "route through the door", "whenever there's a door OR a gate
// between me and the target, adjust the path through it ... open closed doors before walking through (never walk into one)").
// 09:40 a secondary look went to flowers 7 m away behind a wall; 09:49 the stop for 'Xaara History Vol II Vendor' was outside
// the shop with the vendors behind its wall. Now:
//   * line of sight (RoamLineOfSight): a stop must see its point of interest, and every look target (first and secondary)
//     must be visible from her eyes: no solid prim in the way, and not inside a closed shell she is outside of;
//   * routes (RoamNavGrid / RoamPlanRoute): when the straight leg to a stop is blocked by walls, fences or furniture, a 0.25 m
//     grid search (A*, 8-connected, no corner cutting, steps up to RoamStepUpMaxM, the tighter RoamIndoorClearM body
//     clearance) finds a way round: through door openings, fence openings and gates. The route is smoothed to a few
//     waypoints; a closed door or gate panel (named door / gate / entrance, RoamDoorPanel) may be crossed, and the walker
//     (Roam.cs RoamWalkRoute) stops before it, touches it, waits for it to open, and only then walks through. A door that will not
//     open ends the leg; she never walks into it. No route = the stop is skipped as before.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const float RoamRouteCellM = 0.25f, RoamIndoorClearM = 0.35f, RoamRouteMarginM = 8f, RoamRouteMaxHalfM = 45f;
    internal const float RoamDoorCostM = 3f, RoamDoorApproachM = 1.2f, RoamIndoorStopClearM = 0.6f, RoamShellMinM = 3f;
    internal const int RoamRouteMaxExpand = 25000, RoamRouteBudget = 8;
    internal const string RoamRejPoiHidden = "poi_hidden", RoamRejNoRoute = "no_route";

    internal sealed record RoamDoorCross(UUID DoorId, (double x, double y) Before, (double x, double y) After);
    /// <summary>A walk with waypoints: <see cref="Via"/> are the intermediate points (global), the leg's own target is the end.</summary>
    internal sealed record RoamRoute(IReadOnlyList<(double x, double y)> Via, IReadOnlyList<RoamDoorCross> Doors, float LengthM);

    // ---- door / gate panels ----------------------------------------------------------------------
    /// <summary>Pure (tested): a panel shaped like a door or gate: thin, at least knee high, at most a double gate wide.</summary>
    internal static bool RoamDoorPanelShape(Vector3 scale)
    {
        var d = new[] { scale.X, scale.Y, scale.Z }.OrderBy(v => v).ToArray();
        float thin = d[0], mid = d[1], big = d[2];
        return thin <= 0.6f && big >= 0.8f && big <= 6.5f && mid >= 0.5f;
    }
    /// <summary>Pure (tested): a door / gate by name (or description), not a door mat, frame, sign or vendor (Doors.cs rules).</summary>
    internal static bool RoamDoorName(string name, string desc = null) => LooksLikeDoor(name, desc);

    static bool RoamDoorPanel(Primitive p, IReadOnlyDictionary<uint, Primitive> all, Vector3 scale)
    {
        try
        {
            if (!RoamDoorPanelShape(scale)) return false;
            if (p.Properties != null) return RoamDoorName(p.Properties.Name, p.Properties.Description);
            // an unnamed child of a small door object ('Door' root with handle / frame children)
            if (p.ParentID != 0 && all.TryGetValue(p.ParentID, out var root) && root?.Properties != null && RoamDoorPanelShape(root.Scale))
                return RoamDoorName(root.Properties.Name, root.Properties.Description);
        }
        catch { }
        return false;
    }

    // ---- line of sight ---------------------------------------------------------------------------
    /// <summary>Pure (tested): where a straight segment a->b is inside the (grown) footprint: t0..t1 in 0..1, or null.</summary>
    internal static (float t0, float t1)? RoamSegmentBoxSpan(Vector2 a, Vector2 b, RoamObstacle o, float grow = 0)
    {
        float x0 = o.X0 - grow, x1 = o.X1 + grow, y0 = o.Y0 - grow, y1 = o.Y1 + grow;
        if (o.Hx >= 0)
        {
            var c = new Vector2((o.X0 + o.X1) * 0.5f, (o.Y0 + o.Y1) * 0.5f);
            Vector2 L(Vector2 p) { var r = p - c; return new Vector2(r.X * o.CosYaw + r.Y * o.SinYaw, -r.X * o.SinYaw + r.Y * o.CosYaw); }
            a = L(a); b = L(b);
            x0 = -o.Hx - grow; x1 = o.Hx + grow; y0 = -o.Hy - grow; y1 = o.Hy + grow;
        }
        float t0 = 0, t1 = 1; var d = b - a;
        bool Clip(float p, float q) { if (MathF.Abs(p) < 1e-9f) return q >= 0; float r = q / p; if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; } else { if (r < t0) return false; if (r < t1) t1 = r; } return true; }
        if (Clip(-d.X, a.X - x0) && Clip(d.X, x1 - a.X) && Clip(-d.Y, a.Y - y0) && Clip(d.Y, y1 - a.Y) && t1 > t0) return (t0, t1);
        return null;
    }
    static (float w, float h) RoamFootprintSize(RoamObstacle o) => o.Hx >= 0 ? (o.Hx * 2, o.Hy * 2) : (o.X1 - o.X0, o.Y1 - o.Y0);

    /// <summary>Pure (tested): can she see the target point from her eyes? Blocked by a solid prim crossing the sight line in
    /// height, or when the target is inside a big closed shell (both sides >= RoamShellMinM, roof above it) she is outside of.
    /// The target's own prim (a small box around the target point) and anything she stands inside are ignored.</summary>
    internal static bool RoamLineOfSight(IReadOnlyDictionary<ulong, RoamRegionView> regions, (double x, double y) eye, float eyeZ,
        (double x, double y) target, float targetZ, out string why)
    {
        why = null;
        if (regions == null) return true;
        foreach (var r in regions.Values)
        {
            if (r.Obstacles == null || r.Obstacles.Count == 0) continue;
            var la = RoamFromGlobal(r.Handle, eye.x, eye.y); var lt = RoamFromGlobal(r.Handle, target.x, target.y);
            var a2 = new Vector2(la.X, la.Y); var b2 = new Vector2(lt.X, lt.Y);
            foreach (var o in r.Obstacles)
            {
                if (o.DistTo(la.X, la.Y) <= 0.05f) continue;                 // she stands in / against it
                var (w, h) = RoamFootprintSize(o);
                if (o.DistTo(lt.X, lt.Y) <= 0.15f)
                {
                    // the target sits in this box: its own prim / plinth, or (big, roofed over it) a closed building she is outside of
                    if (MathF.Min(w, h) >= RoamShellMinM && o.Bottom < targetZ && o.Top > targetZ + 0.3f && o.Top > eyeZ)
                    { why = "inside a closed build"; return false; }
                    continue;
                }
                if (RoamSegmentBoxSpan(a2, b2, o) is not { } sp || sp.t0 >= 0.98f) continue;
                float z0 = eyeZ + (targetZ - eyeZ) * sp.t0, z1 = eyeZ + (targetZ - eyeZ) * sp.t1;
                if (MathF.Min(z0, z1) < o.Top && MathF.Max(z0, z1) > o.Bottom) { why = $"a solid prim {sp.t0 * Vector2.Distance(a2, b2):F1} m along the sight line"; return false; }
            }
        }
        return true;
    }

    /// <summary>Pure (tested): is a spot indoors (blocking walls within 10 m on at least 5 of 8 bearings)? Indoors a stop may keep
    /// the tighter RoamIndoorStopClearM from shelves and furniture.</summary>
    internal static bool RoamIsIndoors(IReadOnlyDictionary<ulong, RoamRegionView> regions, double gx, double gy, float z, float reachM = 10f)
    {
        int hits = 0;
        for (int k = 0; k < 8; k++)
        {
            double a = k * Math.PI / 4;
            var end = (gx + Math.Cos(a) * reachM, gy + Math.Sin(a) * reachM);
            if (RoamWalkHitsObstacle(regions, (gx, gy), end, z, grow: 0f)) hits++;
            if (hits >= 5) return true;
            if (hits + (7 - k) < 5) return false;
        }
        return false;
    }

    // ---- grid route planner ----------------------------------------------------------------------
    /// <summary>A lazily evaluated 0.25 m walk grid around one planning centre (cells are evaluated only when a search reaches
    /// them, and cached for every route asked of the same grid).</summary>
    internal sealed class RoamNavGrid
    {
        readonly IReadOnlyDictionary<ulong, RoamRegionView> regs; readonly float avatarZ, clear, cell;
        internal readonly double MinX, MinY; internal readonly int Nx, Ny;
        readonly List<(RoamObstacle o, RoamRegionView r)>[] obs;
        readonly List<RoamPrim>[] floors;   // the walkable prims over each cell (support without scanning every prim)
        readonly sbyte[] st;      // 0 unknown, 1 free, 2 door, 3 blocked
        readonly float[] gz; readonly UUID[] door;
        internal int Expanded;
        internal RoamNavGrid(IReadOnlyDictionary<ulong, RoamRegionView> regions, (double x, double y) centre, float halfM, float avatarZ,
            float clear = RoamIndoorClearM, float cell = RoamRouteCellM)
        {
            regs = regions; this.avatarZ = avatarZ; this.clear = clear; this.cell = cell;
            MinX = centre.x - halfM; MinY = centre.y - halfM;
            Nx = Ny = (int)Math.Ceiling(2 * halfM / cell) + 1;
            obs = new List<(RoamObstacle, RoamRegionView)>[Nx * Ny]; st = new sbyte[Nx * Ny]; gz = new float[Nx * Ny]; door = new UUID[Nx * Ny];
            floors = new List<RoamPrim>[Nx * Ny];
            foreach (var r in regions.Values)
            {
                var org0 = SimGeo.Origin(r.Handle);
                foreach (var f in r.Prims ?? Array.Empty<RoamPrim>())
                {
                    int ix0 = Math.Max(0, (int)Math.Floor((org0.x + f.X0 - MinX) / cell)), ix1 = Math.Min(Nx - 1, (int)Math.Ceiling((org0.x + f.X1 - MinX) / cell));
                    int iy0 = Math.Max(0, (int)Math.Floor((org0.y + f.Y0 - MinY) / cell)), iy1 = Math.Min(Ny - 1, (int)Math.Ceiling((org0.y + f.Y1 - MinY) / cell));
                    for (int ix = ix0; ix <= ix1; ix++)
                    for (int iy = iy0; iy <= iy1; iy++) (floors[iy * Nx + ix] ??= new()).Add(f);
                }
                if (r.Obstacles == null) continue;
                var org = SimGeo.Origin(r.Handle);
                foreach (var o in r.Obstacles)
                {
                    int ix0 = Math.Max(0, (int)Math.Floor((org.x + o.X0 - clear - MinX) / cell)), ix1 = Math.Min(Nx - 1, (int)Math.Ceiling((org.x + o.X1 + clear - MinX) / cell));
                    int iy0 = Math.Max(0, (int)Math.Floor((org.y + o.Y0 - clear - MinY) / cell)), iy1 = Math.Min(Ny - 1, (int)Math.Ceiling((org.y + o.Y1 + clear - MinY) / cell));
                    for (int ix = ix0; ix <= ix1; ix++)
                    for (int iy = iy0; iy <= iy1; iy++)
                    {
                        float lx = (float)(MinX + ix * cell - org.x), ly = (float)(MinY + iy * cell - org.y);
                        if (o.DistTo(lx, ly) >= clear) continue;
                        (obs[iy * Nx + ix] ??= new()).Add((o, r));
                    }
                }
            }
        }
        internal (double x, double y) At(int i) => (MinX + (i % Nx) * cell, MinY + (i / Nx) * cell);
        internal int Index((double x, double y) p)
        {
            int ix = (int)Math.Round((p.x - MinX) / cell), iy = (int)Math.Round((p.y - MinY) / cell);
            return ix < 0 || iy < 0 || ix >= Nx || iy >= Ny ? -1 : iy * Nx + ix;
        }
        internal int State(int i)
        {
            if (st[i] != 0) return st[i];
            var p = At(i);
            var r = RoamRegionAt(regs, p.x, p.y, out var loc);
            sbyte s = 1;
            if (r == null) s = 3;
            else
            {
                bool parcel = true; try { parcel = r.ParcelOk?.Invoke(loc.X, loc.Y) ?? true; } catch { }
                float? terr = null; try { terr = r.Terrain?.Invoke(loc.X, loc.Y); } catch { }
                float z = RoamSupportZ(loc.X, loc.Y, terr, avatarZ, (IEnumerable<RoamPrim>)floors[i] ?? Array.Empty<RoamPrim>());
                bool water = z <= r.Water + 0.15f && (terr == null || terr <= r.Water + 0.15f);
                if (!parcel || water) s = 3;
                else
                {
                    gz[i] = z;
                    if (obs[i] != null)
                        foreach (var (o, _) in obs[i])
                        {
                            if (!RoamObstacleBlocks(o, z)) continue;
                            if (o.IsDoor) { s = 2; door[i] = o.DoorId; } else { s = 3; break; }
                        }
                }
            }
            st[i] = s;
            return s;
        }
        internal float Z(int i) { State(i); return gz[i]; }
        internal UUID DoorAt(int i) { State(i); return door[i]; }
        internal bool StepOk(int a, int b)
        {
            float dz = Z(b) - Z(a);
            return dz <= RoamStepUpMaxM * 0.75f && dz >= -RoamDropMaxM * 0.75f;   // per 0.25 m cell: a real step, not a wall
        }
        // a straight run between two cells over free cells only (no door, no wall, no big step)
        internal bool LineFree(int a, int b)
        {
            var pa = At(a); var pb = At(b);
            double len = Math.Sqrt((pb.x - pa.x) * (pb.x - pa.x) + (pb.y - pa.y) * (pb.y - pa.y));
            int n = Math.Max(1, (int)Math.Ceiling(len / (cell * 0.5)));
            int prev = a;
            for (int k = 1; k <= n; k++)
            {
                double t = (double)k / n;
                int i = Index((pa.x + (pb.x - pa.x) * t, pa.y + (pb.y - pa.y) * t));
                if (i < 0 || State(i) != 1) return false;
                if (i != prev) { if (!StepOk(prev, i)) return false; prev = i; }
            }
            return true;
        }

        // per-search bookkeeping in arrays, reset by a search stamp (no per-search allocation)
        float[] gCost; int[] came; int[] seenAt, closedAt; int stamp;
        /// <summary>A* from a to b; null when no way within the grid / expansion cap.</summary>
        internal List<int> Search(int a, int b, int maxExpand = RoamRouteMaxExpand)
        {
            if (a < 0 || b < 0) return null;
            int N = Nx * Ny;
            gCost ??= new float[N]; came ??= new int[N]; seenAt ??= new int[N]; closedAt ??= new int[N];
            int s = ++stamp;
            var open = new PriorityQueue<int, float>();
            var (bx, by) = (b % Nx, b / Nx);
            float H(int i) { int dx = Math.Abs(i % Nx - bx), dy = Math.Abs(i / Nx - by); return cell * (Math.Max(dx, dy) + 0.4142f * Math.Min(dx, dy)); }
            gCost[a] = 0; came[a] = -1; seenAt[a] = s;
            open.Enqueue(a, H(a));
            int expanded = 0;
            while (open.TryDequeue(out var c, out _))
            {
                if (c == b) { var path = new List<int> { b }; while (came[path[^1]] >= 0) path.Add(came[path[^1]]); path.Reverse(); Expanded += expanded; return path; }
                if (closedAt[c] == s) continue;
                closedAt[c] = s;
                if (++expanded > maxExpand) break;
                int cx = c % Nx, cy = c / Nx; int sc = State(c);
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = cx + dx, ny = cy + dy;
                    if (nx < 0 || ny < 0 || nx >= Nx || ny >= Ny) continue;
                    int n = ny * Nx + nx;
                    if (closedAt[n] == s) continue;
                    int sn = n == b ? Math.Min(State(n), 2) : State(n);   // the stop itself was checked by the caller
                    if (sn == 3) continue;
                    if (dx != 0 && dy != 0 && (State(cy * Nx + nx) == 3 || State(ny * Nx + cx) == 3)) continue;   // no corner cutting
                    if (!StepOk(c, n)) continue;
                    float ng = gCost[c] + cell * (dx != 0 && dy != 0 ? 1.4142f : 1f) + (sn == 2 && sc != 2 ? RoamDoorCostM : 0);
                    if (seenAt[n] == s && gCost[n] <= ng) continue;
                    seenAt[n] = s; gCost[n] = ng; came[n] = c; open.Enqueue(n, ng + H(n));
                }
            }
            Expanded += expanded;
            return null;
        }
    }

    /// <summary>Pure (tested): a route from a to b on the grid: smoothed waypoints, the doors / gates on the way (with a stand
    /// point RoamDoorApproachM before and after each), and its length. Null when there is no way.</summary>
    internal static RoamRoute RoamPlanRoute(RoamNavGrid grid, (double x, double y) a, (double x, double y) b)
    {
        int ia = grid.Index(a), ib = grid.Index(b);
        if (ia < 0 || ib < 0) return null;
        var cells = grid.Search(ia, ib);
        if (cells == null || cells.Count < 2) return null;
        var via = new List<(double x, double y)>(); var doors = new List<RoamDoorCross>();
        // free runs and door runs along the cell path
        int i = 0, anchor = 0;
        double Dist((double x, double y) p, (double x, double y) q) => Math.Sqrt((p.x - q.x) * (p.x - q.x) + (p.y - q.y) * (p.y - q.y));
        int Back(int from, double m) { double acc = 0; int k = from; while (k > anchor && acc < m) { acc += Dist(grid.At(cells[k]), grid.At(cells[k - 1])); k--; } return k; }
        int Fwd(int from, double m) { double acc = 0; int k = from; while (k < cells.Count - 1 && acc < m) { acc += Dist(grid.At(cells[k]), grid.At(cells[k + 1])); k++; } return k; }
        void Smooth(int from, int to)
        {
            int s = from;
            while (s < to)
            {
                int far = s + 1;
                for (int k = to; k > s + 1; k--) if (grid.LineFree(cells[s], cells[k])) { far = k; break; }
                if (far < to) via.Add(grid.At(cells[far]));
                s = far;
            }
        }
        while (i < cells.Count)
        {
            if (grid.State(cells[i]) == 2 && i != cells.Count - 1)
            {
                int j = i; while (j + 1 < cells.Count && grid.State(cells[j + 1]) == 2) j++;
                int before = Back(i - 1 < anchor ? anchor : i - 1, RoamDoorApproachM), after = Fwd(Math.Min(cells.Count - 1, j + 1), RoamDoorApproachM);
                Smooth(anchor, before);
                var bp = grid.At(cells[before]); var ap = after >= cells.Count - 1 ? b : grid.At(cells[after]);
                if (Dist(bp, via.Count > 0 ? via[^1] : a) > 0.3) via.Add(bp);
                doors.Add(new RoamDoorCross(grid.DoorAt(cells[i]), bp, ap));
                if (after < cells.Count - 1) via.Add(ap);
                anchor = after; i = after + 1;
                continue;
            }
            i++;
        }
        Smooth(anchor, cells.Count - 1);
        double len = 0; var prev = a;
        foreach (var p in via.Append(b)) { len += Dist(prev, p); prev = p; }
        return new RoamRoute(via, doors, (float)len);
    }

    /// <summary>Pure (tested): a detour is worth walking when it is at most about twice the straight distance.</summary>
    internal static bool RoamRouteLengthOk(float routeM, float straightM) => routeM <= MathF.Max(straightM * 2.2f, straightM + 15f);

    // ---- live: walking a route, opening doors and gates -------------------------------------------
    internal const float RoamViaTolM = 0.7f, RoamDoorPassTolM = 0.6f;

    /// <summary>Pure (tested): is this waypoint the stand point before a door on the route?</summary>
    internal static RoamDoorCross RoamDoorBefore(RoamRoute route, (double x, double y) wp) =>
        route?.Doors?.FirstOrDefault(d => D2(d.Before, wp) < 0.05f);

    static async Task<PilotResult> RoamWalkRoute(RoamRoute route, (double x, double y) dest, float destZ,
        IReadOnlyDictionary<ulong, RoamRegionView> views, float avatarZ, int leg, CancellationToken ct)
    {
        float ZAt((double x, double y) p)
        {
            var r = RoamRegionAt(views, p.x, p.y, out var loc);
            return PilotTargetZ(r != null ? RoamSupportAt(r, loc, avatarZ) : avatarZ - PilotStandOffDefaultM, PilotStandOff, PilotStandOffDefaultM);
        }
        RoamLog($"leg {leg}: route with {route.Via.Count} waypoint(s){(route.Doors.Count > 0 ? $" and {route.Doors.Count} door(s)/gate(s)" : "")}, {route.LengthM:F0} m");
        for (int i = 0; i < route.Via.Count; i++)
        {
            var wp = route.Via[i];
            var res = await PilotWalkTo(wp, ZAt(wp), RoamViaTolM, $"roam leg {leg} waypoint {i + 1}/{route.Via.Count}", ct, avoidAvatars: true);
            if (res != PilotResult.Arrived) return res;
            if (RoamDoorBefore(route, wp) is { } door)
            {
                if (!await RoamOpenDoor(door, ct)) return PilotResult.Stalled;   // never walk into a closed door
                var pass = await PilotWalkTo(door.After, ZAt(door.After), RoamDoorPassTolM, $"roam leg {leg} through the door", ct, avoidAvatars: true);
                if (pass != PilotResult.Arrived) return pass;
                if (i + 1 < route.Via.Count && D2(route.Via[i + 1], door.After) < 0.05f) i++;   // already there
            }
        }
        return await PilotWalkTo(dest, destZ, RoamArriveTolM, $"roam leg {leg}", ct, avoidAvatars: true);
    }

    /// <summary>Open a door / gate panel before walking through: nothing to do when it no longer blocks the way (open, phantom,
    /// gone); else touch it and wait (event-driven, jittered, stretched by the server pace) until it moves out of the way. Two
    /// touches at most. False = it stayed closed: the caller ends the leg, she never walks into it.</summary>
    static async Task<bool> RoamOpenDoor(RoamDoorCross door, CancellationToken ct)
    {
        var sim = client.Network.CurrentSim; if (sim == null) return false;
        Primitive p = null;
        try { p = sim.ObjectsPrimitives.Values.FirstOrDefault(q => q != null && q.ID == door.DoorId); } catch { }
        string name = p?.Properties?.Name ?? "door";
        if (p == null) { RoamLog($"door: '{name}' {door.DoorId} is no longer there; walking on"); return true; }
        bool Blocks()
        {
            try
            {
                if ((p.Flags & PrimFlags.Phantom) != 0) return false;
                var pos = WorldPos(sim, p, out var root); if (root == null) return false;
                var rot = root == p ? p.Rotation : p.Rotation * root.Rotation;
                var box = RoamPrimBounds(pos, rot, p.Scale);
                var a = RoamFromGlobal(sim.Handle, door.Before.x, door.Before.y); var b = RoamFromGlobal(sim.Handle, door.After.x, door.After.y);
                return RoamSegmentEntersBox(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y), box, RoamBodyRadiusM * 0.8f) != null;
            }
            catch { return true; }
        }
        if (!Blocks()) { RoamLog($"door: '{name}' is open; walking through"); return true; }
        for (int k = 1; k <= 2; k++)
        {
            try
            {
                var pos = WorldPos(sim, p, out _);
                client.Self.Movement.TurnToward(pos);
                client.Self.Touch(p.LocalID);
            }
            catch (Exception ex) { RoamLog("door: touch failed: " + ex.GetBaseException().Message); return false; }
            var t0 = DateTime.Now;
            RoamLog($"door: touched '{name}' to open it (try {k})");
            bool open = await SimPace.Until(() => !Blocks(), Jitter.Of(3500), ct);
            if (open) { RoamLog($"door: '{name}' opened after {(DateTime.Now - t0).TotalSeconds:F1} s; walking through"); return true; }
        }
        RoamLog($"door: '{name}' stayed closed after two touches (locked or not a touch door); not walking into it, picking another leg");
        return false;
    }
}
