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
    static float D2((double x, double y) a, (double x, double y) b) => (float)Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));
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
        // 1.5-4 m from a point-sized object (2026-11-30: was 2.5-8 m)
        Assert.NotNull(Program.RoamBestStopPoi(new[] { low }, G(101.5f, 100f).x, G(101.5f, 100f).y, 20.28f));
        Assert.Null(Program.RoamBestStopPoi(new[] { low }, G(101.4f, 100f).x, G(101.4f, 100f).y, 20.28f));
        Assert.NotNull(Program.RoamBestStopPoi(new[] { low }, G(104f, 100f).x, G(104f, 100f).y, 20.28f));
        Assert.Null(Program.RoamBestStopPoi(new[] { low }, G(104.1f, 100f).x, G(104.1f, 100f).y, 20.28f));
        // too close or too far
        Assert.Null(Program.RoamBestStopPoi(new[] { low }, G(101f, 100f).x, G(101f, 100f).y, 20.28f));
        Assert.Null(Program.RoamBestStopPoi(new[] { low }, G(110f, 100f).x, G(110f, 100f).y, 20.28f));
        // a seat on the support at 1.5 m is a downward look; still a valid close visit (55° stop gaze)
        var bench = Poi(100f, 100f, 20.28f, "Park bench", Program.RoamPoiSeat);
        Assert.NotNull(Program.RoamBestStopPoi(new[] { bench }, G(101.5f, 100f).x, G(101.5f, 100f).y, 20.28f));
        // a gathering has no known height: no gaze check (5 m was inside the old 8 m max; keep it in range at 3 m)
        var g = new Program.RoamStopPoi(G(100f, 100f).x, G(100f, 100f).y, float.NaN, "3 people", Program.RoamPoiGathering, 1.6f);
        Assert.NotNull(Program.RoamBestStopPoi(new[] { g }, G(103f, 100f).x, G(103f, 100f).y, 20.28f));
        // most interesting wins, then nearest — both within 1.5-4 m
        var a = Poi(100f, 102f, 21f, "Fountain", Program.RoamPoiFeature, 2.3f);
        Assert.Equal("Fountain", Program.RoamBestStopPoi(new[] { low with { Interest = 2.1f }, a }, G(103f, 100f).x, G(103f, 100f).y, 20.28f)!.Value.poi.Name);
    }

    [Fact]
    public void A_big_object_is_visited_from_its_outside_not_from_1_5_m_inside_it()
    {
        Assert.Equal(2f, Program.RoamPoiRadiusM(new Vector3(4, 4, 2)), 3);   // a 4 m fountain
        Assert.Equal(0f, Program.RoamPoiRadiusM(new Vector3(0, 0, 1)), 3);
        var big = Poi(100f, 100f, 21f, "Fountain", Program.RoamPoiFeature) with { RadiusM = 2f };
        Assert.Equal(3.5f, Program.RoamPoiStopMinM(big), 3);
        Assert.Equal(6f, Program.RoamPoiStopMaxM(big), 3);
        // 1.5 m and 2 m from the centre are inside or on the object
        Assert.Null(Program.RoamBestStopPoi(new[] { big }, G(101.5f, 100f).x, G(101.5f, 100f).y, 20.28f));
        Assert.Null(Program.RoamBestStopPoi(new[] { big }, G(102f, 100f).x, G(102f, 100f).y, 20.28f));
        Assert.NotNull(Program.RoamBestStopPoi(new[] { big }, G(103.5f, 100f).x, G(103.5f, 100f).y, 20.28f));
        Assert.NotNull(Program.RoamBestStopPoi(new[] { big }, G(106f, 100f).x, G(106f, 100f).y, 20.28f));
        Assert.Null(Program.RoamBestStopPoi(new[] { big }, G(106.1f, 100f).x, G(106.1f, 100f).y, 20.28f));
    }

    [Fact]
    public void A_stop_is_never_within_a_metre_of_an_avatar()
    {
        var person = G(104f, 100f);   // 4 m east of the sign: on the outer ring
        Assert.True(Program.RoamStopTooCloseToAvatar(person.x, person.y, new[] { person }));
        Assert.False(Program.RoamStopTooCloseToAvatar(G(104f, 103f).x, G(104f, 103f).y, new[] { person }));
        var poi = Poi(100f, 100f, 21f, "Info board", Program.RoamPoiSign);
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(G(80f, 100f), 40f, 21.2f, Flat(), new[] { person }, null, rej, keep: 500, pois: new[] { poi });
        Assert.NotEmpty(c);
        Assert.All(c, k => Assert.True(D2((k.X, k.Y), person) >= Program.RoamStopAvatarClearM - 1e-3f));
        Assert.True(rej.Get(Program.RoamRejStopAvatar) > 0);
        Assert.Equal(rej.Considered, rej.Total + c.Count);
    }

    [Fact]
    public void Stops_are_found_on_the_1_5_to_4_m_ring_even_when_the_6_m_grid_misses_it()
    {
        // POI sits on a 6 m grid point: neighbours are 6 m away (outside the 4 m max), the point itself is 0 m (inside the min)
        var poi = Poi(146f, 128f, 21f, "Welcome sign", Program.RoamPoiSign);
        var start = G(128f, 128f);
        var samples = Program.RoamPoiStopSamples(poi, start, 40f);
        Assert.NotEmpty(samples);
        Assert.All(samples, s => Assert.InRange(D2(s, G(146f, 128f)), Program.RoamPoiNearMinM - 1e-3f, Program.RoamPoiNearMaxM + 1e-3f));
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(start, 40f, 21.2f, Flat(), null, null, rej, keep: 500, pois: new[] { poi });
        Assert.NotEmpty(c);
        Assert.All(c, k => Assert.InRange(k.PoiDistM, Program.RoamPoiNearMinM, Program.RoamPoiNearMaxM));
        // none of the kept stops is the 6 m grid point under the sign or 6 m away
        Assert.DoesNotContain(c, k => D2((k.X, k.Y), G(146f, 128f)) < 0.5f);
        Assert.DoesNotContain(c, k => Math.Abs(D2((k.X, k.Y), G(146f, 128f)) - 6f) < 0.05f);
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
        Assert.NotNull(Program.RoamFirstLook(sign, new Vector3(101.5f, 100, 21.5f), me, null));  // a 1.5 m stop can still look at it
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
