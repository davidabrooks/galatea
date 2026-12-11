using System;
using System.Collections.Generic;
using GalatayText;
using LibreMetaverse;
using Xunit;

namespace GalatayText.Tests;

/// <summary>2026-12-11 follow-up to the 015 handback proposal (approved in Galatea's 019):
/// ComeSupportZ loaded prims only from the current sim, so a come-here target standing on a
/// neighbour's structure read the neighbour's bare terrain — live 11:52: David on the bridge
/// deck (z 24) across the south border came out as dest z=10 (the riverbed), and WalkPath aimed
/// below the deck the whole way. These tests pin the new pure composition: per-region prim
/// groups shifted into the current frame by their ViewSims offset (the PR #542 pattern), with
/// today's behaviour preserved when a neighbour contributes nothing. On the pre-fix code this
/// file does not compile (ComeSupportZAt does not exist) — that compile failure is the red step
/// for this change (recorded in the PR).</summary>
public class ComeSupportZTests
{
    // the 11:52 bridge: she stands in the current region at z 22.2; David is across the south
    // border at current-frame (45,-18), on a deck whose top is 24; the terrain under the deck
    // (what GroundAny resolves there) is the riverbed at 10.
    static readonly Vector3 DavidOnTheDeck = new(45, -18, 10);
    const float HerZ = 22.2f;
    const float Riverbed = 10f;

    // the deck prim in the SOUTH neighbour's own frame: it covers (45,238) there, top 24.
    static Program.RoamPrim DeckInNeighbourFrame => new(38, 230, 52, 246, 24f);
    static readonly Vector3 SouthOff = new(0, -256, 0);

    static (IReadOnlyList<Program.RoamPrim> prims, Vector3 off) Group(Vector3 off, params Program.RoamPrim[] prims)
        => (prims, off);

    [Fact]
    public void Cross_border_deck_prim_beats_the_neighbours_bare_terrain()
    {
        var groups = new[]
        {
            Group(Vector3.Zero),                          // current sim: nothing at the target
            Group(SouthOff, DeckInNeighbourFrame),        // south neighbour: the deck, its own frame
        };
        var z = Program.ComeSupportZAt(DavidOnTheDeck, Riverbed, HerZ, groups);
        Assert.Equal(24f, z);
    }

    [Fact]
    public void Unstreamed_neighbour_falls_back_to_terrain_as_before()
    {
        // no neighbour group at all (not connected / not streamed): the terrain decides,
        // exactly what the pre-fix code returned for this spot.
        var noNeighbour = new[] { Group(Vector3.Zero) };
        Assert.Equal(Riverbed, Program.ComeSupportZAt(DavidOnTheDeck, Riverbed, HerZ, noNeighbour));
        // a streamed neighbour whose prims do not reach the target changes nothing either.
        var emptyNeighbour = new[] { Group(Vector3.Zero), Group(SouthOff) };
        Assert.Equal(Riverbed, Program.ComeSupportZAt(DavidOnTheDeck, Riverbed, HerZ, emptyNeighbour));
        // nothing known at all (no prims, no terrain): her own height, as before.
        Assert.Equal(HerZ, Program.ComeSupportZAt(DavidOnTheDeck, null, HerZ, noNeighbour));
    }

    [Fact]
    public void A_neighbour_prim_that_does_not_cover_the_target_does_not_support_it()
    {
        var elsewhere = new Program.RoamPrim(100, 230, 110, 246, 24f);   // same neighbour, wrong x
        var groups = new[] { Group(Vector3.Zero), Group(SouthOff, elsewhere) };
        Assert.Equal(Riverbed, Program.ComeSupportZAt(DavidOnTheDeck, Riverbed, HerZ, groups));
    }

    [Fact]
    public void A_current_region_prim_does_not_leak_across_the_border()
    {
        // a deck at (45,238) in the CURRENT region must not hold up a target at (45,-18):
        // each group is judged in its own frame, shifted only by its own offset.
        var homeDeck = new Program.RoamPrim(38, 230, 52, 246, 24f);
        var groups = new[] { Group(Vector3.Zero, homeDeck), Group(SouthOff) };
        Assert.Equal(Riverbed, Program.ComeSupportZAt(DavidOnTheDeck, Riverbed, HerZ, groups));
        // ...while the same deck does support its own point, in its own region.
        Assert.Equal(24f, Program.ComeSupportZAt(new Vector3(45, 238, 10), Riverbed, HerZ, groups));
    }

    [Fact]
    public void Same_region_verdict_is_unchanged()
    {
        var floor = new Program.RoamPrim(40, 40, 60, 60, 22f);
        var groups = new[] { Group(Vector3.Zero, floor) };
        var prims = new[] { floor };
        // on the floor: the prim top, identical to a direct RoamSupportZ over the same prims
        Assert.Equal(22f, Program.ComeSupportZAt(new Vector3(50, 50, 0), 20f, HerZ, groups));
        Assert.Equal(Program.RoamSupportZ(50, 50, 20f, HerZ, prims),
                     Program.ComeSupportZAt(new Vector3(50, 50, 0), 20f, HerZ, groups));
        // off the floor: the terrain, again identical
        Assert.Equal(20f, Program.ComeSupportZAt(new Vector3(100, 100, 0), 20f, HerZ, groups));
        Assert.Equal(Program.RoamSupportZ(100, 100, 20f, HerZ, prims),
                     Program.ComeSupportZAt(new Vector3(100, 100, 0), 20f, HerZ, groups));
    }
}
