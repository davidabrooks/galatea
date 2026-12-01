using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GalatayText;
using Xunit;
// 2026-11-30 17:31 relog after the PR 508 deploy (David: "you look ok now but it was slow. you should be able to handle slow servers"):
// the sim rezzed nothing of ours from +9 s to +53 s, the head came at +64 s, the EvoX prep threw at +60 s, and two Kay pieces the sim skipped
// waited for the +73.6 s outfit re-wear. Times below are that login's, as seconds after the login (17:32:03 PT).
public class LoginPaceTests
{
    static readonly DateTime T0 = new(2026, 11, 30, 17, 32, 3);
    static DateTime At(double s) => T0.AddSeconds(s);
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void AttachPace_IsTheMedianOfRecentAnswers_FromTheLatestSend_NeverBelowNominal()
    {
        Assert.Equal(LoginPace.NominalAttachSec, LoginPace.AttachSec(Array.Empty<(DateTime, DateTime)>()));
        Assert.Equal(LoginPace.NominalAttachSec, LoginPace.AttachSec(new[] { (At(0), At(2)), (At(0), At(3)) }));            // a fast sim: nominal
        Assert.Equal(20, LoginPace.AttachSec(new[] { (At(0), At(18)), (At(0), At(20)), (At(0), At(25)) }), 3);           // steady slow sim
        // only the last Recent answers count: an old stall does not stretch the waits after the sim is quick again
        var answers = new List<(DateTime, DateTime)> { (At(0), At(60)), (At(0), At(61)) };
        for (int i = 0; i < LoginPace.Recent; i++) answers.Add((At(62 + i), At(64 + i)));
        Assert.Equal(LoginPace.NominalAttachSec, LoginPace.AttachSec(answers));
        Assert.Equal(LoginPace.NominalAttachSec, LoginPace.AttachSec(new[] { (At(10), At(5)) }));                          // seen before the send: ignored
    }

    [Fact] public void Scale_StretchesBetweenOneAndMax()
    {
        Assert.Equal(1, LoginPace.Scale(3));
        Assert.Equal(1, LoginPace.Scale(LoginPace.NominalAttachSec));
        Assert.Equal(2, LoginPace.Scale(LoginPace.NominalAttachSec * 2), 3);
        Assert.Equal(LoginPace.MaxScale, LoginPace.Scale(500));
        Assert.Equal(1, LoginPace.Scale(double.NaN));
        Assert.Equal(15000, LoginPace.Scaled(15000, 0.2));
        Assert.Equal(30000, LoginPace.Scaled(15000, 2));
        Assert.Equal(60000, LoginPace.Scaled(15000, 99));
    }

    [Fact] public void Stall_IsNoticedOnlyWhenNothingOfOursRezzesForAWhile()
    {
        var watch = At(0.9);   // the head, sent early
        Assert.False(LoginPace.StallNoticed(11, At(9), watch, At(12)));
        Assert.True(LoginPace.StallNoticed(11, At(9), watch, At(9 + LoginPace.StallSec)));   // 17:32 login: ~+17 s
        Assert.False(LoginPace.StallNoticed(0, At(9), watch, At(40)));                      // nothing missing
        Assert.False(LoginPace.StallNoticed(11, null, watch, At(5)));
        Assert.True(LoginPace.StallNoticed(11, null, watch, At(10)));
        Assert.False(LoginPace.StallNoticed(11, At(9), watch, At(20), scale: 2));            // a slow-but-steady sim gets longer
    }

    [Fact] public void Recovery_ResendsAsSoonAsTheSimAnswersAgain_NotDuringTheStall()
    {
        DateTime? stall = At(17);
        Assert.False(LoginPace.RecoveryResendDue(2, null, At(9), At(5), At(13), 0));           // the early restore trickle is no recovery
        Assert.False(LoginPace.RecoveryResendDue(2, stall, At(9), At(5), At(40), 0));          // still stalled: nothing came since
        Assert.False(LoginPace.RecoveryResendDue(2, stall, At(59), At(50), At(60), 0));        // the burst is still coming
        Assert.True(LoginPace.RecoveryResendDue(2, stall, At(59), At(50), At(62), 0));         // settled: send now (+62 s, not +73.6 s)
        Assert.False(LoginPace.RecoveryResendDue(2, stall, At(59), At(61), At(62), 0));        // we just sent
        Assert.False(LoginPace.RecoveryResendDue(0, stall, At(59), At(50), At(62), 0));
        Assert.False(LoginPace.RecoveryResendDue(2, stall, At(59), At(50), At(62), LoginPace.MaxRecoveryResends));
    }

