using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-12-01 David in Xaara: walked off the path onto the hillside for meadow/flower decor; sat on an invisible
// 'Xaara Sky Classroom Cushion'; stopped and bumped a follower; walked through the phantom 'JACK AND THE OLD JAIL CART'.
// Later the same day after that fix shipped: an invisible cushion was still the reason for a leg and a look; a stop
// landed past 'Kensington Pillar with sphere' and the look aimed at the root, not the sphere; then she walked into a
// wall/corner at 'Kensington Pillar 2' and stood pressed into it (arrived 1 m short, still counted as arrived).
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
        Assert.True(rej.Get(Program.RoamRejPathPoi) + rej.Get(Program.RoamRejPoiFar) > 0);
        Assert.DoesNotContain(c, k => Program.RoamPathHitsPoi(start, (k.X, k.Y), k.Poi!.Value));
        Assert.All(c, k => Assert.True(Program.RoamStopOnApproachSide(start, (k.X, k.Y), G(71.9f, 140.1f))));
        // a side (or near-side) approach remains available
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


    static Primitive.TextureEntry TeTransparentTex(float colourA = 1f)
    {
        var te = new Primitive.TextureEntry(Program.TextureTransparent);
        te.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, colourA);
        return te;
    }

    // ---- 10:51 / 10:54: invisible cushion must not be a stop reason or a look target -------------
    [Fact]
    public void Live_10_51_invisible_cushion_is_not_a_stop_reason_or_look_target()
    {
        // the sit check already knew both 'Xaara Sky Classroom Cushion' prims were "not visible", but the
        // 10:51:52 and 10:54:21 scans still listed them as seat POIs (seat 9) and walked / looked "for the seat".
        // Root: collect only checked colour alpha and the root prim, and used TerrainHeightAtPoint instead of
        // roam's support surface; the standard SL transparent texture (opaque colour A) was treated as visible.
        var teInv = TeTransparentTex(1f);
        var teSolid = Te(1f);
        var cushionScale = new Vector3(1f, 1f, 0.2f);
        var cushionPos = new Vector3(59f, 144.2f, 20.0f);   // 69b56038… (look target at 10:52:03)
        var cushion2Pos = new Vector3(54.1f, 154.9f, 20.1f); // a7f842ce… (look target at 10:54:38)
        const float terrain = 20.28f;

        Assert.True(Program.RoamTexturesFullyTransparent(teInv));
        Assert.True(Program.RoamFaceInvisible(teInv.DefaultTexture));
        Assert.False(Program.RoamTexturesFullyTransparent(teSolid));

        Assert.True(Program.RoamPrimUnseen(cushionScale, cushionPos, terrain, teInv));
        Assert.True(Program.RoamPrimUnseen(cushionScale, cushion2Pos, terrain, teInv));
        // the same classification is what decides whether a named seat enters the POI set at all
        var cushionLink = new[] { (cushionScale, cushionPos, terrain, teInv, true) };
        Assert.False(Program.RoamObjectIsStopPoi("Xaara Sky Classroom Cushion", cushionScale, false, cushionLink));
        Assert.False(Program.RoamSeatPrimsVisible(cushionLink));

        var benchScale = new Vector3(1.2f, 0.6f, 0.9f);
        var benchPos = new Vector3(66f, 111f, 20.8f);
        var benchLink = new[] { (benchScale, benchPos, terrain, teSolid, false) };
        // 2026-12-02 later (David, t3710u: "don't exclude any vendor"): a named vendor is a stop reason again, same as a fountain
        Assert.True(Program.RoamObjectIsStopPoi("Xaara Community Servant's Cookbook Vendor", new Vector3(1, 1, 1), false, benchLink));
        Assert.True(Program.RoamObjectIsStopPoi("Xaara Community Fountain", new Vector3(1, 1, 1), false, benchLink));

        var cushionPoi = Poi(59f, 144.2f, 20.0f, "Xaara Sky Classroom Cushion", Program.RoamPoiSeat, 1.5f, radius: 0.5f);
        var vendorPoi = Poi(62.8f, 110.0f, 21.5f, "Xaara Community Servant's Cookbook Vendor", Program.RoamPoiFeature, 2.2f, radius: 0.6f);
        // production collect (RoamObjectIsStopPoi) drops the cushion before the scan, so the seat count and
        // every leg/look reason are computed from the visible set only.
        var visible = new[] { vendorPoi };
        var all = new[] { cushionPoi, vendorPoi };
        Assert.DoesNotContain(Program.RoamPoiSummary(visible), "seat");
        Assert.Contains("seat 1", Program.RoamPoiSummary(all));
        Assert.Contains("feature", Program.RoamPoiSummary(visible));

        float? Terrain(float x, float y) => 20.28f;
        var regs = Region(Terrain);
        var start = G(55.9f, 117.0f);
        var cands = Program.RoamSelectTargets(start, 40f, 21.1f, regs, null, null, new(), keep: 200, pois: visible, from: start);
        Assert.DoesNotContain(cands, c => c.Poi is { } q && q.Name.Contains("Cushion", StringComparison.OrdinalIgnoreCase));
        // the live 10:51 stop at <57.2,141.1> was 3.5 m from the cushion: with the cushion removed, that cannot be the reason
        var liveStop = G(57.2f, 141.1f);
        var why = Program.RoamBestStopPoi(visible, liveStop.x, liveStop.y, 20.28f);
        Assert.True(why is null || !why.Value.poi.Name.Contains("Cushion", StringComparison.OrdinalIgnoreCase));
        var whyIfKept = Program.RoamBestStopPoi(all, liveStop.x, liveStop.y, 20.28f);
        Assert.Equal("Xaara Sky Classroom Cushion", whyIfKept!.Value.poi.Name); // the bug, if it were still in the set
    }

    // ---- 10:52: stop on the near side, look at the visible centre/top (the sphere) --------------
    [Fact]
    public void Live_10_52_stop_is_on_the_approach_side_and_look_aims_at_the_sphere()
    {
        var from = G(57.3f, 141.0f);          // arrival of leg 1, start of leg 2
        var pillar = G(31.1f, 143.3f);        // 'Kensington Pillar with sphere' look target 10:52:38
        var farStop = G(29.5f, 141.2f);       // the live dest: past the pillar
        var nearStop = G(34.5f, 141.5f);      // on the approach, object ahead
        Assert.False(Program.RoamStopOnApproachSide(from, farStop, pillar));
        Assert.True(Program.RoamStopOnApproachSide(from, nearStop, pillar));

        var shaft = new Program.RoamLookPrim(new Vector3(31.1f, 143.3f, 21.6f), new Vector3(0.4f, 0.4f, 3f), true);
        var sphere = new Program.RoamLookPrim(new Vector3(31.1f, 143.3f, 23.5f), new Vector3(0.8f, 0.8f, 0.8f), true);
        var look = Program.RoamVisibleLookPoint(new[] { shaft, sphere }, shaft.Pos);
        Assert.InRange(look.Z, 22.6f, 23.9f);          // up toward the sphere, not the root at 21.6
        Assert.InRange(look.X, 31.0f, 31.2f);
        Assert.InRange(look.Y, 143.2f, 143.4f);
        Assert.Equal(shaft.Pos, Program.RoamVisibleLookPoint(Array.Empty<Program.RoamLookPrim>(), shaft.Pos));

        var me = new Vector3(34.5f, 141.5f, 21.1f);
        var poi = new Program.RoamStopPoi(pillar.x, pillar.y, 21.6f, "Kensington Pillar with sphere", Program.RoamPoiFeature, 2.3f, UUID.Random(), 0.4f);
        var first = Program.RoamFirstLook(poi, look, me, null, maxUpDeg: Program.RoamStopLookMaxUpDeg);
        Assert.NotNull(first);
        Assert.Equal("Kensington Pillar with sphere", first!.Value.Name);
        Assert.InRange(first.Value.Pos.Z, 22.6f, 23.9f);
        // a sphere well above the eyes from a close stop is clamped to a natural up angle, still toward the pillar
        var high = new Vector3(31.1f, 143.3f, 28f);
        var clamped = Program.RoamClampLookPitch(me, high, Program.RoamStopLookMaxUpDeg, Program.RoamStopLookMaxDownDeg);
        Assert.True(clamped.Z < high.Z - 0.5f);
        Assert.Equal(high.X, clamped.X);
        Assert.Equal(high.Y, clamped.Y);
        Assert.True(Program.RoamLookPitchOk(me, clamped, Program.RoamStopLookMaxUpDeg, Program.RoamStopLookMaxDownDeg));
        Assert.False(Program.RoamLookPitchOk(me, high, Program.RoamStopLookMaxUpDeg, Program.RoamStopLookMaxDownDeg));

        float? Terrain(float x, float y) => 20.28f;
        var regs = Region(Terrain);
        var rej = new Program.RoamRejectCounts();
        var cands = Program.RoamSelectTargets(from, 40f, 21.1f, regs, null, null, rej, keep: 200, pois: new[] { poi }, from: from);
        if (rej.Get(Program.RoamRejPoiFar) <= 0)
            Assert.Fail($"poi_far=0 considered={rej.Considered} kept={cands.Count} rejects={rej} cands={string.Join(" | ", cands.Take(5).Select(c => c.Why + " " + (c.Poi?.Name ?? "")))}");
        Assert.NotEmpty(cands);
        Assert.All(cands, c =>
        {
            if (c.Poi is { } q && q.Name.Contains("Pillar", StringComparison.Ordinal))
                Assert.True(Program.RoamStopOnApproachSide(from, (c.X, c.Y), pillar));
        });
        // the live far-side dest would have been considered a stop near the pillar, but is now rejected
        Assert.DoesNotContain(cands, c => Math.Abs(c.X - farStop.x) < 0.4 && Math.Abs(c.Y - farStop.y) < 0.4);
    }

    // ---- 10:55: pillar base / side wall is an obstacle; arrived-short backs off -----------------
    [Fact]
    public void Live_10_55_pillar_plinth_and_side_wall_are_caught_and_a_short_arrival_backs_off()
    {
        // a 1 m-high, 2 m-wide plinth used to be skipped as a "floor" (level top, within 2 m of the avatar)
        Assert.False(Program.RoamFloorIsWalkableStep(21.28f, 20.28f, 20.28f));
        Assert.True(Program.RoamFloorIsWalkableStep(20.48f, 20.28f, 20.28f)); // 0.2 m plaza slab
        Assert.True(Program.RoamFloorIsWalkableStep(20.28f + 0.5f, 20.28f + 0.3f, 20.28f)); // a step she can walk onto

        var from = G(58.8f, 155.2f);     // start of leg 5
        var dest = G(32.8f, 149.0f);     // planned stop, 1.9 m from Kensington Pillar 2
        var arrived = G(31.8f, 148.7f);  // 1.0 m past/short, pressed in
        var pillar = G(31.1f, 148.0f);
        Assert.True(Program.RoamArrivedPressedIntoWall(1.0f, 0.2f));
        Assert.False(Program.RoamArrivedPressedIntoWall(0.2f, 0.2f));
        Assert.False(Program.RoamArrivedPressedIntoWall(1.0f, 1.2f));
        var back = Program.RoamBackoffAlongApproach(arrived, from, dest);
        // back along the approach is east, away from the pillar / corner, not further into it
        Assert.True(back.x > arrived.x);
        Assert.True(Dist(back, pillar) > Dist(arrived, pillar));

        // a wall just beside a straight west path: height check used to pass, prim-obstacle sides now fail
        float? Terrain(float x, float y) => 20.28f;
        var wall = new Program.RoamObstacle(24f, 100.55f, 36f, 101.4f, 20.28f, 23.5f);
        var regs = Region(Terrain, obstacles: new[] { wall });
        var a = G(40f, 100f);
        var b = G(20f, 100f);
        Assert.False(Program.RoamPathSidesClear(regs, a, b, 21.1f));
        Assert.True(Program.RoamPathSidesClear(Region(Terrain), a, b, 21.1f));

        // a stop in a corner (two walls 0.8 m away) is wall_clearance
        var wallS = new Program.RoamObstacle(20f, 20f, 40f, 32.0f, 20.28f, 24f); // south wall, top edge y=32
        var wallW = new Program.RoamObstacle(20f, 20f, 32.0f, 40f, 20.28f, 24f); // west wall, right edge x=32
        var corner = G(32.8f, 32.8f);
        var gCorner = corner;
        // local 32.8, 32.8 is 0.8 m from both walls
        var regsC = Region(Terrain, obstacles: new[] { wallS, wallW });
        Assert.Equal(Program.RoamRejWallClear, Program.RoamStopClearWhy(regsC, gCorner.x, gCorner.y, 20.28f, 21.1f));
    }
}
