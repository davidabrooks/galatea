using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-11-30 David, live roam Ahern -> Morris at 15:38: "you got stuck on a hill". The walk logged six sub-legs of
// 7.0, 11.9, 11.9, 8.1, 3.3 and 0.8 m: the last three were stop-start stutter steps on the Morris hill right after the
// crossing. The roam log then said "256.2 m from the spot" though she stood 0.4 m from it.
public class RoamSlopeStallTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static float HD(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Y - b.Y).Length();

    // replays WalkPath's split: before every piece, what is left is re-split evenly from where she stands
    static List<float> SubLegLengths(Vector3 start, Vector3 to, float shortfallM)
    {
        var lengths = new List<float>();
        var from = start;
        for (int guard = 0; guard < 50; guard++)
        {
            int left = Program.SubLegPiecesLeft(HD(from, to));
            var sub = left == 1 ? to : Program.NextSubLegPoint(from, to, left);
            float len = HD(from, sub);
            lengths.Add(len);
            if (left == 1) break;
            // the walker calls a sub-leg arrived up to ~1 m short; she continues from where she really stands
            from = len > shortfallM ? sub - (sub - from) * (shortfallM / len) : sub;
        }
        return lengths;
    }

    [Fact]
    public void A_long_roam_walk_splits_into_even_legs_with_no_stutter_steps_at_the_end()
    {
        // the live 15:37:53 walk: <3.7,22.9> to <33.5,-6.4> in Ahern's frame (42 m).
        // §3 (2026-12-11): the piece cap is 32 m now, so this walk is two even pieces. The properties the
        // 2026-11-30 fix actually bought — even lengths, no 0.8 m stutter steps at the end — still hold.
        var lengths = SubLegLengths(new Vector3(3.7f, 22.9f, 40.2f), new Vector3(33.5f, -6.4f, 40.2f), shortfallM: 1.0f);
        Assert.Equal(2, lengths.Count);
        Assert.All(lengths, l => Assert.InRange(l, 18.0f, 24.0f));   // was 7.0, 11.9, 11.9, 8.1, 3.3, 0.8 before the even split
    }

    [Fact]
    public void A_30m_walk_is_a_single_piece_when_every_leg_lands_on_its_point()
    {
        var lengths = SubLegLengths(new Vector3(0, 0, 0), new Vector3(30, 0, 0), shortfallM: 0f);
        Assert.Single(lengths);
        Assert.Equal(30f, lengths[0], 2);
    }

    [Fact]
    public void Grinding_on_a_slope_without_getting_closer_counts_as_stuck()
    {
        // she slides 0.6 m sideways over 4 s (so the old "barely moved" check stays quiet) but is no closer to the goal
        Assert.False(Program.WalkHorizStuck(movedHoriz: 0.6f, lookbackS: 4f));
        Assert.True(Program.WalkNoProgress(distAgo: 3.3f, distNow: 3.2f, lookbackS: 4f));
        // or she is pushed back down the hill
        Assert.True(Program.WalkNoProgress(distAgo: 3.3f, distNow: 3.6f, lookbackS: 4.5f));
    }

    [Fact]
    public void Walking_toward_the_goal_or_a_short_look_back_is_not_stuck()
    {
        Assert.False(Program.WalkNoProgress(distAgo: 8f, distNow: 3f, lookbackS: 4f));   // normal walking pace
        Assert.False(Program.WalkNoProgress(distAgo: 3.3f, distNow: 3.3f, lookbackS: 2.4f)); // the 2.4 s gap after a crossing is not yet a stall
    }

    [Fact]
    public void Arrival_distance_after_a_crossing_is_measured_globally()
    {
        // live 15:38:12: the spot was picked as <33.5,-6.4> in Ahern's frame; she stood at <33.1,249.8> in Morris (south of Ahern)
        ulong ahern = H(997, 1002), morris = H(997, 1001);
        var spot = Program.RoamToGlobal(ahern, 33.5f, -6.4f);
        float d = Program.RoamArrivalDistM(morris, new Vector3(33.1f, 249.8f, 41.1f), spot.x, spot.y);
        Assert.InRange(d, 0.3f, 0.6f);   // was logged as 256.2 m
        // same region: the plain local distance
        Assert.InRange(Program.RoamArrivalDistM(ahern, new Vector3(3.8f, 22.8f, 40.2f), Program.RoamToGlobal(ahern, 3.5f, 23.6f).x, Program.RoamToGlobal(ahern, 3.5f, 23.6f).y), 0.8f, 0.9f);
    }

    [Fact]
    public void A_spot_in_the_south_neighbor_takes_its_height_from_the_neighbors_own_terrain()
    {
        // Ahern flat at 39.4; Morris (south) rises toward its east. A Morris spot must read Morris's terrain at Morris-local
        // coordinates, never Ahern's terrain at a negative y.
        ulong ahern = H(997, 1002), morris = H(997, 1001);
        Func<float, float, float?> ahernT = (x, y) => x >= 0 && y >= 0 && x < 256 && y < 256 ? 39.4f : null;
        Func<float, float, float?> morrisT = (x, y) => x >= 0 && y >= 0 && x < 256 && y < 256 ? 39.4f + MathF.Max(0, x - 20f) * 0.1f : null;
        var views = new Dictionary<ulong, Program.RoamRegionView>
        {
            [ahern] = new(ahern, 256, 256, 0f, ahernT, new List<Program.RoamPrim>(), (x, y) => true),
            [morris] = new(morris, 256, 256, 0f, morrisT, new List<Program.RoamPrim>(), (x, y) => true),
        };
        var start = Program.RoamToGlobal(ahern, 7.5f, 9.6f);
        var cands = Program.RoamSelectTargets(start, 40f, 40.4f, views, new List<(double x, double y)>(), null, new Program.RoamRejectCounts(), keep: 200);
        var inMorris = cands.Where(c => c.Handle == morris).ToList();
        Assert.NotEmpty(inMorris);
        foreach (var c in inMorris)
        {
            var local = Program.RoamFromGlobal(morris, c.X, c.Y);
            Assert.InRange(c.Z, morrisT(local.X, local.Y)!.Value - 0.01f, morrisT(local.X, local.Y)!.Value + 0.01f);
        }
    }
}