    [Fact] public void CoverResend_WaitsStretchWithThePace_RecoveryGoesAtOnce_AndTheReWearKeepsAGap()
    {
        // scale 1 = the old clocks (LoginVeilRecoverTests keeps those)
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(60, 3, 0, false, false, false, true, false, scale: 3));
        Assert.Equal(VeilRecover.CoverStep.Reattach, VeilRecover.CoverResendStep(90.1, 3, 0, false, false, false, true, false, scale: 3));
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(151, 3, 1, false, false, false, true, false, scale: 3, sinceLastSendSec: 10));
        Assert.Equal(VeilRecover.CoverStep.WearOutfit, VeilRecover.CoverResendStep(151, 3, 1, false, false, false, true, false, scale: 3, sinceLastSendSec: 30));
        Assert.Equal(VeilRecover.CoverStep.GiveUp, VeilRecover.CoverResendStep(150 * LoginPace.MaxScale, 3, 2, true, false, false, true, false, scale: 99));
        Assert.Equal(VeilRecover.CoverStep.Reattach, VeilRecover.CoverResendStep(20, 3, 0, false, false, false, true, false, recovered: true));
        Assert.Equal(VeilRecover.CoverStep.Reattach, VeilRecover.CoverResendStep(62, 2, 2, false, false, false, true, true, recovered: true));  // veil on: still re-sent
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(66, 2, 3, false, false, false, true, false, sinceLastSendSec: 4));  // just re-sent: give it time
        Assert.Equal(VeilRecover.CoverStep.WearOutfit, VeilRecover.CoverResendStep(70, 2, 3, false, false, false, true, false, sinceLastSendSec: 8));
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(70, 0, 3, false, false, false, true, false, recovered: true));
    }

    /// <summary>The 17:32 login replayed through the pure steps: the two pieces the sim skipped go again at ~+62 s (it took the +73.6 s re-wear).</summary>
    [Fact] public void Replay_1732Login_SkippedPiecesGoAgainRightAfterTheBurst()
    {
        var arrivals = new[] { 3.0, 7, 9, 53, 53, 55, 55, 56, 56, 57, 59, 59, 59 }.Select(At).ToList();
        DateTime watch = At(0.9), lastSend = At(5); DateTime? stall = null, firstStall = null; int reattaches = 0, recoveries = 0; double firstRecovery = -1;
        for (double s = 5; s < 73.6; s += 0.5)
        {
            var now = At(s); DateTime? last = arrivals.Where(a => a <= now).DefaultIfEmpty().Max(); if (last == default(DateTime)) last = null;
            int missing = 2;   // Kay Bare Foot R, HandL
            if (stall == null && LoginPace.StallNoticed(missing, last, watch, now)) { stall = now; firstStall ??= now; }
            bool rec = LoginPace.RecoveryResendDue(missing, stall, last, lastSend, now, recoveries);
            var step = VeilRecover.CoverResendStep(s, missing, reattaches, false, false, false, true, loginVeilWorn: s < 68, 1, rec, (now - lastSend).TotalSeconds);
            if (step == VeilRecover.CoverStep.Reattach) { reattaches++; lastSend = now; if (rec) { recoveries++; stall = null; if (firstRecovery < 0) firstRecovery = s; } }
        }
        Assert.Equal(At(17), firstStall);
        Assert.InRange(firstRecovery, 60, 63);
    }

    [Fact] public void EvoxPrep_WaitsForTheHeadAsLongAsTheVeil_AndItsTokenNeverCutsTheWaitShort()
    {
        Assert.True(EvoxHide.PrepHeadWaitGoesOn(true, false, 60));      // 17:33:03: the old prep threw here, 4 s before the head
        Assert.True(EvoxHide.PrepHeadWaitGoesOn(true, false, 64));
        Assert.False(EvoxHide.PrepHeadWaitGoesOn(true, true, 64));      // head seen
        Assert.False(EvoxHide.PrepHeadWaitGoesOn(false, false, 10));    // veil off: the reveal does it all
        Assert.False(EvoxHide.PrepHeadWaitGoesOn(true, false, EvoxHide.PrepHeadWaitSec));
        Assert.Equal(Program.LoginVeilLoopMaxMs / 1000.0, EvoxHide.PrepHeadWaitSec);   // as long as the veil may wait for the head
        Assert.True(EvoxHide.PrepTimeoutMs >= EvoxHide.PrepHeadWaitSec * 1000 + LoginPace.Scaled(EvoxHide.PrepHudWaitMs, LoginPace.MaxScale) + EvoxHide.NoHeadWaitMs);
        var s = Src("LoginVeilEvox.cs");
        Assert.DoesNotContain("new CancellationTokenSource(60000)", s);
        Assert.Contains("catch (OperationCanceledException)", s);
        Assert.Contains("LoginPace.Scaled(EvoxHide.PrepHudWaitMs, loginPaceScale)", s);
    }

    [Fact] public void StashRestore_TriesSpreadOutOnASlowSim()
    {
        Assert.True(VeilRecover.StashRestoreStep(1, true, true, false, false, 1, VeilRecover.StashRestoreRetrySec).attach);
        Assert.False(VeilRecover.StashRestoreStep(1, true, true, false, false, 1, VeilRecover.StashRestoreRetrySec, scale: 2).attach);
        Assert.True(VeilRecover.StashRestoreStep(1, true, true, false, false, 1, VeilRecover.StashRestoreRetrySec * 2, scale: 2).attach);
        // even at the slowest pace every try still fits in the restore's time budget
        Assert.True(VeilRecover.StashRestoreRetrySec * LoginPace.MaxScale * (VeilRecover.StashRestoreMaxTries - 1) < VeilRecover.StashRestoreMaxSec);
        Assert.Contains("loginPaceScale);", Src("LoginVeilRecover.cs"));
    }

    [Fact] public void LoginCover_WatchesTheEarlyHead_AndLogsThePace()
    {
        var c = Src("LoginCover.cs");
        Assert.Contains("watchedEarly", c);                         // the head sent at login is re-sent like the body pieces
        Assert.Contains("LoginPace.RecoveryResendDue(", c);
        Assert.Contains("LoginPace.StallNoticed(", c);
        Assert.Contains("PilotSimStats(client.Network.CurrentSim)", c);   // time dilation and sim fps in every re-send line
        Assert.Contains("ownAttachLastSeen = now", Src("AttachTrack.cs"));
    }
}
