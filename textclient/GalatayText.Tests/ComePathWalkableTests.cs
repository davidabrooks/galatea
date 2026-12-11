using System;
using System.Collections.Generic;
using System.Linq;
using GalatayText;
using LibreMetaverse;
using Xunit;

namespace GalatayText.Tests;

/// <summary>2026-12-11 task 3 follow-up (proposal 010, Galatea sign-off 011): ComePathWalkable judged a
/// cross-border path with only the current region's prims and water height, so the same open path
/// passed northbound and rejected southbound (live Test 2: "not walking (29 m, path blocked)").
/// These tests pin the new pure verdict composition: union prims shifted into one frame, per-region
/// water, owner-free edge flags, and a reject that names its sample. The old check was live-only with
/// no pure seam, so on the pre-fix code this file does not compile — that compile failure is the red
/// step for this change (recorded in the PR).</summary>
public class ComePathWalkableTests
{
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong Cur = H(1000, 1000);
    static readonly ulong North = H(1000, 1001), South = H(1000, 999), East = H(1001, 1000), West = H(999, 1000);

    static readonly Func<float, float, float?> FlatGround = (_, _) => 20f;
    static readonly Func<float, float, float> LowWater = (_, _) => 10f;
    // a deck / pier over shallow water: terrain 20, water 20.5, deck top 20.8; she stands on the deck
    static readonly Func<float, float, float> DeckWater = (_, _) => 20.5f;
    static Program.RoamPrim Deck(float x0, float y0, float x1, float y1) => new(x0, y0, x1, y1, 20.8f);

    static Program.ComePathVerdict Verdict(Vector3 from, Vector3 to, IReadOnlyList<Program.RoamPrim> prims,
        Func<float, float, float?> ground = null, Func<float, float, float> water = null,
        (bool w, bool e, bool s, bool n) edges = default)
        => Program.ComePathVerdictAt(from, to, prims, ground ?? FlatGround, water ?? LowWater, edges, 256, 256);

    [Theory]
    [InlineData("N")]
    [InlineData("S")]
    [InlineData("E")]
    [InlineData("W")]
    public void Open_cross_border_path_on_a_border_spanning_deck_is_ok_in_all_directions(string dir)
    {
        // one deck prim per region, flush at the border (the neighbour half expressed in this
        // frame, as the union gathering builds it); off the deck the ground is under water, so a
        // verdict that loses the neighbour half rejects — the Test 2 shape.
        (Vector3 from, Vector3 to, Program.RoamPrim[] prims, ulong target) = dir switch
        {
            "N" => (new Vector3(128, 240, 20.8f), new Vector3(128, 272, 20.8f),
                    new[] { Deck(120, 232, 136, 256), Deck(120, 256, 136, 280) }, North),
            "S" => (new Vector3(128, 16, 20.8f), new Vector3(128, -16, 20.8f),
                    new[] { Deck(120, 0, 136, 24), Deck(120, -24, 136, 0) }, South),
            "E" => (new Vector3(240, 128, 20.8f), new Vector3(272, 128, 20.8f),
                    new[] { Deck(232, 120, 256, 136), Deck(256, 120, 280, 136) }, East),
            _ => (new Vector3(16, 128, 20.8f), new Vector3(-16, 128, 20.8f),
                    new[] { Deck(0, 120, 24, 136), Deck(-24, 120, 0, 136) }, West),
        };
        var edges = Program.ComeEdgeFlags(Cur, new[] { target }, target);
        var v = Verdict(from, to, prims, water: DeckWater, edges: edges);
        Assert.Equal(Program.RoamPathReject.Ok, v.Reject);
    }

    [Fact]
    public void Same_global_path_judged_from_either_side_of_the_border_gives_the_same_verdict()
    {
        // the Test 2 regression: one physical path, two frames — the verdict must not depend on
        // which side she is standing on.
        var primsA = new[] { Deck(120, 232, 136, 256), Deck(120, 256, 136, 280) };
        var edgesA = Program.ComeEdgeFlags(Cur, new[] { North }, North);
        var vA = Verdict(new Vector3(128, 240, 20.8f), new Vector3(128, 272, 20.8f), primsA,
            water: DeckWater, edges: edgesA);

        var off = SimGeo.Offset(North, Cur);   // (0,-256,0): frame A expressed in frame B
        var primsB = primsA.Select(p => Program.RoamPrimShift(p, off)).ToArray();
        var edgesB = Program.ComeEdgeFlags(North, new[] { Cur }, Cur);
        var vB = Verdict(new Vector3(128, -16, 20.8f), new Vector3(128, 16, 20.8f), primsB,
            water: DeckWater, edges: edgesB);

        Assert.Equal(Program.RoamPathReject.Ok, vA.Reject);
        Assert.Equal(vA.Reject, vB.Reject);
    }

