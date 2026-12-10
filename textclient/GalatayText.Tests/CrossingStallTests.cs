using GalatayText;
using LibreMetaverse;
using Xunit;

// Task 2 (Agent Comms galatea/003-border-walk-stall, Dec 10, 2026): a walk_to that crossed Xaara ->
// Xaara Artisan Park by the border push stalled ~30 s in "crossing a region border", 3.7 m short of its
// target, until the next walk_to cancelled it. Cause: a late duplicate CrossedRegion notice (the second
// transport, the event queue) arrived AFTER the fast hand-over had already changed her region and the
// crossing watch had settled to Idle — and it named the region she was already in (the log's stray
// "crossing  into region 27F0000041200 from Xaara Artisan Park": SimGeo.Dir is "" only for the current
// region, and 27F0000041200 is grid (639,1042), Xaara Artisan Park itself). CrossingWatch.Begin had no
// guard for that, so it re-opened the watch to Phase.Crossing with From == To == her current region; no
// SimChanged can ever follow, and WalkLeg waited on Phase.Crossing (extending its own deadline each
// pass) until the watch's 30 s CrossTimeout. These tests pin the state machine and WalkLeg's wait rule.
public class CrossingStallTests
{
    // a mainland-like pair: Xaara-like region and the neighbour south of it
    static ulong H(uint gx, uint gy) => SimGeo.Handle(gx * 256, gy * 256);
    static readonly ulong North = H(1000, 1001), South = H(1000, 1000);
    static readonly DateTime T0 = new(2026, 12, 10, 11, 50, 6);

    [Fact]
    public void Notice_naming_the_current_region_does_not_open_a_crossing()
    {
        var w = new CrossingWatch();
        var r = w.Begin(T0, South, South, ao: true, seated: false, UUID.Zero);
        Assert.Null(r);
        Assert.Equal(CrossingWatch.Phase.Idle, w.State);
    }

    [Fact]
    public void Late_duplicate_notice_after_settling_does_not_reopen_the_crossing()
    {
        // the logged 11:50:06 sequence, with the crossing timeline's ms marks: CrossedRegion, SimChanged
        // +2 ms, settled +5 ms (fast hand-over), then the event-queue duplicate at ~+175 ms naming the
        // region she is already in
        var w = new CrossingWatch();
        Assert.NotNull(w.Begin(T0, North, South, ao: true, seated: false, UUID.Zero));
        Assert.Equal(CrossingWatch.Phase.Crossing, w.State);
        Assert.NotNull(w.SimChanged(T0.AddMilliseconds(2), North, South, teleport: false, ao: true, seated: false, UUID.Zero));
        Assert.Equal(CrossingWatch.Phase.Settling, w.State);
        Assert.NotNull(w.Observe(T0.AddMilliseconds(5), selfSeen: true, hudSeen: true));
        Assert.Equal(CrossingWatch.Phase.Idle, w.State);

        var late = w.Begin(T0.AddMilliseconds(175), South, South, ao: true, seated: false, UUID.Zero);
        Assert.Null(late);
        Assert.Equal(CrossingWatch.Phase.Idle, w.State);
        // and no phantom STUCK 30 s later: the watch is Idle, Observe has nothing to time out
        Assert.Null(w.Observe(T0.AddSeconds(31), selfSeen: true, hudSeen: true));
        Assert.Equal(CrossingWatch.Phase.Idle, w.State);
    }

    [Fact]
    public void Real_crossing_notice_still_opens_and_settles()
    {
        var w = new CrossingWatch();
        Assert.NotNull(w.Begin(T0, North, South, ao: true, seated: false, UUID.Zero));
        Assert.Equal(CrossingWatch.Phase.Crossing, w.State);
        // the second transport's duplicate of the SAME crossing is dropped while it is in flight
        Assert.Null(w.Begin(T0.AddMilliseconds(50), North, South, ao: true, seated: false, UUID.Zero));
        Assert.Equal(CrossingWatch.Phase.Crossing, w.State);
        Assert.NotNull(w.SimChanged(T0.AddSeconds(1), North, South, teleport: false, ao: true, seated: false, UUID.Zero));
        Assert.Equal(CrossingWatch.Phase.Settling, w.State);
        Assert.NotNull(w.Observe(T0.AddSeconds(2), selfSeen: true, hudSeen: true));
        Assert.Equal(CrossingWatch.Phase.Idle, w.State);
    }

    [Fact]
    public void Walk_waits_only_while_still_in_the_legs_frame_region()
    {
        // still in the region the leg's target/goal are framed in, hand-over in flight: wait
        Assert.True(Program.WaitForCrossing(CrossingWatch.Phase.Crossing, South, South));
        // the region already changed (even if a stale watch still says Crossing): do NOT wait —
        // fall through to the frame-change branch that re-aims in the new region
        Assert.False(Program.WaitForCrossing(CrossingWatch.Phase.Crossing, South, North));
        // any other watch phase never waits
        Assert.False(Program.WaitForCrossing(CrossingWatch.Phase.Settling, South, South));
        Assert.False(Program.WaitForCrossing(CrossingWatch.Phase.Idle, South, South));
        Assert.False(Program.WaitForCrossing(CrossingWatch.Phase.Failed, South, South));
    }
}
