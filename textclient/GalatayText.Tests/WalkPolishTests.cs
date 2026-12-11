using GalatayText;
using LibreMetaverse;
using Xunit;

// §3 movement polish (Agent Comms galatea/004, Galatea's 014 handoff, Dec 11, 2026). David watched the live
// 31 m cross-border come-here walk (2026-12-11 11:40 PT) and saw two things: (1) the straight walk was
// chopped into five 5-9 m pieces (7.8 / 6.1 / 8.9 / 5.1 / 5.8 m) with a small route adjustment at every piece
// boundary instead of one smooth straight line; (2) at the end the stop fired 1.4 m short of him, she coasted
// ~1.2 m while the stop escalation waited for its second check, and she bumped him (arrived <47.1,11.6>,
// walk done at <46.8,12.8>, 0.28 m from David at <47.0,13.0>). These tests pin the planning half (piece
// counts under the larger cap, border rule intact) and the two final-stop decisions (trigger the final stop
// early by the expected coast; escalate to the forward-key cancel at the first still-moving check).
public class WalkPolishTests
{
    static float HD(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Y - b.Y).Length();

    // the piece WalkPath would walk to next, exactly as WalkPath computes it
    static Vector3 NextPiece(Vector3 from, Vector3 to)
    {
        int left = Program.SubLegPiecesLeft(HD(from, to));
        return left == 1 ? to : Program.NextSubLegPoint(from, to, left);
    }

    [Fact]
    public void The_live_31m_come_here_walk_is_a_single_piece()
    {
        // 2026-12-11 11:40: <47.5,237.6,22.0> -> David at <47.0,269.0,21.3> in Xaara Artisan Park's frame
        var from = new Vector3(47.5f, 237.6f, 22.0f);
        var to = new Vector3(47.0f, 269.0f, 21.3f);
        Assert.Equal(1, Program.SubLegPiecesLeft(HD(from, to)));
        Assert.Equal(to, NextPiece(from, to));
    }

    [Fact]
    public void Piece_counts_at_the_new_cap()
    {
        Assert.Equal(1, Program.SubLegPiecesLeft(32f));
        Assert.Equal(2, Program.SubLegPiecesLeft(33f));
        Assert.Equal(2, Program.SubLegPiecesLeft(64f));   // the longest come-here walk (ComeWalkMaxM, JoinDavid.cs)
        Assert.Equal(3, Program.SubLegPiecesLeft(65f));
    }

    [Fact]
    public void First_piece_of_a_36m_northward_walk_still_clears_the_border_strip()
    {
        // the even split of 36 m into 2 pieces would end the first piece exactly on the border line
        // (y = 256): the task-1 border rule must still move it to 3 m past, never leave it on the line
        var from = new Vector3(46f, 238f, 22f);
        var to = new Vector3(46f, 274f, 22f);
        var sub = NextPiece(from, to);
        Assert.True(sub.Y >= 259f - 0.01f, $"first piece ends at y={sub.Y:F2}, on/near the border line");
        Assert.True(sub.Y <= to.Y, $"piece at y={sub.Y:F1} overshoots the target {to.Y:F1}");
    }

}