    [Fact]
    public void Neighbour_shore_above_its_own_water_but_below_current_water_is_ok()
    {
        // current region: ground 20.5, water 20.2. South neighbour: ground 20.0, water 19.0.
        // Judged with the current region's water everywhere (the old way) the neighbour half
        // reads as underwater (20.0 < 20.2); with per-region water it is dry land.
        Func<float, float, float?> ground = (_, y) => y >= 0 ? 20.5f : 20.0f;
        var neighbours = new List<(Vector3, float)> { (new Vector3(0, -256, 0), 19.0f) };
        Func<float, float, float> water = (x, y) => Program.ComeWaterAt(x, y, 256, 256, 20.2f, neighbours);
        var edges = Program.ComeEdgeFlags(Cur, new[] { South }, South);
        var v = Verdict(new Vector3(128, 16, 20.5f), new Vector3(128, -16, 20.5f),
            Array.Empty<Program.RoamPrim>(), ground, water, edges);
        Assert.Equal(Program.RoamPathReject.Ok, v.Reject);
    }

    [Fact]
    public void ComeWaterAt_picks_the_owning_regions_water()
    {
        var neighbours = new List<(Vector3, float)> { (new Vector3(0, -256, 0), 19.0f) };
        Assert.Equal(20.2f, Program.ComeWaterAt(128, 8, 256, 256, 20.2f, neighbours));     // inside the current region
        Assert.Equal(19.0f, Program.ComeWaterAt(128, -8, 256, 256, 20.2f, neighbours));    // inside the south neighbour
        Assert.Equal(20.2f, Program.ComeWaterAt(300, 8, 256, 256, 20.2f, neighbours));     // unknown owner -> current region's
    }

    [Fact]
    public void A_real_wall_across_the_path_still_rejects_as_Wall_with_the_sample_logged()
    {
        var wall = new Program.RoamPrim(120, 140, 136, 144, 22f);   // top 2 m above the flat ground
        var v = Verdict(new Vector3(128, 128, 20f), new Vector3(128, 160, 20f), new[] { wall },
            edges: (true, true, true, true));
        Assert.Equal(Program.RoamPathReject.Wall, v.Reject);
        Assert.InRange(v.AtDist, 11.9f, 12.1f);
        Assert.InRange(v.AtPoint.Y, 139.9f, 140.1f);
        Assert.Equal(22f, v.AtPoint.Z);
    }

    [Fact]
    public void A_path_toward_a_void_edge_with_no_neighbour_still_rejects_as_Edge()
    {
        var v = Verdict(new Vector3(128, 16, 20f), new Vector3(128, -16, 20f),
            Array.Empty<Program.RoamPrim>(), edges: (false, false, false, false));
        Assert.Equal(Program.RoamPathReject.Edge, v.Reject);
        Assert.True(v.AtDist > 0);
    }

    [Fact]
    public void RoamPathCheck_reports_the_tripping_sample_index()
    {
        var samples = new[]
        {
            new Program.RoamPathSample(0f, 20f, false, false),
            new Program.RoamPathSample(1f, 20f, false, false),
            new Program.RoamPathSample(2f, 21f, false, false),   // +1.0 m step up > 0.6 -> Wall here
        };
        var r = Program.RoamPathCheck(samples, out int bad);
        Assert.Equal(Program.RoamPathReject.Wall, r);
        Assert.Equal(2, bad);
        Assert.Equal(Program.RoamPathReject.Ok, Program.RoamPathCheck(new[] { samples[0], samples[1] }, out int none));
        Assert.Equal(-1, none);
    }

    [Fact]
    public void Different_owner_or_zero_owner_neighbor_still_clears_its_edge_flag()
    {
        // Galatea 011 condition 1: ComeEdgeFlags takes handles only — there is no owner input to
        // consult, so a connected adjacent sim clears its edge whatever owner it reports (same,
        // different, or UUID.Zero). RoamNeighborAllowed is the autonomous-wander fence and is
        // deliberately not part of this: David explicitly asked her to come.
        var f = Program.ComeEdgeFlags(Cur, new[] { South }, 0);
        Assert.True(f.s);
        Assert.False(f.n); Assert.False(f.e); Assert.False(f.w);
    }

