using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-11-30 David in Xaara: "why did you choose to stop there?" (17:35:12, a plain spot at (47.1,147.8), then "nothing of
// interest within 15 m") -> stops only near a point of interest; and 17:40:04, leg 7 from <52.9,142.5> to <59.1,153.8>
// walked me straight into him while he followed me -> never a leg or a step through a person.
public class RoamPoiAndAvatarPathTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong Xaara = H(639, 1043);
    static (double x, double y) G(float x, float y) => Program.RoamToGlobal(Xaara, x, y);
    static Dictionary<ulong, Program.RoamRegionView> Flat() => new()
    {
        [Xaara] = new(Xaara, 256, 256, 10f, (_, _) => 20.28f, Array.Empty<Program.RoamPrim>(), (_, _) => true),
    };
    static Program.RoamStopPoi Poi(float x, float y, float z, string name, string kind, float it = 2.2f) =>
        new(G(x, y).x, G(x, y).y, z, name, kind, it, UUID.Random());

    // ---- stops near a point of interest only --------------------------------------------------------------------------
    [Fact]
    public void Live_17_35_Xaara_every_stop_is_near_a_point_of_interest_and_the_plain_spot_is_gone()
    {
        var pois = new[] { Poi(71f, 121f, 21f, "Xaara welcome board", Program.RoamPoiSign), Poi(65f, 104f, 20.5f, "LOVE - WITCH SKULL GARDEN DECOR 1", Program.RoamPoiFeature) };
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(G(57.1f, 115.8f), 40f, 21.2f, Flat(), null, null, rej, keep: 500, pois: pois);
        Assert.NotEmpty(c);
        foreach (var k in c)
        {
            Assert.NotNull(k.Poi);
            Assert.InRange(Program.RoamBestStopPoi(pois, k.X, k.Y, k.Z)!.Value.dist, Program.RoamPoiNearMinM, Program.RoamPoiNearMaxM);
        }
        var plain = G(47.1f, 147.8f);
        Assert.DoesNotContain(c, k => Math.Abs(k.X - plain.x) < 3 && Math.Abs(k.Y - plain.y) < 3);
        Assert.True(rej.Get(Program.RoamRejNoPoi) > 0);
        Assert.Equal(rej.Considered, rej.Total + c.Count);
    }

    [Fact]
    public void No_points_of_interest_means_no_stops_never_a_blank_spot()
    {
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(G(128f, 128f), 40f, 21.2f, Flat(), null, null, rej, keep: 500, pois: Array.Empty<Program.RoamStopPoi>());
        Assert.Empty(c);
        Assert.Equal(rej.Considered, rej.Total);
        Assert.True(rej.Get(Program.RoamRejNoPoi) > 0);
        // the widening steps the live loop tries before it reports and stops
        Assert.Equal(new[] { 1f, 1.5f, 2f }, Program.RoamPoiWidenSteps);
    }

    [Fact]
    public void A_point_of_interest_out_of_a_natural_gaze_is_no_reason_for_a_stop()
    {
        var high = Poi(100f, 100f, 40f, "Tower sign", Program.RoamPoiSign);     // 20 m up, a few metres away: eyes rolled up
        Assert.Null(Program.RoamBestStopPoi(new[] { high }, G(104f, 100f).x, G(104f, 100f).y, 20.28f));
        var low = Poi(100f, 100f, 21f, "Info board", Program.RoamPoiSign);
        var hit = Program.RoamBestStopPoi(new[] { high, low }, G(104f, 100f).x, G(104f, 100f).y, 20.28f);
        Assert.Equal("Info board", hit!.Value.poi.Name);
        Assert.Equal(4f, hit.Value.dist, 2);
        // too close or too far
        Assert.Null(Program.RoamBestStopPoi(new[] { low }, G(101f, 100f).x, G(101f, 100f).y, 20.28f));
        Assert.Null(Program.RoamBestStopPoi(new[] { low }, G(110f, 100f).x, G(110f, 100f).y, 20.28f));
        // a gathering has no known height: no gaze check
        var g = new Program.RoamStopPoi(G(100f, 100f).x, G(100f, 100f).y, float.NaN, "3 people", Program.RoamPoiGathering, 1.6f);
        Assert.NotNull(Program.RoamBestStopPoi(new[] { g }, G(105f, 100f).x, G(105f, 100f).y, 20.28f));
        // most interesting wins, then nearest
        var a = Poi(100f, 104f, 21f, "Fountain", Program.RoamPoiFeature, 2.3f);
        Assert.Equal("Fountain", Program.RoamBestStopPoi(new[] { low with { Interest = 2.1f }, a }, G(104f, 100f).x, G(104f, 100f).y, 20.28f)!.Value.poi.Name);
    }

    [Fact]
    public void Kinds_of_points_of_interest()
    {
        var size = new Vector3(1, 1, 1);
        Assert.Equal((Program.RoamPoiSeat, Program.RoamSeatPoiInterest), Program.RoamStopPoiOf("Xaara Sky Classroom Cushion", size, false));
        Assert.Null(Program.RoamStopPoiOf("Xaara Sky Classroom Cushion", size, adultSeat: true));
        Assert.Equal(Program.RoamPoiSign, Program.RoamStopPoiOf("Xaara welcome board", new Vector3(2, 0.1f, 1), false)?.kind);
        Assert.Equal(Program.RoamPoiFeature, Program.RoamStopPoiOf("Fountain", new Vector3(3, 3, 2), false)?.kind);
        Assert.Null(Program.RoamStopPoiOf("Grass", new Vector3(2, 2, 0.5f), false));
        Assert.Null(Program.RoamStopPoiOf("Ceiling light", size, false));
        Assert.Null(Program.RoamStopPoiOf("Object", new Vector3(10, 10, 6), false));   // a big plain build: a glance, not a stop
        Assert.Null(Program.RoamStopPoiOf("half wall, darker", new Vector3(8, 0.2f, 3), false));
    }

    [Fact]
    public void Small_gatherings_count_crowds_and_lone_people_do_not()
    {
        Assert.Empty(Program.RoamGatherings(new[] { G(10, 10) }));
        var three = Program.RoamGatherings(new[] { G(100, 100), G(102, 100), G(101, 102) });
        Assert.Single(three);
        Assert.Equal(Program.RoamPoiGathering, three[0].Kind);
        Assert.True(float.IsNaN(three[0].Z));
        Assert.Equal("3 people", three[0].Name);
        var seven = Enumerable.Range(0, 7).Select(i => G(100 + i * 0.7f, 100)).ToList();
        Assert.Empty(Program.RoamGatherings(seven));   // an event crowd: roam keeps 20 m away, never a reason to go there
        var two = Program.RoamGatherings(new[] { G(50, 50), G(53, 50), G(150, 150), G(151, 151) });
        Assert.Equal(2, two.Count);
    }

    [Fact]
    public void Arrival_look_starts_with_what_the_stop_was_for()
    {
        var me = new Vector3(100, 100, 21.2f);
        var sign = new Program.RoamStopPoi(0, 0, 21.5f, "Info board", Program.RoamPoiSign, 2.2f, UUID.Random());
        var t = Program.RoamFirstLook(sign, new Vector3(105, 100, 21.5f), me, null);
        Assert.Equal("Info board", t!.Value.Name);
        Assert.False(t.Value.IsAvatar);
        Assert.Null(Program.RoamFirstLook(sign, new Vector3(105, 100, 21.5f), me, null, new[] { sign.Id }));   // no repeat of the last looks
        Assert.Null(Program.RoamFirstLook(sign, new Vector3(103, 100, 30f), me, null));    // above a natural gaze (+15 deg)
        Assert.Null(Program.RoamFirstLook(sign, new Vector3(120, 100, 21.5f), me, null));  // out of look range
        Assert.Null(Program.RoamFirstLook(null, new Vector3(105, 100, 21.5f), me, null));
        var g = new Program.RoamStopPoi(0, 0, float.NaN, "2 people", Program.RoamPoiGathering, 1.4f);
        var near = new Program.RoamPoi(UUID.Random(), "Ann", new Vector3(105, 101, 21.2f), 1f, true);
        var far = new Program.RoamPoi(UUID.Random(), "Bob", new Vector3(107, 100, 21.2f), 1f, true);
        var away = new Program.RoamPoi(UUID.Random(), "Cy", new Vector3(140, 100, 21.2f), 1f, true);
        Assert.Equal("Ann", Program.RoamFirstLook(g, new Vector3(106, 100, 21.2f), me, new[] { far, near, away })!.Value.Name);
        Assert.Null(Program.RoamFirstLook(g, new Vector3(106, 100, 21.2f), me, new[] { away }));
    }

    [Fact]
    public void Poi_summary_and_why_lines()
    {
        Assert.Equal("0 point(s) of interest", Program.RoamPoiSummary(Array.Empty<Program.RoamStopPoi>()));
        var l = new[] { Poi(1, 1, 0, "a", Program.RoamPoiFeature), Poi(1, 1, 0, "b", Program.RoamPoiFeature), Poi(1, 1, 0, "c", Program.RoamPoiSeat) };
        Assert.Equal("3 point(s) of interest (feature 2, seat 1)", Program.RoamPoiSummary(l));
        Assert.Equal("sign 'Info board' 4.5 m from the stop", Program.RoamPoiWhy(Poi(0, 0, 0, "Info board", Program.RoamPoiSign), 4.5f));
    }

    // ---- never walk into a person -------------------------------------------------------------------------------------
    static readonly (double x, double y) Me1740 = G(52.9f, 142.5f), Leg7 = G(59.1f, 153.8f);
    static (double x, double y) Along(float ahead, float side)
    {
        double dx = Leg7.x - Me1740.x, dy = Leg7.y - Me1740.y, l = Math.Sqrt(dx * dx + dy * dy), ux = dx / l, uy = dy / l;
        return (Me1740.x + ux * ahead - uy * side, Me1740.y + uy * ahead + ux * side);
    }
    static Program.RoamAvatarNear Av((double x, double y) p, string n = "David") => new(p.x, p.y, n);

    [Fact]
    public void Live_17_40_leg_7_through_David_following_me_is_seen()
    {
        var hit = Program.RoamAvatarInWay(Me1740, Leg7, new[] { Av(Along(1.4f, 0.3f)) });
        Assert.Equal("David", hit!.Value.av.Name);
        Assert.Equal(1.4f, hit.Value.ahead, 2);
        Assert.Equal(0.3f, hit.Value.side, 2);
        Assert.Null(Program.RoamAvatarInWay(Me1740, Leg7, new[] { Av(Along(1.4f, 1.5f)) }));   // beside the path
        Assert.Null(Program.RoamAvatarInWay(Me1740, Leg7, new[] { Av(Along(-1.2f, 0f)) }));    // behind me
        Assert.Null(Program.RoamAvatarInWay(Me1740, Leg7, new[] { Av(Along(20f, 0f)) }));      // past the end of the leg
        // while walking: only the next few metres
        Assert.Null(Program.RoamAvatarInWay(Me1740, Leg7, new[] { Av(Along(6f, 0f)) }, aheadM: Program.RoamAvatarAheadM));
        Assert.NotNull(Program.RoamAvatarInWay(Me1740, Leg7, new[] { Av(Along(2.5f, -0.5f)) }, aheadM: Program.RoamAvatarAheadM));
        // the nearest one is reported
        Assert.Equal("Ann", Program.RoamAvatarInWay(Me1740, Leg7, new[] { Av(Along(5f, 0f)), Av(Along(2f, 0.2f), "Ann") })!.Value.av.Name);
    }

    [Fact]
    public void A_leg_through_someone_is_never_picked_and_is_reported()
    {
        static Program.RoamCandidate C((double x, double y) p) => new(p.x, p.y, 20.28f, Xaara, 10f, "score=10.0 z=20.28 poi");
        var through = C(Leg7);
        var clear = C(G(52.9f - 13f, 142.5f));   // west, away from him
        var david = new[] { Av(Along(1.4f, 0.3f)) };
        var r = new Random(7);
        for (int i = 0; i < 50; i++)
        {
            var blocked = new List<(int cand, Program.RoamAvatarNear av, float ahead)>();
            Assert.Equal(1, Program.RoamChooseNext(new[] { through, clear }, Me1740, null, null, null, r, 12f, pathAvatars: david, blockedByAvatar: blocked));
            Assert.Single(blocked);
            Assert.Equal(0, blocked[0].cand);
            Assert.Equal("David", blocked[0].av.Name);
        }
        // every leg through someone: no pick (the live loop waits for them to move, then plans again)
        Assert.Equal(-1, Program.RoamChooseNext(new[] { through }, Me1740, null, null, null, r, 12f, pathAvatars: david));
        // without anyone in the way the same leg is fine
        Assert.Equal(0, Program.RoamChooseNext(new[] { through }, Me1740, null, null, null, r, 12f, pathAvatars: Array.Empty<Program.RoamAvatarNear>()));
    }

    [Fact]
    public void Only_people_at_my_level_count_for_the_path_David_included()
    {
        var l = Program.RoamAvatarsAtMyLevel(new[] { (1.0, 2.0, 21.0f, "David"), (3.0, 4.0, 30f, "Upstairs"), (5.0, 6.0, 19.5f, (string)null) }, 21.2f);
        Assert.Equal(new[] { "David", "?" }, l.Select(a => a.Name).ToArray());
    }
}
