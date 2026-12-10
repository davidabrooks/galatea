using GalatayText;
using LibreMetaverse;
using Xunit;

// Task 1 (Agent Comms galatea/002-border-turnback, Dec 10, 2026): walk_to turned back right after crossing a
// region border (live Dec 7, 17:22 PT, Xaara Artisan Park -> Xaara). Cause: WalkPath's even split put the
// first piece-end at y = 256.1, 0.1 m past the N border, and WalkLeg re-issued the autopilot to that point
// after the crossing even when she had already carried past it, so she turned back to the border line.
// These tests pin the planning half: a sub-leg piece never ends in the thin strip just past a border.
public class BorderTurnbackTests
{
    static float HD(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Y - b.Y).Length();

    // the piece WalkPath would walk to next, exactly as WalkPath computes it
    static Vector3 NextPiece(Vector3 from, Vector3 to)
    {
        int left = Program.SubLegPiecesLeft(HD(from, to));
        return left == 1 ? to : Program.NextSubLegPoint(from, to, left);
    }

    [Fact]
    public void North_crossing_piece_does_not_end_on_the_border_line()
    {
        // the logged walk: <46.1,250.1,22.2> -> <46.0,262.0,22.0>, 12 m, first piece was <46.1,256.1> (0.1 m past)
        var from = new Vector3(46.1f, 250.1f, 22.2f);
        var to = new Vector3(46.0f, 262.0f, 22.0f);
        var sub = NextPiece(from, to);
        Assert.True(sub.Y >= 259f - 0.01f, $"piece ends at y={sub.Y:F2}, in the strip past the border");
        Assert.True(sub.Y <= to.Y, $"piece at y={sub.Y:F1} overshoots the target {to.Y:F1}");
        Assert.True(HD(from, sub) <= Program.WalkSubLegMaxM + 3f, "piece stays a short hop");
    }

    [Fact]
    public void South_crossing_piece_does_not_end_on_the_border_line()
    {
        // mirror: Xaara -> Xaara Artisan Park, <46.1,5.9> -> <46.0,-6.0> in the old region's frame
        var from = new Vector3(46.1f, 5.9f, 22.2f);
        var to = new Vector3(46.0f, -6.0f, 22.0f);
        var sub = NextPiece(from, to);
        Assert.True(sub.Y <= -3f + 0.01f, $"piece ends at y={sub.Y:F2}, in the strip past the border");
        Assert.True(sub.Y >= to.Y, $"piece at y={sub.Y:F1} overshoots the target {to.Y:F1}");
    }

    [Fact]
    public void Piece_ending_well_past_the_border_is_unchanged()
    {
        // 30 m northward walk starting 2 m before the border: the even split lands ~13 m past it, no adjustment
        var from = new Vector3(10f, 254f, 20f);
        var to = new Vector3(10f, 284f, 20f);
        var sub = NextPiece(from, to);
        var even = from + (to - from) * (1f / Program.SubLegPiecesLeft(HD(from, to)));
        Assert.Equal(even.Y, sub.Y, 3);
    }

    [Fact]
    public void In_region_piece_end_is_unchanged()
    {
        var from = new Vector3(10f, 10f, 20f);
        var to = new Vector3(10f, 30f, 20f);
        var sub = NextPiece(from, to);
        var even = from + (to - from) * (1f / Program.SubLegPiecesLeft(HD(from, to)));
        Assert.Equal(even.Y, sub.Y, 3);
    }

    [Fact]
    public void Passed_target_after_a_north_crossing_is_detected()
    {
        // 17:20 crossing: she settled in Xaara at y = 1.1, the shifted piece target was y = 0.2 (behind her);
        // the frame shift for a north crossing is (0,-256)
        Assert.True(Program.TargetPassedAfterCrossing(
            new Vector3(46.1f, 1.1f, 22.2f), new Vector3(46.1f, 0.2f, 22.1f), new Vector3(0f, -256f, 0f)));
    }

    [Fact]
    public void Target_ahead_after_a_north_crossing_is_not_passed()
    {
        Assert.False(Program.TargetPassedAfterCrossing(
            new Vector3(46.1f, 0.0f, 22.2f), new Vector3(46.0f, 6.0f, 22.0f), new Vector3(0f, -256f, 0f)));
    }

    [Fact]
    public void Passed_target_after_a_south_crossing_is_detected()
    {
        // southbound mirror: settled at y = 254.4 in the new region, shifted target y = 255.9 (behind her);
        // the frame shift for a south crossing is (0,+256)
        Assert.True(Program.TargetPassedAfterCrossing(
            new Vector3(46.1f, 254.4f, 22.2f), new Vector3(46.1f, 255.9f, 22.1f), new Vector3(0f, 256f, 0f)));
        Assert.False(Program.TargetPassedAfterCrossing(
            new Vector3(46.1f, 255.0f, 22.2f), new Vector3(46.0f, 250.0f, 22.0f), new Vector3(0f, 256f, 0f)));
    }

    [Fact]
    public void Final_target_just_past_the_border_is_not_overshot()
    {
        // the walk's final target is itself only 1 m past the border: the piece must end AT the target,
        // not pushed 3 m past it into the neighbour
        var from = new Vector3(46.1f, 250.1f, 22.2f);
        var to = new Vector3(46.0f, 257.0f, 22.0f);
        var sub = Program.NextSubLegPoint(from, to, 2);
        Assert.True(sub.Y <= to.Y, $"piece at y={sub.Y:F1} overshoots the final target {to.Y:F1}");
    }
}
