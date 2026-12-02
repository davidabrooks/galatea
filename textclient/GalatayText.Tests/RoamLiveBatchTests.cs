using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-11-30 17:01-17:12 live roam after the PR 504-507 deploy (roam-issues.md #14-#16), David watching:
// slow legs and "no progress" stops at region borders; eyes rolled up at a 'Ceiling light' in Bonifacio; a roam that
// stopped at its start in Xaara (access=group parcel she stood in) while the reply said "roam on"; avoid event crowds;
// collisions and the sim's own numbers in the log.
public class RoamLiveBatchTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong Morris = H(997, 1001), Bonifacio = H(996, 1001);
    static (double x, double y) G(ulong h, float x, float y) => Program.RoamToGlobal(h, x, y);
    static Program.RoamRegionView Flat(ulong h) =>
        new(h, 256, 256, 20f, (_, _) => 39.4f, Array.Empty<Program.RoamPrim>(), (_, _) => true);

    // ---- #15 the border stalls ------------------------------------------------------------------------------------------
    [Fact]
    public void Waiting_past_a_border_for_the_hand_over_is_not_a_stall_for_a_few_seconds()
    {
        // 17:03:18 Morris <-0.7,232.3> and 17:03:23 Bonifacio <256.8,228.2>: stopped, then handed over within a second
        Assert.True(Program.PilotPastBorder(new Vector3(-0.7f, 232.3f, 40f)));
        Assert.True(Program.PilotPastBorder(new Vector3(256.8f, 228.2f, 40f)));
        Assert.True(Program.PilotPastBorder(new Vector3(16.6f, 256.4f, 40f)));
        Assert.False(Program.PilotPastBorder(new Vector3(252.6f, 240.3f, 40f)));
        Assert.True(Program.PilotHoldForBorder(true, 2.0));
        Assert.False(Program.PilotHoldForBorder(true, Program.PilotBorderHoldS + 0.1));
        Assert.False(Program.PilotHoldForBorder(false, 0));
        // the loop resets the no-progress clock while held: 3 s on the line, then the hand-over, then walking on
        var core = new PilotCore(1f, 0);
        var target = G(Bonifacio, 245f, 232f); var me = G(Morris, -0.7f, 232.3f);
        for (double t = 0; t <= 3.0; t += 0.1)
        {
            if (Program.PilotHoldForBorder(true, t)) core.Reset(t);
            Assert.Equal(PilotPhase.Walk, core.Step(t, me, 40f, target, 40f, MathF.PI).Phase);
        }
        // without the hold the same 3 s on the line is a stall
        var bare = new PilotCore(1f, 0);
        var phases = Enumerable.Range(0, 31).Select(i => bare.Step(i * 0.1, me, 40f, target, 40f, MathF.PI).Phase).ToList();
        Assert.Contains(PilotPhase.NoProgress, phases);
    }

    [Fact]
    public void A_slow_leg_is_flagged_with_its_speed()
    {
        Assert.True(Program.PilotSpeed(12.9f, 22).slow);              // leg 3: 12.9 m in 22 s, 0.6 m/s
        var fast = Program.PilotSpeed(6.2f, 2.0);                      // leg 4 in Bonifacio: ~3 m/s
        Assert.False(fast.slow); Assert.InRange(fast.mps, 3f, 3.2f);
        Assert.False(Program.PilotSpeed(1f, 1).slow);                  // too short to judge
        Assert.Contains("magnitude 2.5", Program.CollisionLine("Bump", "Someone Resident", UUID.Zero, 2.5f, "Morris", new Vector3(8, 241, 40)));
        Assert.Contains("in Morris", Program.CollisionLine("Bump", "Someone Resident", UUID.Zero, 2.5f, "Morris", new Vector3(8, 241, 40)));
    }

    // ---- #14 eyes -----------------------------------------------------------------------------------------------------------
    [Fact]
    public void A_ceiling_fixture_over_her_head_is_never_a_look_target()
    {
        var me = new Vector3(252.6f, 240.3f, 40.2f);
        var ceiling = new Vector3(242.2f, 242.2f, 45.2f);              // 'Ceiling light', 17:03:44 and 17:05:40
        Assert.False(Program.RoamLookPitchOk(me, ceiling));
        Assert.Equal(0f, Program.RoamPoiInterest("Ceiling light", new Vector3(1, 1, 0.3f)));
        // 2026-12-02 Xaara retest (David): lamps and lights are plain fixtures now, no longer looks
        Assert.True(Program.RoamPoiInterest("Landscaping lighting", new Vector3(1, 1, 0.5f)) < Program.RoamLookMinInterest);
        Assert.True(Program.RoamLookPitchOk(new Vector3(8.5f, 241.5f, 40.3f), new Vector3(8.2f, 236.6f, 39.6f)));   // 'Landscaping lighting'
        var pois = new[] { new Program.RoamPoi(UUID.Random(), "Lamp post", ceiling, 2.5f, false) };
        Assert.Null(Program.RoamPickLookTarget(pois, null, me, new Random(1), avatarChance: 0));
    }

    [Fact]
    public void A_look_is_kept_in_global_metres_and_ends_when_the_region_changes()
    {
        var head = (x: 255228.6, y: 256496.3, z: 40.9f);              // Bonifacio <252.6,240.3> + 0.7 m
        var target = (x: 255218.2, y: 256498.2, z: 45.2f);
        var c = Program.ClampToHeadGlobal(head, target, 1.5f);
        double d = Math.Sqrt((c.x - head.x) * (c.x - head.x) + (c.y - head.y) * (c.y - head.y) + (c.z - head.z) * (c.z - head.z));
        Assert.Equal(1.5, d, 3);
        Assert.True(c.x < head.x);                                     // toward the target (west), never 256 m off
        Assert.True(Program.RoamLookStillValid(Bonifacio, Bonifacio, (target.x, target.y), (head.x, head.y)));
        Assert.False(Program.RoamLookStillValid(Bonifacio, Morris, (target.x, target.y), (head.x, head.y)));
        Assert.False(Program.RoamLookStillValid(Bonifacio, Bonifacio, (target.x, target.y), (head.x + 30, head.y)));
    }

    // ---- #16 crowds -------------------------------------------------------------------------------------------------------
    static List<(double x, double y)> Ring(ulong h, float cx, float cy, int n, float r = 5f) =>
        Enumerable.Range(0, n).Select(i => G(h, cx + r * MathF.Cos(i * 2 * MathF.PI / n), cy + r * MathF.Sin(i * 2 * MathF.PI / n))).ToList();

    [Fact]
    public void Six_or_more_avatars_together_are_a_crowd_and_a_small_group_is_not()
    {
        Assert.Empty(Program.RoamCrowds(Ring(Morris, 150, 128, 5)));
        var crowd = Program.RoamCrowds(Ring(Morris, 150, 128, 8));
        Assert.Single(crowd);
        Assert.Equal(8, crowd[0].Count);
        var c = G(Morris, 150, 128);
        Assert.Equal(c.x, crowd[0].X, 1); Assert.Equal(c.y, crowd[0].Y, 1);
        // spread out (25 m apart): not a crowd
        Assert.Empty(Program.RoamCrowds(Enumerable.Range(0, 8).Select(i => G(Morris, 20 + i * 25f, 128)).ToList()));
    }

    [Fact]
    public void No_stop_or_path_near_a_crowd_but_walking_away_from_one_is_fine()
    {
        var crowds = Program.RoamCrowds(Ring(Morris, 150, 128, 8));
        Assert.True(Program.RoamNearCrowd(crowds, G(Morris, 100, 128), G(Morris, 160, 135)));    // stop beside it
        Assert.True(Program.RoamNearCrowd(crowds, G(Morris, 120, 128), G(Morris, 180, 128)));    // path through it
        Assert.False(Program.RoamNearCrowd(crowds, G(Morris, 100, 100), G(Morris, 100, 140)));   // far off
        Assert.False(Program.RoamNearCrowd(crowds, G(Morris, 145, 128), G(Morris, 110, 128)));   // leaving it
        var rej = new Program.RoamRejectCounts();
        var cands = Program.RoamSelectTargets(G(Morris, 128, 128), 40f, 40.3f, new Dictionary<ulong, Program.RoamRegionView> { [Morris] = Flat(Morris) },
            null, null, rej, keep: 500, crowds: crowds);
        Assert.True(rej.Get(Program.RoamRejCrowd) > 0);
        Assert.NotEmpty(cands);
        Assert.All(cands, k => Assert.False(Program.RoamNearCrowd(crowds, G(Morris, 128, 128), (k.X, k.Y))));
    }

    // ---- #16 restricted parcels ---------------------------------------------------------------------------------------------
    [Fact]
    public void A_group_only_parcel_is_allowed_when_she_is_in_it_or_in_its_group()
    {
        Assert.True(Program.RoamParcelAllowsEntry(true, false, false, false));                              // public
        Assert.False(Program.RoamParcelAllowsEntry(true, true, false, false));                              // Xaara Community, outside
        Assert.True(Program.RoamParcelAllowsEntry(true, true, false, false, standingInIt: true));          // 17:09 Xaara: she stood in it
        Assert.True(Program.RoamParcelAllowsEntry(true, true, false, false, inGroup: true));
        Assert.False(Program.RoamParcelAllowsEntry(true, false, true, false, inGroup: true));              // access list only
        Assert.False(Program.RoamParcelAllowsEntry(true, false, false, true));                              // banned
        Assert.True(Program.RoamParcelAllowsEntry(false, true, true, true));                               // unknown: not refused
    }
}
