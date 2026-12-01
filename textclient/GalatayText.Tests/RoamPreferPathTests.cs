using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-12-01 David in Xaara: walked off the path onto the hillside for meadow/flower decor; sat on an invisible
// 'Xaara Sky Classroom Cushion'; stopped and bumped a follower; walked through the phantom 'JACK AND THE OLD JAIL CART'.
public class RoamPreferPathTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong Xaara = H(639, 1043);
    static (double x, double y) G(float x, float y) => Program.RoamToGlobal(Xaara, x, y);
    static float Dist((double x, double y) a, (double x, double y) b) =>
        (float)Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));

    static Program.RoamStopPoi Poi(float x, float y, float z, string name, string kind, float it = 2.2f, float radius = 0) =>
        new(G(x, y).x, G(x, y).y, z, name, kind, it, UUID.Random(), radius);

    static Dictionary<ulong, Program.RoamRegionView> Region(
        Func<float, float, float?> terrain, IReadOnlyList<Program.RoamPrim> prims = null,
        IReadOnlyList<Program.RoamObstacle> obstacles = null) => new()
    {
        [Xaara] = new(Xaara, 256, 256, 10f, terrain, prims ?? Array.Empty<Program.RoamPrim>(), (_, _) => true, obstacles),
    };

    static Primitive.TextureEntry Te(float a)
    {
        var te = new Primitive.TextureEntry(UUID.Random());
        te.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, a);
        return te;
    }

    // ---- landscaping is not a stop reason -------------------------------------------------------
    [Fact]
    public void Landscaping_names_are_not_stop_reasons_but_a_sign_or_seat_still_is()
    {
        var size = new Vector3(2, 2, 0.5f);
        Assert.True(Program.RoamIsLandscapingName("[WaM] Grass Meadow - 1"));
        Assert.True(Program.RoamIsLandscapingName("~AB~ Meadow Flowers 4 ~ Full Perm Mesh"));
        Assert.True(Program.RoamIsLandscapingName("Heart - WW - Alder Tree - Mature1"));
        Assert.Null(Program.RoamStopPoiOf("[WaM] Grass Meadow - 1", size, false));
        Assert.Null(Program.RoamStopPoiOf("~AB~ Meadow Flowers 4 ~ Full Perm Mesh", size, false));
        Assert.Null(Program.RoamStopPoiOf("~AB~ Meadow Flowers 2 ~ Full Perm Mesh", new Vector3(3, 3, 1), false));
        Assert.Equal(Program.RoamPoiSign, Program.RoamStopPoiOf("FESTIVAL SIGN - Racing The Plaza", new Vector3(2, 0.1f, 1), false)?.kind);
        Assert.Equal((Program.RoamPoiSeat, Program.RoamSeatPoiInterest), Program.RoamStopPoiOf("Xaara Sky Classroom Cushion", new Vector3(1, 1, 0.2f), false));
        Assert.Equal(Program.RoamPoiFeature, Program.RoamStopPoiOf("Fountain", new Vector3(3, 3, 2), false)?.kind);
        // a named garden decor piece stays a feature (David already used this as a stop reason)
        Assert.Equal(Program.RoamPoiFeature, Program.RoamStopPoiOf("LOVE - WITCH SKULL GARDEN DECOR 1", new Vector3(2, 2, 2), false)?.kind);
    }

    // ---- 08:49 hillside: path/plaza preferred, meadow flowers are not a reason to leave it ------
    [Fact]
    public void Live_08_49_Xaara_hillside_stops_stay_on_the_path_not_on_meadow_flowers()
    {
        // path / plaza prim around her 08:49 spot; bare terrain at 20.28 off the path (the hillside)
        var path = new Program.RoamPrim(60f, 140f, 100f, 147f, 21.7f);
        float? Terrain(float x, float y) => 20.28f;
        var regs = Region(Terrain, new[] { path });
        var flowers = Poi(71.3f, 147.2f, 20.5f, "~AB~ Meadow Flowers 4 ~ Full Perm Mesh", Program.RoamPoiFeature);
        var meadow = Poi(75.1f, 148.3f, 20.5f, "[WaM] Grass Meadow - 1", Program.RoamPoiFeature);
        Assert.Null(Program.RoamStopPoiOf(flowers.Name, new Vector3(2, 2, 0.5f), false));
        Assert.Null(Program.RoamStopPoiOf(meadow.Name, new Vector3(4, 4, 0.5f), false));

        var sign = Poi(92f, 144f, 22f, "FESTIVAL SIGN - Racing The Plaza", Program.RoamPoiSign, radius: 0.5f);
        var statue = Poi(75f, 165f, 21f, "Relay Statue", Program.RoamPoiFeature, radius: 0.8f); // off the path, on the hillside, > 12 m away
        var start = G(74.5f, 145.2f);
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(start, 40f, 22.6f, regs, null, null, rej, keep: 500, pois: new[] { flowers, meadow, sign, statue }, from: start);
        Assert.NotEmpty(c);
        Assert.DoesNotContain(c, k => k.Poi?.Name.Contains("Meadow", StringComparison.OrdinalIgnoreCase) == true
                                   || k.Poi?.Name.Contains("Flower", StringComparison.OrdinalIgnoreCase) == true);
        // with a sign on the path and a statue on the hillside, the best scores stay on the prim floor
        var top = c.OrderByDescending(k => k.Score).Take(8).ToList();
        Assert.Contains(top, k => k.Poi?.Name.Contains("SIGN", StringComparison.OrdinalIgnoreCase) == true && k.Why.Contains("floor"));
        Assert.True(top.Count(k => k.Why.Contains("floor")) >= top.Count(k => k.Poi?.Name == "Relay Statue"),
            "path/plaza floors should outrank or at least match hillside statue stops among the top scores");
    }

    [Fact]
    public void A_prim_floor_and_flat_surface_score_higher_than_a_sloped_hillside()
    {
        Assert.True(Program.RoamSurfaceScore(0f, 0f, onPrim: true) > Program.RoamSurfaceScore(0.2f, 1.4f, onPrim: false));
        Assert.True(Program.RoamSupportIsPrim(75f, 145f, 20.28f, 22.6f, new[] { new Program.RoamPrim(60f, 140f, 90f, 147f, 21.7f) }));
        Assert.False(Program.RoamSupportIsPrim(75f, 155f, 20.28f, 22.6f, new[] { new Program.RoamPrim(60f, 140f, 90f, 147f, 21.7f) }));
    }

    // ---- invisible / tiny / buried / sit-target cushions ----------------------------------------
    [Fact]
    public void Invisible_tiny_or_buried_cushions_are_not_seen_and_not_a_sit()
    {
        var teClear = Te(0f);
        var teSolid = Te(1f);
        var cushion = new Vector3(0.8f, 0.8f, 0.15f);
        var pos = new Vector3(54.1f, 154.9f, 20.1f);   // live sit target at 08:58
        const float terrain = 20.28f;
        Assert.True(Program.RoamTexturesFullyTransparent(teClear));
        Assert.False(Program.RoamTexturesFullyTransparent(teSolid));
        Assert.False(Program.RoamTexturesFullyTransparent(null));
        Assert.True(Program.RoamPrimMostlyBuried(pos, cushion, terrain));
        Assert.True(Program.RoamPrimUnseen(cushion, pos, terrain, teClear));
        Assert.True(Program.RoamPrimUnseen(cushion, pos, terrain, teSolid)); // buried even if opaque
        Assert.True(Program.RoamPrimTooSmall(new Vector3(0.1f, 0.1f, 0.05f)));
        Assert.True(Program.RoamPrimUnseen(new Vector3(0.1f, 0.1f, 0.05f), new Vector3(54, 155, 21), 20.28f, teSolid));
        // a thin ClickAction.Sit pad is a pure sit-target, even if it's above the ground and opaque
        Assert.True(Program.RoamPrimUnseen(new Vector3(1f, 1f, 0.04f), new Vector3(54, 155, 21f), 20.28f, teSolid, clickSit: true));
        // a real visible bench is still a seat
        var bench = new Vector3(1.2f, 0.6f, 0.8f);
        Assert.False(Program.RoamPrimUnseen(bench, new Vector3(54, 155, 21.2f), 20.28f, teSolid));
        Assert.False(Program.RoamSeatPrimsVisible(new[] { (cushion, pos, terrain, teClear, true) }));
        Assert.True(Program.RoamSeatPrimsVisible(new[] { (bench, new Vector3(54, 155, 21.2f), 20.28f, teSolid, false) }));
        // a visible mesh plus an invisible sit pad: the seat (linkset) is still visible
        Assert.True(Program.RoamSeatPrimsVisible(new[]
        {
            (cushion, pos, terrain, teClear, true),
            (bench, new Vector3(54, 155, 21.2f), 20.28f, teSolid, false),
        }));
        Assert.Equal("not visible", Program.RoamSeatSkipReason(
            new Program.RoamSeatSeen(UUID.Random(), "Xaara Sky Classroom Cushion", pos, false, false, 20, 2, true, true, false)));
    }

    [Fact]
    public void Bugged_pose_and_seat_check_know_when_the_seat_is_invisible()
    {
        Assert.Equal(SeatAdjust.InvisibleSeatReason, SeatAdjust.BuggedReason(21.1, 1.566, new SeatAdjust.BoxZ(20.0, 20.2), null, true, seatVisible: false));
        Assert.True(SeatAdjust.IsInvisibleSeatReason(SeatAdjust.InvisibleSeatReason));
        Assert.False(SeatAdjust.IsInvisibleSeatReason("floating: her lowest point is 0.40 m above the top of the furniture"));
        Assert.Null(SeatAdjust.BuggedReason(21.1, 1.566, new SeatAdjust.BoxZ(20.0, 21.5), null, true, seatVisible: true));
        var v = Hover.SeatCheckVerdict(0.01, seatVisible: false);
        Assert.Contains("invisible", v, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AVsitter", v);
        Assert.StartsWith("hips on the seat", Hover.SeatCheckVerdict(0.01, seatVisible: true));
    }

    // ---- 08:55 jail cart: path must not go through the POI, including phantom decor -------------
    [Fact]
    public void Live_08_55_Xaara_leg_does_not_path_through_the_jail_cart()
    {
        // leg 10 at 08:55:59: <74.8,167.7,22.9> -> <71.9,135.4,20.9> for the cart at ~<71.9,140.1,22.3>
        var start = G(74.8f, 167.7f);
        var far = G(71.9f, 135.4f);
        var cart = Poi(71.9f, 140.1f, 22.3f, "LOVE - JACK AND THE OLD JAIL CART", Program.RoamPoiFeature, radius: 0.8f);
        Assert.True(Program.RoamPathHitsPoi(start, far, cart));
        var side = G(76.5f, 140.1f); // east of the cart, outside its radius, in the 1.5-4 m ring
        Assert.InRange(Dist(side, G(71.9f, 140.1f)), Program.RoamPoiStopMinM(cart), Program.RoamPoiStopMaxM(cart));
        Assert.False(Program.RoamPathHitsPoi(start, side, cart));

        var box = Program.RoamPrimBounds(new Vector3(71.9f, 140.1f, 22.3f), Quaternion.Identity, new Vector3(2.4f, 1.6f, 2f));
        var regs = Region((_, _) => 20.91f, obstacles: new[] { box });
        var a = new Vector2(74.8f, 167.7f); var b = new Vector2(71.9f, 135.4f);
        Assert.NotNull(Program.RoamSegmentEntersBox(a, b, box, Program.RoamPathClearM));
        Assert.True(Program.RoamWalkHitsObstacle(regs, start, far, 22.9f, grow: Program.RoamPathClearM));

        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(start, 40f, 22.9f, Region((_, _) => 20.91f), null, null, rej, keep: 500, pois: new[] { cart }, from: start);
        Assert.True(rej.Get(Program.RoamRejPathPoi) > 0);
        Assert.DoesNotContain(c, k => Program.RoamPathHitsPoi(start, (k.X, k.Y), k.Poi!.Value));
        // a side approach remains available
        Assert.Contains(c, k => Dist((k.X, k.Y), G(71.9f, 140.1f)) <= Program.RoamPoiStopMaxM(cart) + 0.2f);
    }

    // ---- follower: ease the stop, never step into them, never pick a leg through them -----------
    [Fact]
    public void A_follower_close_behind_eases_the_stop_and_blocks_a_step_or_leg_through_them()
    {
        var me = G(80f, 150f);
        var came = G(80f, 140f); // arrived walking north, so south is behind
        var david = new Program.RoamAvatarNear(G(80f, 148.4f).x, G(80f, 148.4f).y, "David"); // 1.6 m behind
        Assert.True(Program.RoamIsBehind(me, came, (david.X, david.Y)));
        Assert.True(Program.RoamSomeoneBehind(me, came, new[] { david }));
        Assert.True(Program.RoamIsFollower(me, came, (david.X, david.Y)));
        Assert.True(Program.RoamMovingWith(G(80f, 139f), me, G(80f, 137.4f), (david.X, david.Y)));
        Assert.False(Program.RoamIsBehind(me, came, G(80f, 160f))); // ahead

        var arrived = new PilotCmd(PilotPhase.Arrived, 0, false, false, 0.4f, 0.4f);
        var stillMoving = Program.PilotEaseForFollower(arrived, someoneBehind: true, speedMps: 2.5f, stopDist: 1f);
        Assert.Equal(PilotPhase.Walk, stillMoving.Phase);
        Assert.False(stillMoving.AtPos);
        Assert.False(stillMoving.FastAt);
        var settled = Program.PilotEaseForFollower(arrived, someoneBehind: true, speedMps: 0.1f, stopDist: 1f);
        Assert.Equal(PilotPhase.Arrived, settled.Phase);
        Assert.Equal(PilotPhase.Arrived, Program.PilotEaseForFollower(arrived, someoneBehind: false, speedMps: 2.5f, stopDist: 1f).Phase);

        var back = G(80f, 148.5f);
        Assert.True(Program.RoamStepBackBlocked(me, back, new[] { david }));
        Assert.False(Program.RoamStepBackBlocked(me, G(90f, 150f), new[] { david }));

        // next leg straight back through him is never picked
        var through = new Program.RoamCandidate(came.x, came.y, 20.28f, Xaara, 10f, "score=10 poi");
        var clear = new Program.RoamCandidate(G(95f, 150f).x, G(95f, 150f).y, 20.28f, Xaara, 9f, "score=9 poi");
        var blocked = new List<(int cand, Program.RoamAvatarNear av, float ahead)>();
        var r = new Random(3);
        for (int i = 0; i < 30; i++)
        {
            blocked.Clear();
            Assert.Equal(1, Program.RoamChooseNext(new[] { through, clear }, me, null, null, null, r, 12f, cameFrom: came, pathAvatars: new[] { david }, blockedByAvatar: blocked));
        }
        Assert.True(Program.RoamIsReversal(came, me, (through.X, through.Y)));
        Assert.False(Program.RoamIsReversal(came, me, (clear.X, clear.Y)));
    }
}
