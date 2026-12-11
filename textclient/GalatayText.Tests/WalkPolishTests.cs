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

    [Fact]
    public void Final_stop_trigger_is_the_plain_tolerance_when_she_is_still()
    {
        Assert.Equal(1.5f, Program.FinalStopTriggerM(1.5f, 0f), 3);
        Assert.True(Program.FinalStopTriggerM(1.0f, 3f) >= 1.0f, "the trigger never shrinks the caller's tolerance");
    }

    [Fact]
    public void Final_stop_trigger_adds_the_expected_coast_at_walk_and_run_speed()
    {
        // live evidence: ~1.2 m of coast after the stop at ~2.2 m/s walk (11:40), ~2.3 m at ~3.1 m/s (10:38)
        Assert.InRange(Program.FinalStopTriggerM(1.5f, 2.2f), 2.9f, 3.2f);
        Assert.InRange(Program.FinalStopTriggerM(1.5f, 3.2f), 3.6f, 3.9f);
    }

    [Fact]
    public void Final_stop_trigger_coast_is_capped()
    {
        Assert.Equal(4.0f, Program.FinalStopTriggerM(1.5f, 6f), 3);   // 1.5 + the 2.5 m cap, not 1.5 + 4.2
    }

    [Fact]
    public void A_final_leg_escalates_to_the_forward_key_cancel_at_the_first_still_moving_check()
    {
        Assert.True(Program.StopEscalatesToCancel(Program.WalkStop.Soft, 1));    // final (Soft) leg: first check
        Assert.True(Program.StopEscalatesToCancel(Program.WalkStop.Soft, 2));
        Assert.False(Program.StopEscalatesToCancel(Program.WalkStop.Cancel, 1)); // other stops keep the old ladder
        Assert.True(Program.StopEscalatesToCancel(Program.WalkStop.Cancel, 2));
        Assert.False(Program.StopEscalatesToCancel(Program.WalkStop.Chain, 1));  // chained pieces never stop at all
    }

    [Fact]
    public void A_recovery_detour_over_a_big_drop_is_refused()
    {
        // live 2026-12-11 11:53 (Galatea's 016): stalled on the Xaara bridge deck (z 22.2), the +2 m side
        // offset's detour point was over the river — terrain ~10 m below her — and she walked off the deck
        // into the water; four recoveries marched her east and the walk gave up 2.8 m from the goal
        Assert.False(Program.RecoveryDetourOk(12.2f, 22.2f));
        Assert.False(Program.RecoveryDetourOk(19.1f, 22.2f));   // 3.1 m below her: just past the limit
    }

    [Fact]
    public void A_recovery_detour_on_real_ground_is_allowed()
    {
        Assert.True(Program.RecoveryDetourOk(22.2f, 22.2f));    // level ground
        Assert.True(Program.RecoveryDetourOk(19.3f, 22.2f));    // 2.9 m below: a slope detour, allowed
        Assert.True(Program.RecoveryDetourOk(25.0f, 22.2f));    // uphill detour: allowed
        Assert.True(Program.RecoveryDetourOk(null, 22.2f));     // ground unknown (e.g. across a border): as today
    }
}
