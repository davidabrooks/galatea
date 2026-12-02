using System.Text.Json;
using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-12-02 Xaara retest (David, 09:29-09:54): streetlights, lamps and vendors were stops and looks; with David following
// 1.3-1.5 m away every leg was "walk through someone" and roam turned itself off; a secondary look went to flowers behind a
// wall and a vendor stop was outside the shop with the vendor behind the wall; "hi elara" (to GiadaGalatea Resident, display
// name Elara) was answered as if meant for her ("it's still Galatay over here"). David then asked for routes through doors
// and gates (open closed ones first), a one-time hello to people lingering near, and occasional roam remarks.
// Later the same morning (t3710u): don't exclude any vendor; fixtures (streetlights, lamps) stay excluded.
public class Dec2XaaraRetestTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong Xaara = H(639, 1043);
    static (double x, double y) G(float x, float y) => Program.RoamToGlobal(Xaara, x, y);
    static float Dist((double x, double y) a, (double x, double y) b) => (float)Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));

    static Dictionary<ulong, Program.RoamRegionView> Region(IReadOnlyList<Program.RoamObstacle> obstacles, float ground = 20f) => new()
    {
        [Xaara] = new(Xaara, 256, 256, 10f, (_, _) => ground, Array.Empty<Program.RoamPrim>(), (_, _) => true, obstacles),
    };
    static Program.RoamObstacle Box(float x0, float y0, float x1, float y1, float bottom = 20f, float top = 23f, UUID door = default) =>
        new(x0, y0, x1, y1, bottom, top, DoorId: door);

    // a 10 x 10 m shop (walls 0.3 m thick, 3 m high) at x 100-110, y 100-110; the south wall has a 1.6 m opening at x 104.2-105.8
    static List<Program.RoamObstacle> Shop(bool opening = true, UUID door = default)
    {
        var w = new List<Program.RoamObstacle>
        {
            Box(100f, 109.7f, 110f, 110f),   // north
            Box(100f, 100f, 100.3f, 110f),   // west
            Box(109.7f, 100f, 110f, 110f),   // east
        };
        if (opening) { w.Add(Box(100f, 100f, 104.2f, 100.3f)); w.Add(Box(105.8f, 100f, 110f, 100.3f)); }
        else w.Add(Box(100f, 100f, 110f, 100.3f));
        if (door != UUID.Zero) w.Add(Box(104.2f, 100.1f, 105.8f, 100.2f, door: door));
        return w;
    }
    static Program.RoamStopPoi Vendorish(string name = "Xaara History Book Display") =>
        new(G(105f, 107.5f).x, G(105f, 107.5f).y, 21f, name, Program.RoamPoiFeature, 2.2f, UUID.Random(), 0.3f);

    // ---- 1: fixtures (vendors are allowed again) ------------------------------------------------------
    [Fact]
    public void Live_09_3x_streetlights_and_lamps_are_never_stops_or_looks()
    {
        var tall = new Vector3(0.5f, 0.5f, 5f); var box = new Vector3(1f, 0.3f, 1.5f);
        foreach (var n in new[] { "Dutchie animated streetlight adult", "Victorian Lamp", "Street Light 2", "garden lantern", "Lamp post" })
        {
            Assert.Equal(0f, Program.RoamPoiInterest(n, tall));
            Assert.Null(Program.RoamStopPoiOf(n, tall, false));
            Assert.Equal(0f, Program.RoamLookInterest(n, tall));
        }
        // 2026-12-02 later (David, t3710u: "don't exclude any vendor"): vendors, tip jars, kiosks and gachas are ranked
        // normally again. "vendor" is a POI word, so a named vendor is a feature; a kiosk is a sign. A tip jar or gacha
        // with no feature word is not force-zeroed (a glance, or a stop if something else in the name makes it one).
        foreach (var n in new[] { "Xaara History Vol II Vendor", "Vendor Lya Gown" })
        {
            Assert.True(Program.RoamPoiInterest(n, box) >= 2f);
            Assert.Equal(Program.RoamPoiFeature, Program.RoamStopPoiOf(n, box, false)?.kind);
            Assert.True(Program.RoamLookInterest(n, box) >= 2f);
        }
        Assert.Equal(Program.RoamPoiSign, Program.RoamStopPoiOf("Xaara Donations Kiosk", box, false)?.kind);
        Assert.True(Program.RoamPoiInterest("Tip Jar", box) > 0f);
        Assert.True(Program.RoamPoiInterest("Gacha Machine", box) > 0f);
        Assert.True(Program.RoamLookInterest("Tip Jar", box) > 0f);
        Assert.True(Program.RoamLookInterest("Gacha Machine", box) > 0f);
        // still interesting: whole words only, a lighthouse is not a light
        Assert.True(Program.RoamPoiInterest("Old Lighthouse", new Vector3(4, 4, 12)) >= 2f);
        Assert.Equal(Program.RoamPoiFeature, Program.RoamStopPoiOf("Salem Statue", new Vector3(1, 1, 2), false)?.kind);
        Assert.Equal(Program.RoamPoiSign, Program.RoamStopPoiOf("Welcome Board", new Vector3(2, 0.1f, 1.5f), false)?.kind);
    }

    [Fact]
    public void Design_is_not_a_sign_and_shrubs_flowers_are_only_brief_looks()
    {
        var size = new Vector3(1.5f, 1.5f, 1.5f);
        Assert.Null(Program.RoamStopPoiOf("Hayabusa Design - Rhododendron", size, false));            // landscaping, and 'Design' is no sign
        Assert.True(Program.RoamIsLandscapingName("^Upcycled^ Full Perm Mesh Flowers (med. bunch)-Purple"));
        Assert.InRange(Program.RoamLookInterest("^Upcycled^ Full Perm Mesh Flowers (med. bunch)-Purple", new Vector3(0.6f, 0.6f, 0.5f)), 0.01f, 1.2f);
        Assert.Equal(Program.RoamPoiSign, Program.RoamStopPoiOf("Wall sign", new Vector3(2, 0.1f, 1), false)?.kind);
    }

    [Fact]
    public void Building_shells_and_walls_are_structure_not_points_of_interest()
    {
        Assert.Null(Program.RoamStopPoiOf("zRezology shop building", new Vector3(12, 10, 6), false));
        Assert.Null(Program.RoamStopPoiOf("zMesh walls of Pier Side Shop", new Vector3(14, 9, 5), false));
        Assert.Equal(Program.RoamPoiFeature, Program.RoamStopPoiOf("Gift Shop Fountain", new Vector3(3, 3, 2), false)?.kind);
    }

    // ---- 3: line of sight ---------------------------------------------------------------------------
    [Fact]
    public void Line_of_sight_is_blocked_by_a_wall_and_by_a_closed_shell_but_not_by_the_target_itself()
    {
        var wall = Box(105f, 90f, 105.3f, 110f);
        var regs = Region(new[] { wall, Box(119.8f, 99.8f, 120.2f, 100.2f, 20f, 21.5f) });
        Assert.False(Program.RoamLineOfSight(regs, G(100, 100), 21.6f, G(110, 100), 21f, out var why));
        Assert.Contains("solid prim", why);
        Assert.True(Program.RoamLineOfSight(regs, G(110, 95), 21.6f, G(120, 100), 21.5f, out _));   // its own plinth is ignored
        Assert.True(Program.RoamLineOfSight(regs, G(100, 80), 21.6f, G(110, 80), 21f, out _));      // past the wall's end
        // a vendor inside a big closed shell she is outside of (a mesh building as one box)
        var shell = Region(new[] { Box(100f, 100f, 112f, 110f, 20f, 25f) });
        Assert.False(Program.RoamLineOfSight(shell, G(106, 90), 21.6f, G(106, 105), 21f, out why));
        Assert.Contains("closed build", why);
        Assert.True(Program.RoamLineOfSight(shell, G(106, 104), 21.6f, G(106, 105), 21f, out _));   // from inside: in sight
    }

    [Fact]
    public void Live_09_40_secondary_looks_need_sight_and_apparent_size()
    {
        var me = new Vector3(100, 100, 21);
        var flowers = new Program.RoamPoi(UUID.Random(), "^Upcycled^ Full Perm Mesh Flowers (med. bunch)-Purple", new Vector3(107, 100, 21), 1.2f, false, 0.5f);
        var statue = new Program.RoamPoi(UUID.Random(), "Statue", new Vector3(104, 103, 21.5f), 2.3f, false, 2f);
        Assert.False(Program.RoamLookBigEnough(flowers, me));
        Assert.True(Program.RoamLookBigEnough(statue, me));
        var r = new Random(1);
        for (int i = 0; i < 30; i++)
        {
            var pick = Program.RoamPickLookTarget(new[] { flowers, statue }, null, me, r, avatarChance: 0, visible: p => p.Name != "Statue");
            Assert.Null(pick);   // the statue is hidden, the flowers too small to make out
        }
        Assert.Equal("Statue", Program.RoamPickLookTarget(new[] { flowers, statue }, null, me, r, avatarChance: 0)?.Name);
    }

    // ---- 3 + David's door/gate scope: routes through openings and doors -------------------------------
    [Fact]
    public void Live_09_49_a_stop_inside_the_shop_is_reached_through_the_door_opening()
    {
        var regs = Region(Shop());
        var poi = Vendorish();
        var c = Program.RoamSelectTargets(G(105f, 82f), 35f, 20.9f, regs, null, null, new(), keep: 500, pois: new[] { poi });
        var inside = c.Where(k => k.Y > G(0, 100.3f).y && k.Y < G(0, 109.7f).y && k.X > G(100.3f, 0).x && k.X < G(109.7f, 0).x).ToList();
        Assert.NotEmpty(inside);
        Assert.All(inside, k => Assert.NotNull(k.Route));
        // the route goes through the 1.6 m opening, not through a wall
        foreach (var k in inside)
        {
            var pts = new List<(double x, double y)> { G(105f, 82f) }; pts.AddRange(k.Route.Via); pts.Add((k.X, k.Y));
            for (int i = 1; i < pts.Count; i++)
                Assert.False(Program.RoamWalkHitsObstacle(regs, pts[i - 1], pts[i], 20.9f, grow: 0.2f), $"segment {i} of the route hits a wall");
            Assert.True(Program.RoamRouteLengthOk(k.Route.LengthM, Dist(G(105f, 82f), (k.X, k.Y))));
        }
    }

    [Fact]
    public void A_shop_without_an_opening_is_skipped_and_a_stop_outside_never_counts_for_a_vendor_behind_the_wall()
    {
        var regs = Region(Shop(opening: false));
        var poi = Vendorish();
        var rej = new Program.RoamRejectCounts();
        var c = Program.RoamSelectTargets(G(105f, 82f), 35f, 20.9f, regs, null, null, rej, keep: 500, pois: new[] { poi });
        Assert.Empty(c.Where(k => k.Poi?.Name == poi.Name));
        Assert.True(rej.Get(Program.RoamRejPoiHidden) + rej.Get(Program.RoamRejPathObstacle) > 0);
    }

    [Fact]
    public void A_closed_door_or_gate_is_crossed_with_stand_points_before_and_after_it()
    {
        var door = UUID.Random();
        var regs = Region(Shop(door: door));
        var grid = new Program.RoamNavGrid(regs, G(105f, 95f), 20f, 20.9f);
        var route = Program.RoamPlanRoute(grid, G(105f, 90f), G(105f, 105f));
        Assert.NotNull(route);
        var d = Assert.Single(route.Doors);
        Assert.Equal(door, d.DoorId);
        Assert.True(d.Before.y < G(0, 100f).y && d.After.y > G(0, 100.3f).y, "stand before the door, then past it");
        Assert.Contains(route.Via, p => Dist(p, d.Before) < 0.05f);
        Assert.Same(d, Program.RoamDoorBefore(route, d.Before));
        // a plain opening needs no door
        var open = Program.RoamPlanRoute(new Program.RoamNavGrid(Region(Shop()), G(105f, 95f), 20f, 20.9f), G(105f, 90f), G(105f, 105f));
        Assert.NotNull(open); Assert.Empty(open.Doors);
        // no opening, no door: no route
        Assert.Null(Program.RoamPlanRoute(new Program.RoamNavGrid(Region(Shop(opening: false)), G(105f, 95f), 20f, 20.9f), G(105f, 90f), G(105f, 105f)));
    }

    [Fact]
    public void A_fence_with_a_gate_gap_is_walked_through_not_around_the_whole_field()
    {
        // a 40 m fence along y = 100 with a 1.2 m gap at x 99.4-100.6 (narrow: tighter indoor clearance)
        var regs = Region(new[] { Box(80f, 99.9f, 99.4f, 100.1f, 20f, 21.2f), Box(100.6f, 99.9f, 120f, 100.1f, 20f, 21.2f) });
        var route = Program.RoamPlanRoute(new Program.RoamNavGrid(regs, G(100f, 100f), 25f, 20.9f), G(97f, 92f), G(103f, 108f));
        Assert.NotNull(route);
        Assert.InRange(route.LengthM, 17f, 22f);   // straight line 17.1 m; around the fence ends it would be ~45 m
    }

    [Fact]
    public void Door_panels_by_shape_and_name()
    {
        Assert.True(Program.RoamDoorPanelShape(new Vector3(1.2f, 0.1f, 2.2f)));
        Assert.True(Program.RoamDoorPanelShape(new Vector3(2.6f, 0.08f, 1.1f)));   // a garden gate
        Assert.False(Program.RoamDoorPanelShape(new Vector3(0.3f, 0.3f, 0.3f)));
        Assert.True(Program.RoamDoorName("Front Door"));
        Assert.True(Program.RoamDoorName("Garden gate L"));
        Assert.False(Program.RoamDoorName("Door mat"));
    }

    [Fact]
    public void Indoors_a_stop_may_keep_the_tighter_clearance()
    {
        var regs = Region(Shop());
        var c = G(105f, 105f);
        Assert.True(Program.RoamIsIndoors(regs, c.x, c.y, 20f));
        Assert.False(Program.RoamIsIndoors(regs, G(60f, 60f).x, G(60f, 60f).y, 20f));
    }

    // ---- 2: a close follower ------------------------------------------------------------------------
    [Fact]
    public void Live_09_35_David_following_close_never_blocks_every_leg()
    {
        var me = G(60f, 140f);
        var david = new Program.RoamAvatarNear(G(61.4f, 140.2f).x, G(61.4f, 140.2f).y, "David Nightingale");
        // every candidate is roughly in his direction (the half circle the 1 m corridor used to block)
        var cands = Enumerable.Range(0, 7).Select(i =>
        {
            double a = (-30 + i * 10) * Math.PI / 180;
            var p = (me.x + 15 * Math.Cos(a), me.y + 15 * Math.Sin(a));
            return new Program.RoamCandidate(p.Item1, p.Item2, 20f, Xaara, 1f, "t");
        }).ToList();
        var blocked = new List<(int, Program.RoamAvatarNear, float)>();
        Assert.Equal(-1, Program.RoamChooseNext(cands, me, null, null, new HashSet<string>(), new Random(3), 6f, null, null, new[] { david }, blocked));
        Assert.NotEmpty(blocked);
        var side = new Dictionary<int, (double x, double y)>();
        int pi = Program.RoamChooseNext(cands, me, null, null, new HashSet<string>(), new Random(3), 6f, null, null, new[] { david }, new List<(int, Program.RoamAvatarNear, float)>(), side);
        Assert.True(pi >= 0);
        if (side.TryGetValue(pi, out var wp))
        {
            Assert.True(Dist(wp, (david.X, david.Y)) >= 1f);
            Assert.Null(Program.RoamAvatarInWay(wp, (cands[pi].X, cands[pi].Y), new[] { david }));
        }
    }

    [Fact]
    public void Side_step_goes_away_from_the_person_and_respects_walls()
    {
        var me = G(50f, 50f); var dest = G(70f, 50f);
        var av = new[] { new Program.RoamAvatarNear(G(51.5f, 50.3f).x, G(51.5f, 50.3f).y, "David") };
        var wp = Program.RoamSideStepAround(me, dest, av);
        Assert.NotNull(wp);
        Assert.True(wp.Value.y < me.y, "steps to the side away from him (he is a little to the left)");
        // a wall on that side: the other side is used
        var wp2 = Program.RoamSideStepAround(me, dest, av, (a, b) => !(b.y < me.y || a.y < me.y));
        Assert.NotNull(wp2);
        Assert.True(wp2.Value.y > me.y);
        // someone far ahead is not side-stepped (the normal wait / other legs handle it)
        Assert.Null(Program.RoamSideStepAround(me, dest, new[] { new Program.RoamAvatarNear(G(60f, 50f).x, G(60f, 50f).y, "X") }));
    }

    [Fact]
    public void Waiting_for_people_stretches_but_never_ends_roam()
    {
        Assert.Equal(4, Program.RoamAvatarBackoffS(1), 3);
        Assert.True(Program.RoamAvatarBackoffS(3) > Program.RoamAvatarBackoffS(2));
        Assert.Equal(20, Program.RoamAvatarBackoffS(100), 3);
        var src = File.ReadAllText(FindSrc("Roam.cs"));
        Assert.DoesNotContain("people kept blocking my legs; stopping", src);
        Assert.DoesNotContain("avatarWaits < RoamAvatarWaitsMax", src);
    }

    // ---- 4, 5, 8: names in chat ---------------------------------------------------------------------
    [Fact]
    public void Live_09_41_hi_elara_is_for_Elara_not_for_her()
    {
        var near = new List<(string, string)> { ("Elara", "GiadaGalatea Resident"), ("David Nightingale", "David Nightingale") };
        Assert.Equal(Program.ChatAddressKind.Other, Program.ChatAddressee("hi elara", near, out var who));
        Assert.Equal("Elara (GiadaGalatea Resident)", who);
        Assert.Equal(Program.ChatAddressKind.Other, Program.ChatAddressee("hey ela!", near, out _));
        Assert.Equal(Program.ChatAddressKind.Me, Program.ChatAddressee("hi gala", near, out _));
        Assert.Equal(Program.ChatAddressKind.Me, Program.ChatAddressee("hi Galatea", near, out _));
        Assert.Equal(Program.ChatAddressKind.None, Program.ChatAddressee("hi everyone", near, out _));
        Assert.Equal(Program.ChatAddressKind.None, Program.ChatAddressee("hey babe", near, out _));
        Assert.Equal(Program.ChatAddressKind.None, Program.ChatAddressee("Dance with me", new List<(string, string)> { ("Dancer", "Dancer Resident") }, out _));
        // a name nobody near has: never a rename, ask naturally who he means
        Assert.Equal(Program.ChatAddressKind.Unknown, Program.ChatAddressee("hi elara", new List<(string, string)>(), out who));
        var note = Program.ChatAddresseeNote(Program.ChatAddressKind.Unknown, who, fromDavid: true);
        Assert.Contains("NOT renaming you", note);
        Assert.Contains("Who are you talking to", note);
        Assert.Contains("say nothing more to them", note);
        Assert.Contains("NOT to you", Program.ChatAddresseeNote(Program.ChatAddressKind.Other, "Elara (GiadaGalatea Resident)", true));
        Assert.Null(Program.ChatAddresseeNote(Program.ChatAddressKind.Me, null, true));
        Assert.Equal("Elara (GiadaGalatea Resident)", Program.ChatPersonLabel("Elara", "GiadaGalatea Resident"));
        Assert.Equal("Bob Resident", Program.ChatPersonLabel("Bob", "Bob Resident"));
    }

    [Fact]
    public void Live_09_42_she_calls_herself_Galatea_never_Galatay()
    {
        Assert.Equal("Hi you! Elara? I'll answer to it, but it's still Galatea over here~", Program.ChatFixSelfName("Hi you! Elara? I'll answer to it, but it's still Galatay over here~"));
        Assert.Equal("My account is Galatay Resident.", Program.ChatFixSelfName("My account is Galatay Resident."));
        var cfg = Program.ParseFastCfg("{\"persona\":\"p\"}");
        var body = JsonDocument.Parse(Program.BuildFastRequest(cfg, "x", new List<Program.FastLine>(), "nearby", "David Nightingale", "hi elara", false)).RootElement;
        var all = string.Join("\n", body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));
        Assert.Contains("Never call yourself Galatay", all);
        Assert.Contains("never treat it as a new name for you", all);
        // the repo persona never introduces her as Galatay
        var persona = File.ReadAllText(FindSrc("../routes/_fast-chat.json"));
        Assert.DoesNotContain("You are Galatay", persona);
    }

    // ---- 6: a hello, once, to someone lingering -----------------------------------------------------
    [Fact]
    public void Hello_once_to_someone_lingering_never_passers_by_crowds_or_David()
    {
        var now = new DateTime(2026, 12, 2, 9, 45, 0);
        var david = UUID.Random(); var elara = UUID.Random(); var passer = UUID.Random();
        Program.RoamPerson P(UUID id, string n, float d, double nearS, bool knows = false) => new(id, n, d, now.AddSeconds(-nearS), knows);
        var greeted = new HashSet<UUID>();
        Assert.Null(Program.RoamPickHello(new[] { P(david, "David Nightingale", 2, 600) }, david, now, greeted).who);
        Assert.Null(Program.RoamPickHello(new[] { P(passer, "Passer", 6, 10) }, david, now, greeted).who);          // passing by
        Assert.Equal(elara, Program.RoamPickHello(new[] { P(elara, "GiadaGalatea Resident", 5, 70) }, david, now, greeted).who?.Id);
        Assert.Equal(elara, Program.RoamPickHello(new[] { P(elara, "GiadaGalatea Resident", 5, 30, knows: true) }, david, now, greeted).who?.Id);  // David knows her: sooner
        greeted.Add(elara);
        Assert.Null(Program.RoamPickHello(new[] { P(elara, "GiadaGalatea Resident", 5, 900) }, david, now, greeted).who);     // never twice
        var crowd = Enumerable.Range(0, 6).Select(i => P(UUID.Random(), "A" + i, 6, 300)).ToList();
        Assert.Contains("busy", Program.RoamPickHello(crowd, david, now, new HashSet<UUID>()).why);
        Assert.Contains("quiet", Program.RoamPickHello(new[] { P(passer, "X", 5, 300) }, david, now, new HashSet<UUID>(), "silent after a complaint").why);
    }

    // ---- 7: roam remarks ----------------------------------------------------------------------------
    [Fact]
    public void Roam_remarks_need_someone_near_are_spaced_out_paused_when_busy_and_never_repeat()
    {
        var now = new DateTime(2026, 12, 2, 10, 0, 0);
        Assert.Contains("nobody", Program.RoamCommentBlock(0, now, DateTime.MinValue, 300, 5, null));
        Assert.Contains("busy", Program.RoamCommentBlock(9, now, DateTime.MinValue, 300, 5, null));
        Assert.Contains("quiet", Program.RoamCommentBlock(1, now, DateTime.MinValue, 300, 5, "silent after a complaint"));
        Assert.Contains("too soon", Program.RoamCommentBlock(1, now, now.AddSeconds(-120), 300, 5, null));
        Assert.Contains("stops", Program.RoamCommentBlock(1, now, now.AddSeconds(-900), 300, 1, null));
        Assert.Null(Program.RoamCommentBlock(1, now, now.AddSeconds(-900), 300, 2, null));
        var used = new List<string>(); var r = new Random(5);
        string l;
        while ((l = Program.RoamCommentTemplate(Program.RoamPoiFeature, "Kensington Pillar with sphere", r, used)) != null) used.Add(l);
        Assert.True(used.Count >= 5);
        Assert.Equal(used.Count, used.Distinct().Count());
        Assert.Equal("Flowers", Program.RoamCleanPoiName("^Upcycled^ Full Perm Mesh Flowers (med. bunch)-Purple"));
        Assert.Equal("Kensington Pillar with sphere", Program.RoamCleanPoiName("Kensington Pillar with sphere"));
        var cfg = Program.ParseFastCfg("{\"persona\":\"p\"}");
        var req = Program.RoamCommentRequest(cfg, "Kensington Pillar with sphere", "feature", "Xaara", used);
        Assert.Contains("Never repeat", req);
        Assert.Contains(used[0].Replace("'", "\\u0027"), req.Replace("'", "\\u0027"));
    }

    static string FindSrc(string rel)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "galatay-text", rel);
            if (File.Exists(p)) return Path.GetFullPath(p);
            p = Path.Combine(d.FullName, "textclient", "galatay-text", rel);
            if (File.Exists(p)) return Path.GetFullPath(p);
        }
        throw new FileNotFoundException(rel);
    }
}
