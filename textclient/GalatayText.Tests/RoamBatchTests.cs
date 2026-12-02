using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-11-30 roam batch (roam-issues.md #3-#7), David watching live in Ahern / Morris:
// #3 walked into 'half wall, darker'; #4 the same stop twice and walls / grass as points of interest; #5 the forward key in
// every autopilot stop; #6 "just walking back and forth", then "looping is also not great ... random criss-crossing";
// #7 "walking in place on a hill" on the Morris slope.
public class RoamBatchTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong Ahern = H(997, 1002);

    static Program.RoamRegionView Flat(ulong h, IReadOnlyList<Program.RoamPrim> prims = null, IReadOnlyList<Program.RoamObstacle> obstacles = null,
        Func<float, float, float?> terrain = null) =>
        new(h, 256, 256, 20f, terrain ?? ((_, _) => 39.4f), prims ?? Array.Empty<Program.RoamPrim>(), (_, _) => true, obstacles);
    static Dictionary<ulong, Program.RoamRegionView> Regions(params Program.RoamRegionView[] r) => r.ToDictionary(x => x.Handle);
    static (double x, double y) G(float x, float y) => Program.RoamToGlobal(Ahern, x, y);

    // ---- #3 wall clearance ----------------------------------------------------------------------------------------------
    [Fact]
    public void A_stop_right_beside_a_wall_or_a_half_wall_is_refused_and_one_a_metre_off_is_fine()
    {
        var wall = new Program.RoamObstacle(140f, 100f, 140.2f, 160f, 39.4f, 42.4f);          // a thin full-height wall
        var half = RoamFixtures.PrimBox(100f, 128f, 1f, 20f, 40.4f);                           // a 1 m high, 1 m thick half wall
        var regs = Regions(Flat(Ahern, prims: new[] { half }, obstacles: new[] { wall }));
        Assert.False(Program.RoamStopClear(regs, G(139.5f, 128f).x, G(139.5f, 128f).y, 39.4f, 40.4f));   // 0.5 m from the wall
        Assert.True(Program.RoamStopClear(regs, G(138.8f, 128f).x, G(138.8f, 128f).y, 39.4f, 40.4f));    // 1.2 m off
        Assert.False(Program.RoamStopClear(regs, G(101.0f, 128f).x, G(101.0f, 128f).y, 39.4f, 40.4f));   // 0.5 m from the half wall's face
        Assert.True(Program.RoamStopClear(regs, G(102.0f, 128f).x, G(102.0f, 128f).y, 39.4f, 40.4f));
        // and the planner counts it
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(G(128f, 128f), 40f, 40.4f, regs, null, null, rej, keep: 500);
        Assert.All(c, k => { var l = Program.RoamFromGlobal(Ahern, k.X, k.Y); Assert.True(MathF.Abs(l.X - 140.1f) > 1f || l.Y < 99f || l.Y > 161f); });
        Assert.Equal(rej.Considered, rej.Total + c.Count);
    }

    [Fact]
    public void A_path_keeps_its_distance_from_walls_beside_it()
    {
        // a post 0.5 m beside the walk line: the old 0.3 m body radius let her brush it, the 0.7 m clearance does not
        var post = new Program.RoamObstacle(134.8f, 128.5f, 135.2f, 128.9f, 39.4f, 42f);
        var regs = Regions(Flat(Ahern, obstacles: new[] { post }));
        Assert.False(Program.RoamWalkHitsObstacle(regs, G(128f, 128f), G(142f, 128f), 40.4f));
        Assert.True(Program.RoamWalkHitsObstacle(regs, G(128f, 128f), G(142f, 128f), 40.4f, grow: Program.RoamPathClearM));
        // a low thick half wall (a "floor" to the support check) running 0.4 m beside the line: the side line climbs it
        var half = RoamFixtures.PrimBox(135f, 128.9f, 10f, 1f, 40.4f);   // y 128.4 .. 129.4
        var regs2 = Regions(Flat(Ahern, prims: new[] { half }));
        Assert.False(Program.RoamPathSidesClear(regs2, G(128f, 128f), G(142f, 128f), 40.4f));
        Assert.True(Program.RoamPathSidesClear(regs2, G(128f, 126f), G(142f, 126f), 40.4f));
    }

    // ---- #4 points of interest and repeats ------------------------------------------------------------------------------
    [Fact]
    public void Walls_grass_floors_and_rocks_are_not_points_of_interest_but_real_features_are()
    {
        var big = new Vector3(6, 0.3f, 1.2f);
        Assert.Equal(0f, Program.RoamPoiInterest("half wall, darker", big));
        Assert.Equal(0f, Program.RoamPoiInterest("Grass", new Vector3(2, 2, 0.5f)));
        Assert.Equal(0f, Program.RoamPoiInterest("WA_floor_flower_style#4_001", new Vector3(1, 1, 0.5f)));
        Assert.Equal(0f, Program.RoamPoiInterest("rock 10 (large granite 2)", new Vector3(3, 3, 2)));
        Assert.True(Program.RoamPoiInterest("Relay Statue", new Vector3(2, 2, 4)) >= 2f);
        Assert.True(Program.RoamPoiInterest("Wall sign", new Vector3(2, 0.1f, 1)) >= 2f);       // a feature on a wall still counts
        // 2026-12-02 Xaara retest: a building shell is structure (a glance), not a feature that draws a stop outside its walls
        Assert.InRange(Program.RoamPoiInterest("WA_building_block_07", new Vector3(10, 10, 6)), 0.01f, 0.99f);
        Assert.InRange(Program.RoamPoiInterest("Plaza thing", new Vector3(10, 10, 6)), 0.01f, 0.99f); // big plain build: a glance, not a stop reason
    }

    [Fact]
    public void A_stop_from_the_last_six_legs_is_not_picked_again_while_others_are_left()
    {
        var cands = Enumerable.Range(0, 8).Select(i => new Program.RoamCandidate(i * 15.0, 0, 40f, Ahern, 0, "")).ToList();
        var me = (cands[0].X, cands[0].Y + 20);
        var recent = cands.Take(6).Select(c => (c.X, c.Y)).ToList();
        var rnd = new Random(3);
        for (int i = 0; i < 100; i++) Assert.InRange(Program.RoamChooseNext(cands, me, recent, null, null, rnd, Program.RoamMinLegM), 6, 7);
    }

    // ---- #5 no forward key between pieces -------------------------------------------------------------------------------
    [Fact]
    public void Walk_pieces_chain_and_the_last_one_stops_without_the_forward_key()
    {
        Assert.Equal(Program.WalkStop.Chain, Program.WalkPieceStop(lastPiece: false));
        Assert.Equal(Program.WalkStop.Soft, Program.WalkPieceStop(lastPiece: true));
        // the stop itself (roam #8, RoamPilotTests) is AGENT_CONTROL_STOP: the forward key is never part of it
        uint walking = (uint)(AgentManager.ControlFlags.AGENT_CONTROL_AT_POS | AgentManager.ControlFlags.AGENT_CONTROL_FAST_AT);
        Assert.Equal(0u, Program.WalkStopFlags(walking, hold: true) & (uint)AgentManager.ControlFlags.AGENT_CONTROL_AT_POS);
    }

    // ---- #6 random criss-crossing: no reversal, no loop, spread ---------------------------------------------------------
    static List<(double x, double y)> Roam(int legs, int seed)
    {
        // a roam area like Ahern's: spots every 6 m within 40 m of the start
        var cands = new List<Program.RoamCandidate>();
        for (int x = -40; x <= 40; x += 6) for (int y = -40; y <= 40; y += 6)
            if (x * x + y * y <= 1600 && x * x + y * y >= 36) cands.Add(new(x, y, 40f, Ahern, 0, ""));
        var rnd = new Random(seed);
        var me = (0.0, 0.0); (double x, double y)? cameFrom = null; var recent = new List<(double x, double y)> { me };
        var stops = new List<(double x, double y)> { me };
        for (int i = 0; i < legs; i++)
        {
            int k = Program.RoamChooseNext(cands, me, recent.TakeLast(Program.RoamRecentStops).ToList(), null, null, rnd, Program.RoamMinLegM, cameFrom);
            Assert.True(k >= 0);
            var next = (cands[k].X, cands[k].Y);
            cameFrom = me; me = next; recent.Add(next); stops.Add(next);
        }
        return stops;
    }

    [Fact]
    public void No_leg_heads_straight_back_the_way_she_came()
    {
        for (int seed = 0; seed < 5; seed++)
        {
            var s = Roam(80, seed);
            for (int i = 2; i < s.Count; i++)
            {
                Assert.False(Program.RoamIsReversal(s[i - 2], s[i - 1], s[i]), $"seed {seed} leg {i}: back the way she came");
                double ax = s[i - 1].x - s[i - 2].x, ay = s[i - 1].y - s[i - 2].y, bx = s[i].x - s[i - 1].x, by = s[i].y - s[i - 1].y;
                double ang = Math.Acos(Math.Clamp(-(ax * bx + ay * by) / Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by)), -1, 1)) * 180 / Math.PI;
                Assert.True(ang >= Program.RoamNoReverseDeg - 0.01, $"leg {i}: {ang:F0} degrees off the reverse heading");
                Assert.True(Math.Sqrt(bx * bx + by * by) >= Program.RoamMinLegM - 0.01);
            }
        }
        // the reversal test itself
        Assert.True(Program.RoamIsReversal((0, 0), (20, 0), (2, 1)));
        Assert.False(Program.RoamIsReversal((0, 0), (20, 0), (20, 20)));   // a 90 degree turn
        Assert.False(Program.RoamIsReversal(null, (20, 0), (0, 0)));
    }

    [Fact]
    public void The_route_criss_crosses_instead_of_looping()
    {
        var s = Roam(80, 11);
        // no stop again within the last six legs, and no fixed cycle of stops
        for (int i = 1; i < s.Count; i++)
            for (int j = Math.Max(0, i - Program.RoamRecentStops); j < i; j++)
                Assert.True(Math.Sqrt((s[i].x - s[j].x) * (s[i].x - s[j].x) + (s[i].y - s[j].y) * (s[i].y - s[j].y)) >= Program.RoamRecentAvoidM, $"stop {i} repeats stop {j}");
        for (int period = 2; period <= 12; period++)
            Assert.False(Enumerable.Range(period, s.Count - period).All(i => s[i] == s[i - period]), $"cycle of {period}");
        // turns go both ways (a loop turns one way every time)
        int left = 0, right = 0;
        for (int i = 2; i < s.Count; i++)
        {
            double cross = (s[i - 1].x - s[i - 2].x) * (s[i].y - s[i - 1].y) - (s[i - 1].y - s[i - 2].y) * (s[i].x - s[i - 1].x);
            if (cross > 0) left++; else if (cross < 0) right++;
        }
        Assert.True(left >= 15 && right >= 15, $"left {left} right {right}");
        // legs cross earlier legs
        int crossings = 0;
        for (int i = 1; i < s.Count; i++) for (int j = 1; j < i - 1; j++) if (SegmentsCross(s[j - 1], s[j], s[i - 1], s[i])) crossings++;
        Assert.True(crossings >= 40, $"only {crossings} crossings");
    }

    [Fact]
    public void Stops_spread_over_the_whole_area()
    {
        var s = Roam(80, 5);
        var quadrants = new int[4];
        foreach (var p in s.Skip(1)) quadrants[(p.x >= 0 ? 1 : 0) + (p.y >= 0 ? 2 : 0)]++;
        Assert.All(quadrants, q => Assert.True(q >= 10, $"quadrants {string.Join(",", quadrants)}"));
        Assert.True(s.Skip(1).Count(p => Math.Sqrt(p.x * p.x + p.y * p.y) > 25) >= 20, "the outer ring is used");
        Assert.True(s.Skip(1).Distinct().Count() >= 40, "many different stops");
    }

    static bool SegmentsCross((double x, double y) a, (double x, double y) b, (double x, double y) c, (double x, double y) d)
    {
        double O((double x, double y) p, (double x, double y) q, (double x, double y) r) => (q.x - p.x) * (r.y - p.y) - (q.y - p.y) * (r.x - p.x);
        return O(a, b, c) * O(a, b, d) < 0 && O(c, d, a) * O(c, d, b) < 0;
    }

    [Fact]
    public void Each_leg_is_planned_from_where_she_stands_over_the_whole_area()
    {
        // a wall east of the start hides the far side from the start; from a stop north of the wall's end it is in view
        var wall = new Program.RoamObstacle(140f, 90f, 140.2f, 150f, 39.4f, 42.4f);
        var regs = Regions(Flat(Ahern, obstacles: new[] { wall }));
        var centre = G(128f, 128f);
        bool Behind(Program.RoamCandidate k) { var l = Program.RoamFromGlobal(Ahern, k.X, k.Y); return l.X > 141f && l.Y > 110f && l.Y < 140f; }
        var fromStart = Program.RoamSelectTargets(centre, 40f, 40.4f, regs, null, null, new(), keep: 500);
        Assert.DoesNotContain(fromStart, Behind);
        var fromStop = Program.RoamSelectTargets(centre, 40f, 40.4f, regs, null, null, new(), keep: 500, from: G(146f, 160f));
        Assert.Contains(fromStop, Behind);
        // the area stays the 40 m circle around the roam start
        Assert.All(fromStop, k => Assert.True(Math.Sqrt((k.X - centre.x) * (k.X - centre.x) + (k.Y - centre.y) * (k.Y - centre.y)) <= 40.01));
    }

    // ---- #7 the Morris hill ---------------------------------------------------------------------------------------------
    [Fact]
    public void Terrain_height_is_interpolated_between_the_heightfield_posts()
    {
        // a 25 % slope rising east: the post at (int)x is up to 0.25 m low per metre of x
        Func<int, int, float?> post = (x, y) => 40f + 0.25f * x;
        Assert.Equal(40f + 0.25f * 38.6f, Program.RoamTerrainBilinear(post, 38.6f, 244.3f)!.Value, 3);
        Assert.Equal(40f + 0.25f * 39.5f, Program.RoamTerrainBilinear(post, 39.5f, 243.6f)!.Value, 3);
        Assert.Null(Program.RoamTerrainBilinear(post, -0.5f, 10f));
        Assert.Equal(40f + 0.25f * 255f, Program.RoamTerrainBilinear(post, 255.5f, 10f)!.Value, 3);   // last post: no neighbour east
    }

    [Fact]
    public void A_stop_on_a_steep_slope_is_refused()
    {
        Func<float, float, float?> hill = (x, y) => x < 128 ? 39.4f : 39.4f + (x - 128f) * 0.4f;   // flat, then a 40 % slope east
        var regs = Regions(Flat(Ahern, terrain: hill));
        Assert.True(Program.RoamStopGrade(regs, G(110f, 128f).x, G(110f, 128f).y, 39.4f, 40.4f) < 0.01f);
        Assert.InRange(Program.RoamStopGrade(regs, G(140f, 128f).x, G(140f, 128f).y, hill(140, 128)!.Value, 60f), 0.39f, 0.41f);
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(G(110f, 128f), 40f, 60f, regs, null, null, rej, keep: 500);
        Assert.True(rej.Get(Program.RoamRejSteep) > 0);
        Assert.All(c, k => Assert.True(Program.RoamFromGlobal(Ahern, k.X, k.Y).X <= 129f));
    }

    [Fact]
    public void Crawling_up_a_hill_counts_as_a_stall_even_on_a_short_piece()
    {
        // 15:52:43-46: 3.0 m piece, about 2.2 m in 4 s with the walk animation running
        Assert.True(Program.WalkNoProgress(distAgo: 3.0f, distNow: 0.8f, lookbackS: 4f));
        Assert.False(Program.WalkNoProgress(distAgo: 10f, distNow: 0.8f, lookbackS: 4f));   // her normal 2-3 m/s
        // stopped means no drift and no velocity left
        Assert.True(Program.WalkSettled(0.05f, 0.0f));
        Assert.False(Program.WalkSettled(0.05f, 1.2f));   // still being pushed: walking in place
        Assert.False(Program.WalkSettled(0.6f, 0.0f));
    }
}