    [Fact]
    public void Davids_own_region_clears_its_edge_flag_even_when_not_in_the_connected_list()
    {
        var f = Program.ComeEdgeFlags(Cur, Array.Empty<ulong>(), North);
        Assert.True(f.n);
        Assert.False(f.s); Assert.False(f.e); Assert.False(f.w);
    }

    [Fact]
    public void Edge_flags_ignore_same_region_far_and_zero_handles_and_mark_diagonals()
    {
        var f = Program.ComeEdgeFlags(Cur, new[] { Cur, H(1005, 1000), 0UL }, H(1001, 1001));
        Assert.True(f.n); Assert.True(f.e);    // the diagonal target marks both its directions
        Assert.False(f.s); Assert.False(f.w);
    }

    [Fact]
    public void RoamPrimShift_moves_an_axis_aligned_footprint_by_the_region_offset()
    {
        var p = new Program.RoamPrim(10, 10, 20, 20, 30f);
        var s = Program.RoamPrimShift(p, new Vector3(0, -256, 0));
        Assert.True(s.Contains(15, -241));
        Assert.False(s.Contains(15, 15));
        Assert.Equal(30f, s.Top);
        // and the support height follows the shifted footprint
        Assert.Equal(30f, Program.RoamSupportZ(15, -241, 20f, 29f, new[] { s }));
    }

    [Fact]
    public void RoamPrimShift_moves_a_rotated_footprint_centre_and_keeps_its_yaw()
    {
        float c = MathF.Cos(MathF.PI / 4), sn = MathF.Sin(MathF.PI / 4);
        var p = new Program.RoamPrim(90, 90, 110, 110, 25f, c, sn, 5f, 8f);
        var s = Program.RoamPrimShift(p, new Vector3(256, 0, 0));
        Assert.True(s.Contains(356, 100));    // the shifted centre
        Assert.False(s.Contains(100, 100));   // the old centre no longer counts
        Assert.Equal(p.CosYaw, s.CosYaw); Assert.Equal(p.SinYaw, s.SinYaw);
        Assert.Equal(p.Hx, s.Hx); Assert.Equal(p.Hy, s.Hy);
    }

    [Fact]
    public void Void_edge_check_handles_out_of_frame_coordinates_in_all_four_directions()
    {
        // (x, y, sx, sy, margin, hasWest, hasEast, hasSouth, hasNorth) — out-of-frame coordinates
        // are only "too close to the void" when the crossed direction has no region beyond it.
        // y < 0 (the south neighbour's ground, expressed in this frame)
        Assert.True(Program.RoamTooCloseToVoidEdge(128, -4, 256, 256, 8f, false, false, false, false));
        Assert.False(Program.RoamTooCloseToVoidEdge(128, -4, 256, 256, 8f, false, false, true, false));
        // y > 256
        Assert.True(Program.RoamTooCloseToVoidEdge(128, 260, 256, 256, 8f, false, false, false, false));
        Assert.False(Program.RoamTooCloseToVoidEdge(128, 260, 256, 256, 8f, false, false, false, true));
        // x < 0
        Assert.True(Program.RoamTooCloseToVoidEdge(-4, 128, 256, 256, 8f, false, false, false, false));
        Assert.False(Program.RoamTooCloseToVoidEdge(-4, 128, 256, 256, 8f, true, false, false, false));
        // x > 256
        Assert.True(Program.RoamTooCloseToVoidEdge(260, 128, 256, 256, 8f, false, false, false, false));
        Assert.False(Program.RoamTooCloseToVoidEdge(260, 128, 256, 256, 8f, false, true, false, false));
    }

    [Fact]
    public void Stale_old_frame_position_measures_the_true_global_miss_not_226_9_m()
    {
        // 2026-12-11 live Test 2: after the cross-region teleport to David in Xaara Artisan Park
        // (south of Xaara), SimPosition still read her old Xaara-frame <47.2,12.1> for a tick and
        // the same-frame distance against his Artisan-Park-local spot <46,239> invented a 226.9 m
        // miss. Paired with its own region handle, the same stale position measures ~29 m.
        ulong xaara = H(1000, 1001), artisanPark = H(1000, 1000);
        var stale = new Vector3(47.2f, 12.1f, 22.2f);   // Xaara-frame, pre-teleport
        var naive = new Vector2(stale.X - 46f, stale.Y - 239f).Length();
        Assert.InRange(naive, 226f, 228f);
        var spot = Program.RoamToGlobal(artisanPark, 46f, 239f);
        var global = Program.RoamArrivalDistM(xaara, stale, spot.x, spot.y);
        Assert.InRange(global, 28f, 30f);
    }
}
