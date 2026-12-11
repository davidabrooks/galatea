using GalatayText;
using LibreMetaverse;
using Xunit;

namespace GalatayText.Tests;

/// <summary>2026-11-11 David: "come here" from David Nightingale works at any distance or sim.
/// Other-sim with no map location: IM him asking for a teleport offer — never a lure request.</summary>
public class DavidComeHereTests
{
    [Fact]
    public void Far_same_region_local_chat_from_David_approaches()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: false,
            sameRegion: true, positionKnown: true, dist: 80f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.Approach, p.action);
    }

    [Fact]
    public void IM_same_region_from_David_approaches_even_when_far()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: true, positionKnown: true, dist: 200f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.Approach, p.action);
    }

    [Fact]
    public void IM_other_region_with_map_location_teleports()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: false, positionKnown: false, dist: -1f, mapLocationKnown: true);
        Assert.Equal(Program.ComeHereAction.TeleportToLocation, p.action);
    }

    [Fact]
    public void IM_other_region_without_map_asks_for_a_teleport_offer_and_never_sends_a_lure_request()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: false, positionKnown: false, dist: -1f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.AskForTeleportOffer, p.action);
        Assert.NotEqual("RequestLure", p.action.ToString());
        Assert.Equal("I can't get to you from here, could you send me a TP?", Program.DavidComeHereAskTpIm);
        Assert.DoesNotContain("lure request", Program.DavidComeHereAskTpIm, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Local_chat_from_David_still_approaches_when_region_is_unknown()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: false,
            sameRegion: null, positionKnown: false, dist: -1f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.Approach, p.action);
    }

    [Fact]
    public void Non_David_far_local_chat_does_not_approach()
    {
        var p = Program.PlanComeHere(isDavid: false, isComeRequest: true, im: false,
            sameRegion: true, positionKnown: true, dist: 25f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.None, p.action);
        // 19 m is past the 5 m wander pause but within the old 20 m come cap
        var near = Program.PlanComeHere(isDavid: false, isComeRequest: true, im: false,
            sameRegion: true, positionKnown: true, dist: 19f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.Approach, near.action);
    }

    [Fact]
    public void Non_David_nearby_local_chat_still_approaches()
    {
        var p = Program.PlanComeHere(isDavid: false, isComeRequest: true, im: false,
            sameRegion: true, positionKnown: true, dist: 12f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.Approach, p.action);
        Assert.Equal(20f, Program.OtherComeLocalMaxM);
        Assert.Equal(40f, Program.OtherComeImMaxM);
    }

    [Fact]
    public void Come_here_is_David_only_for_other_regions()
    {
        var p = Program.PlanComeHere(isDavid: false, isComeRequest: true, im: true,
            sameRegion: false, positionKnown: false, dist: -1f, mapLocationKnown: true);
        Assert.Equal(Program.ComeHereAction.None, p.action);
    }

    // 2026-12-11 task 3: David just across an adjacent border, close enough to walk to in a
    // reasonable time, is an Approach (walk) — the decision is distance, not same/different region.
    [Fact]
    public void IM_other_region_close_across_border_from_David_walks()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: false, positionKnown: true, dist: 11f, mapLocationKnown: true);
        Assert.Equal(Program.ComeHereAction.Approach, p.action);
    }

    [Fact]
    public void IM_other_region_at_walk_range_edge_across_border_from_David_walks()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: false, positionKnown: true, dist: Program.ComeWalkMaxM, mapLocationKnown: true);
        Assert.Equal(Program.ComeHereAction.Approach, p.action);
    }

    [Fact]
    public void IM_other_region_far_across_border_from_David_teleports()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: false, positionKnown: true, dist: 150f, mapLocationKnown: true);
        Assert.Equal(Program.ComeHereAction.TeleportToLocation, p.action);
    }

    [Fact]
    public void IM_other_region_far_across_border_without_map_asks_for_a_teleport_offer()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: false, positionKnown: true, dist: 150f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.AskForTeleportOffer, p.action);
    }

    // Same region stays Approach at any distance (GoToDavid walks or teleports in-region),
    // as an explicit test alongside the two existing far same-region tests.
    [Fact]
    public void Same_region_David_beyond_walk_range_still_approaches()
    {
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: true, im: true,
            sameRegion: true, positionKnown: true, dist: 150f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.Approach, p.action);
    }

    [Fact]
    public void Hearing_checks_are_not_come_requests()
    {
        Assert.False(Program.IsComeRequest("can you hear me babe?"));
        var p = Program.PlanComeHere(isDavid: true, isComeRequest: false, im: false,
            sameRegion: true, positionKnown: true, dist: 80f, mapLocationKnown: false);
        Assert.Equal(Program.ComeHereAction.None, p.action);
    }

    // Task 3 (sign-off condition): a friend-map result converted for planning — the current region's
    // handle is explicitly same-region; an adjacent handle converts into the current frame; a far
    // handle is neither, and its FramePos stays raw local coords (not a walkable frame position).
    static readonly ulong TestCurHandle = Utils.UIntsToLong(256000, 256000);

    [Fact]
    public void Map_result_in_current_region_is_same_region()
    {
        var loc = new Vector3(45f, 7f, 0f);
        var m = Program.MapSpotToFrame(TestCurHandle, TestCurHandle, loc);
        Assert.True(m.SameRegion);
        Assert.False(m.Adjacent);
        Assert.Equal(loc, m.FramePos);
    }

    [Fact]
    public void Map_result_in_adjacent_region_converts_to_current_frame()
    {
        var north = Utils.UIntsToLong(256000, 256256);
        var m = Program.MapSpotToFrame(TestCurHandle, north, new Vector3(45f, 7f, 22f));
        Assert.False(m.SameRegion);
        Assert.True(m.Adjacent);
        Assert.Equal(new Vector3(45f, 263f, 22f), m.FramePos);
    }

    [Fact]
    public void Map_result_in_far_region_is_not_same_or_adjacent()
    {
        var far = Utils.UIntsToLong(256000 + 2560, 256000);
        var m = Program.MapSpotToFrame(TestCurHandle, far, new Vector3(45f, 7f, 22f));
        Assert.False(m.SameRegion);
        Assert.False(m.Adjacent);
    }
}
