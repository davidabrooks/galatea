using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-11-30 roam on PR 503, David watching (roam-issues.md #8-#13; research in firestorm-slope-walking.md):
// #8 walking in place and a drift after the stop; #9 into a tree and #10 into a bush, both on legs over a region border;
// #11 slow walking and only 4-7 of ~135 spots kept; #12 a slow autopilot then a speed-up at the border push, 6-7 m legs;
// #10 plain 'Object' items at interest 0.4 looked at for 7-32 s.
public class RoamPilotTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong Ahern = H(997, 1002), Morris = H(997, 1001);   // Morris is south of Ahern

    static Program.RoamRegionView Flat(ulong h, float ground = 39.4f, IReadOnlyList<Program.RoamObstacle> obstacles = null) =>
        new(h, 256, 256, 20f, (_, _) => ground, Array.Empty<Program.RoamPrim>(), (_, _) => true, obstacles);
    static Dictionary<ulong, Program.RoamRegionView> Regions(params Program.RoamRegionView[] r) => r.ToDictionary(x => x.Handle);
    static (double x, double y) G(ulong h, float x, float y) => Program.RoamToGlobal(h, x, y);
    static float Dist((double x, double y) a, (double x, double y) b) => (float)Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));

    // ---- #8/#11/#12 the viewer autopilot (llagent.cpp L2293-2475) -----------------------------------------------------------
    [Fact]
    public void Far_from_the_spot_and_facing_it_she_walks_at_full_speed_like_a_held_key()
    {
        var p = new PilotCore(PilotCore.StopDistFor(2f), 0);
        var c = p.Step(0, (0, 0), 40.3f, (20, 0), 40.3f, facingYaw: 0);
        Assert.Equal(PilotPhase.Walk, c.Phase);
        Assert.True(c.AtPos && c.FastAt);
        // the same walk with her turned 30 degrees away: turn first, no forward key (cos 30 deg < 0.9)
        var t = new PilotCore(1f, 0).Step(0, (0, 0), 40.3f, (20, 0), 40.3f, facingYaw: MathF.PI / 6);
        Assert.False(t.AtPos); Assert.False(t.FastAt);
        Assert.Equal(0f, t.Yaw, 3);
    }

    [Fact]
    public void Inside_the_slow_zone_she_walks_without_the_fast_flag_and_stops_inside_the_stop_distance()
    {
        float stop = PilotCore.StopDistFor(2f);
        Assert.Equal(1f, stop);
        Assert.Equal(3f, PilotCore.SlowDistance(stop));   // max(3, stop + 2)
        var p = new PilotCore(stop, 0);
        var slow = p.Step(0, (0, 0), 40.3f, (2.5, 0), 40.3f, 0);
        Assert.Equal(PilotPhase.Walk, slow.Phase);
        Assert.True(slow.AtPos); Assert.False(slow.FastAt);
        Assert.Equal(PilotPhase.Arrived, p.Step(0.1, (1.6, 0), 40.3f, (2.5, 0), 40.3f, 0).Phase);
        // a spot planned a metre off in z on a slope is still reached on the level (the viewer's own slack)
        Assert.Equal(PilotPhase.Arrived, new PilotCore(stop, 0).Step(0, (2.0, 0), 41.5f, (2.5, 0), 40.3f, 0).Phase);
    }

    [Fact]
    public void No_progress_for_one_and_a_half_seconds_stops_the_walk_instead_of_walking_in_place()
    {
        var p = new PilotCore(1f, 0);
        Assert.Equal(PilotPhase.Walk, p.Step(0.0, (0, 0), 40f, (20, 0), 40f, 0).Phase);
        Assert.Equal(PilotPhase.Walk, p.Step(1.0, (0.05, 0), 40f, (20, 0), 40f, 0).Phase);   // pressed against a tree: 5 cm
        Assert.Equal(PilotPhase.NoProgress, p.Step(1.6, (0.08, 0), 40f, (20, 0), 40f, 0).Phase);
        // steady walking with sparse position updates (every 0.5 s) never trips it
        var q = new PilotCore(1f, 0);
        for (int i = 0; i <= 20; i++) Assert.Equal(PilotPhase.Walk, q.Step(i * 0.5, (i * 0.6, 0), 40f, (20, 0), 40f, 0).Phase);
        // a region hand-over holds her still on purpose: the clock restarts after it
        var r = new PilotCore(1f, 0);
        r.Step(0, (0, 0), 40f, (20, 0), 40f, 0);
        r.Reset(3.0);
        Assert.Equal(PilotPhase.Walk, r.Step(3.2, (0, 0), 40f, (20, 0), 40f, 0).Phase);
    }

    [Fact]
    public void A_spot_in_the_next_region_is_aimed_at_directly_with_no_overshoot_or_push()
    {
        // Ahern <40.3,6> to Morris <40.3,230>: 32 m south over the border, one target, full speed the whole way
        var from = G(Ahern, 40.3f, 6f); var to = G(Morris, 40.3f, 230f);
        var c = new PilotCore(1f, 0).Step(0, from, 40.3f, to, 41f, facingYaw: -MathF.PI / 2);
        Assert.True(c.FastAt);
        Assert.Equal(32f, c.DistXY, 1);
        Assert.Equal(-MathF.PI / 2, c.Yaw, 3);
    }

    [Fact]
    public void The_aim_height_is_the_spot_plus_her_measured_height_above_the_ground()
    {
        Assert.Equal(41.7f + 0.94f, Program.PilotTargetZ(41.7f, 0.94f, 0.94f), 3);
        Assert.Equal(41.7f + 1.1f, Program.PilotTargetZ(41.7f, 1.1f, 0.94f), 3);
        Assert.Equal(41.7f + 0.94f, Program.PilotTargetZ(41.7f, 2.1f, 0.94f), 3);   // standing on something unmeasured: fallback
        Assert.Equal(20d, Program.PilotTimeoutS(4f));
        Assert.Equal(60d, Program.PilotTimeoutS(40f), 3);
    }

    // ---- #8 the stop: AGENT_CONTROL_STOP ---------------------------------------------------------------------------------------
    [Fact]
    public void The_stop_clears_every_movement_key_sets_STOP_and_then_releases_it()
    {
        uint walking = (uint)(AgentManager.ControlFlags.AGENT_CONTROL_AT_POS | AgentManager.ControlFlags.AGENT_CONTROL_FAST_AT |
                              AgentManager.ControlFlags.AGENT_CONTROL_LEFT_NEG | AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_AT_POS |
                              AgentManager.ControlFlags.AGENT_CONTROL_AWAY);
        uint hold = Program.WalkStopFlags(walking, hold: true);
        Assert.Equal((uint)(AgentManager.ControlFlags.AGENT_CONTROL_STOP | AgentManager.ControlFlags.AGENT_CONTROL_AWAY), hold);
        uint release = Program.WalkStopFlags(hold, hold: false);
        Assert.Equal((uint)AgentManager.ControlFlags.AGENT_CONTROL_AWAY, release);
        Assert.InRange(Program.WalkStopHoldMs, 100, 200);
    }

    // ---- #9/#10 Linden trees and bushes ---------------------------------------------------------------------------------------
    [Fact]
    public void A_Linden_bush_on_the_Morris_side_of_the_border_blocks_the_leg_that_walked_into_it()
    {
        // 16:15:17-22: Ahern -> Morris over the border, ended on a bush at Morris <40.3,249.1> (z 43.6-43.8, planned 41.7);
        // no ordinary prim within 5 m in the scene export: a Linden plant (PCode NewTree), which roam never read
        var bush = Program.RoamPlantObstacle(PCode.NewTree, new Vector3(40.3f, 249.1f, 41.7f), new Vector3(2f, 2f, 2f));
        Assert.NotNull(bush);
        var a = G(Ahern, 40.3f, 10f); var b = G(Morris, 40.3f, 236f);
        Assert.True(Program.RoamWalkHitsObstacle(Regions(Flat(Ahern, 41.7f), Flat(Morris, 41.7f, new[] { bush.Value })), a, b, 42.6f));
        Assert.False(Program.RoamWalkHitsObstacle(Regions(Flat(Ahern, 41.7f), Flat(Morris, 41.7f)), a, b, 42.6f));
        // a leg 2 m to the side passes it
        Assert.False(Program.RoamWalkHitsObstacle(Regions(Flat(Ahern, 41.7f), Flat(Morris, 41.7f, new[] { bush.Value })),
            G(Ahern, 42.8f, 10f), G(Morris, 42.8f, 236f), 42.6f));
        // Linden grass is phantom: never an obstacle; ordinary prims go through RoamPrimBounds
        Assert.Null(Program.RoamPlantObstacle(PCode.Grass, new Vector3(40, 249, 41.7f), new Vector3(10, 10, 0.8f)));
        Assert.Null(Program.RoamPlantObstacle(PCode.Prim, new Vector3(40, 249, 41.7f), Vector3.One));
    }

    [Fact]
    public void A_Linden_tree_blocks_from_its_base_to_its_top_and_not_its_whole_crown_width()
    {
        // 16:12:10-19 Morris -> Ahern, ended near Ahern <23.8,4.5>: a tree 6 m across the crown, 8 m high
        var tree = Program.RoamPlantObstacle(PCode.Tree, new Vector3(23.8f, 4.5f, 40.4f), new Vector3(6f, 6f, 8f))!.Value;
        Assert.True(Program.RoamObstacleBlocks(tree, 40.4f));
        Assert.Equal(3f, tree.X1 - tree.X0, 3);   // the trunk and lower branches: half the crown width
        var regs = Regions(Flat(Ahern, 40.4f, new[] { tree }), Flat(Morris, 40.4f));
        Assert.True(Program.RoamWalkHitsObstacle(regs, G(Morris, 23.8f, 240f), G(Ahern, 23.8f, 14f), 41.3f));
        Assert.False(Program.RoamStopClear(regs, G(Ahern, 23.8f, 6.6f).x, G(Ahern, 23.8f, 6.6f).y, 40.4f, 41.3f));
    }

    // ---- #13 starvation: the real footprint of turned walls ----------------------------------------------------------------------
    static Program.RoamObstacle DiagonalWall() =>
        Program.RoamPrimBounds(new Vector3(128f, 128f, 40.9f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4), new Vector3(20f, 0.3f, 3f));

    [Fact]
    public void A_wall_built_at_45_degrees_blocks_only_its_own_footprint_not_its_bounding_square()
    {
        var wall = DiagonalWall();
        Assert.True(wall.Hx >= 0);
        Assert.Equal(10f, wall.Hx, 2); Assert.Equal(0.15f, wall.Hy, 2);
        // its axis-aligned bounds are a 14 m square, as before
        Assert.Equal(128f - 7.18f, wall.X0, 1); Assert.Equal(128f + 7.18f, wall.X1, 1);
        var aabbOnly = new Program.RoamObstacle(wall.X0, wall.Y0, wall.X1, wall.Y1, wall.Bottom, wall.Top);
        // a stop 4.2 m from the wall, inside the square: refused before, fine now; one on the wall is still refused
        var obb = Regions(Flat(Ahern, 39.4f, new[] { wall })); var aabb = Regions(Flat(Ahern, 39.4f, new[] { aabbOnly }));
        var beside = G(Ahern, 131f, 125f); var on = G(Ahern, 129.5f, 129.2f);
        Assert.True(Program.RoamStopClear(obb, beside.x, beside.y, 39.4f, 40.4f));
        Assert.False(Program.RoamStopClear(aabb, beside.x, beside.y, 39.4f, 40.4f));
        Assert.False(Program.RoamStopClear(obb, on.x, on.y, 39.4f, 40.4f));
        // a walk crossing the square's corner but not the wall is clear; one through the wall is not
        Assert.Null(Program.RoamSegmentEntersBox(new(119f, 136f), new(121f, 138f), wall));
        Assert.NotNull(Program.RoamSegmentEntersBox(new(120f, 136f), new(136f, 120f), wall));
        // and the planner keeps more spots (planned from a stop 28 m west of the wall: spots beside it are now reachable)
        var nObb = Program.RoamSelectTargets(G(Ahern, 128f, 128f), 30f, 40.4f, obb, null, null, new(), keep: 500, from: G(Ahern, 100f, 128f)).Count;
        var nAabb = Program.RoamSelectTargets(G(Ahern, 128f, 128f), 30f, 40.4f, aabb, null, null, new(), keep: 500, from: G(Ahern, 100f, 128f)).Count;
        Assert.True(nObb > nAabb, $"OBB {nObb} vs AABB {nAabb}");
    }

    [Fact]
    public void The_clearance_reject_says_whether_it_was_an_object_or_a_step_in_the_ground()
    {
        var post = new Program.RoamObstacle(129.8f, 127.8f, 130.2f, 128.2f, 39.4f, 42f);
        var regs = Regions(Flat(Ahern, 39.4f, new[] { post }));
        var g = G(Ahern, 129.4f, 128f);
        Assert.Equal(Program.RoamRejWallClear, Program.RoamStopClearWhy(regs, g.x, g.y, 39.4f, 40.4f));
        var cliff = new Program.RoamRegionView(Ahern, 256, 256, 20f, (x, _) => x < 129f ? 39.4f : 41f, Array.Empty<Program.RoamPrim>(), (_, _) => true);
        var g2 = G(Ahern, 128.5f, 128f);
        Assert.Equal(Program.RoamRejStepClear, Program.RoamStopClearWhy(Regions(cliff), g2.x, g2.y, 39.4f, 40.4f));
        var g3 = G(Ahern, 100f, 128f);
        Assert.Null(Program.RoamStopClearWhy(Regions(cliff), g3.x, g3.y, 39.4f, 40.4f));
    }

    // ---- #9/#10 no stop on the border -------------------------------------------------------------------------------------------
    [Fact]
    public void No_stop_is_planned_within_3_m_of_a_region_border()
    {
        Assert.True(Program.RoamNearRegionBorder(40f, 2.9f, 256, 256));
        Assert.True(Program.RoamNearRegionBorder(253.5f, 100f, 256, 256));
        Assert.False(Program.RoamNearRegionBorder(40f, 3.1f, 256, 256));
        var regs = Regions(Flat(Ahern), Flat(Morris));
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(G(Ahern, 40f, 0f), 25f, 40.4f, regs, null, null, rej, keep: 500);
        Assert.True(rej.Get(Program.RoamRejBorder) > 0);
        Assert.NotEmpty(c);
        Assert.All(c, k => { var l = Program.RoamFromGlobal(k.Handle, k.X, k.Y); Assert.False(Program.RoamNearRegionBorder(l.X, l.Y, 256, 256)); });
    }

    // ---- #12 minimum leg and no repeats ------------------------------------------------------------------------------------------
    [Fact]
    public void The_planner_never_offers_a_stop_closer_than_the_minimum_leg()
    {
        var regs = Regions(Flat(Ahern));
        var from = G(Ahern, 128f, 128f);
        var c = Program.RoamSelectTargets(from, 40f, 40.4f, regs, null, null, new(), keep: 500, from: from);
        Assert.NotEmpty(c);
        Assert.All(c, k => Assert.True(Dist((k.X, k.Y), from) >= Program.RoamMinLegM));
    }

    [Fact]
    public void A_short_leg_is_never_the_fallback_when_few_spots_survive()
    {
        // 16:17 leg 9 was 6 m: the strict pass was empty (the far spots were recent) and the relaxed passes allowed 6 m
        var me = (0.0, 0.0);
        var near = new Program.RoamCandidate(7, 0, 40f, Ahern, 0, "");
        var farRecent = new Program.RoamCandidate(0, 20, 40f, Ahern, 0, "");
        var rnd = new Random(5);
        var recent = new List<(double, double)> { (0.0, 20.0) };
        for (int i = 0; i < 50; i++) Assert.Equal(1, Program.RoamChooseNext(new[] { near, farRecent }, me, recent, null, null, rnd, Program.RoamMinLegM));
        Assert.Equal(-1, Program.RoamChooseNext(new[] { near }, me, recent, null, null, rnd, Program.RoamMinLegM));
    }

    [Fact]
    public void A_stop_visited_earlier_this_session_is_used_again_only_when_nothing_else_is_left()
    {
        var me = (0.0, 0.0);
        var old = new Program.RoamCandidate(20, 0, 40f, Ahern, 0, "");
        var fresh = new Program.RoamCandidate(-25, 0, 40f, Ahern, 0, "");
        var visited = new List<(double, double)> { (20.0, 0.0) };
        var rnd = new Random(9);
        for (int i = 0; i < 50; i++)
            Assert.Equal(1, Program.RoamChooseNext(new[] { old, fresh }, me, null, null, null, rnd, Program.RoamMinLegM, visited: visited));
        Assert.Equal(0, Program.RoamChooseNext(new[] { old }, me, null, null, null, rnd, Program.RoamMinLegM, visited: visited));
    }

    // ---- #10 looks -------------------------------------------------------------------------------------------------------------------
    [Fact]
    public void Plain_objects_are_never_looked_at_and_mild_ones_only_briefly()
    {
        var me = new Vector3(100, 100, 40);
        var plain = new Program.RoamPoi(UUID.Random(), "Object", new Vector3(105, 100, 40), 0.4f, false);
        var rnd = new Random(1);
        for (int i = 0; i < 50; i++) Assert.Null(Program.RoamPickLookTarget(new[] { plain }, null, me, rnd, avatarChance: 0));
        var mild = new Program.RoamPoi(UUID.Random(), "bench", new Vector3(105, 100, 40), 1.5f, false);
        var feature = new Program.RoamPoi(UUID.Random(), "fountain", new Vector3(106, 100, 40), 3f, false);
        Assert.NotNull(Program.RoamPickLookTarget(new[] { plain, mild }, null, me, rnd, avatarChance: 0));
        Assert.Equal(Program.RoamLookPlainMaxS, Program.RoamLookHoldS(mild, 25));
        Assert.Equal(25, Program.RoamLookHoldS(feature, 25));
        Assert.Equal(5, Program.RoamLookHoldS(new Program.RoamPoi(UUID.Random(), "Someone", me, 1f, true), 25));
    }
}
