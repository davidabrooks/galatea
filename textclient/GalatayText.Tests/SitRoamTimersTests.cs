using System;
using System.IO;
using GalatayText;
using Xunit;
using static GalatayText.Program;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible". Sitting waits end on the sim's sit answer / her standing or
// seated state; roam's waits for a person in the way react to that person actually moving (not a flat 4 s).
public class SitRoamTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void InWalkWait_ClearsAtOnce_WaitsWhileTheyMove_GivesUpWhenTheyStandStill()
    {
        Assert.Equal(RoamWaitVerdict.Clear, RoamAvatarWaitStep(true, 0.3, 0.3));
        Assert.Equal(RoamWaitVerdict.Wait, RoamAvatarWaitStep(false, 6, 0.4));                       // still moving at 6 s: keep waiting (old: gave up at 4 s)
        Assert.Equal(RoamWaitVerdict.GiveUp, RoamAvatarWaitStep(false, 2.1, RoamAvatarStillS + 0.1)); // standing still in my way: walk around them now (old: 4 s)
        Assert.Equal(RoamWaitVerdict.GiveUp, RoamAvatarWaitStep(false, RoamAvatarWaitCapS, 0.1));     // never more than the cap
        Assert.Equal(RoamWaitVerdict.Wait, RoamAvatarWaitStep(false, 3, 3, scale: 2));                // a slow sim: positions arrive late, so "still" needs longer
    }

    [Fact] public void BlockersMoved_WhenAnyMovesHalfAMetreOrLeaves()
    {
        var before = new[] { new RoamAvatarNear(10, 10, "David Nightingale"), new RoamAvatarNear(20, 20, "A Resident") };
        Assert.False(RoamAvatarsMoved(before, before));
        Assert.False(RoamAvatarsMoved(before, new[] { new RoamAvatarNear(10.2, 10.2, "David Nightingale"), new RoamAvatarNear(20, 20, "A Resident") }));
        Assert.True(RoamAvatarsMoved(before, new[] { new RoamAvatarNear(10.6, 10, "David Nightingale"), new RoamAvatarNear(20, 20, "A Resident") }));
        Assert.True(RoamAvatarsMoved(before, new[] { new RoamAvatarNear(10, 10, "David Nightingale") }));   // A left
        Assert.False(RoamAvatarsMoved(Array.Empty<RoamAvatarNear>(), before));
    }

    [Fact] public void RoamAndPilot_WaitOnMovement_NotAFlatFourSeconds()
    {
        var roam = Src("Roam.cs");
        Assert.DoesNotContain("Task.Delay(TimeSpan.FromSeconds(RoamAvatarWaitS)", roam);
        // 2026-12-02: the wait stretches each time (RoamAvatarBackoffS, jittered) and never ends roam
        Assert.Contains("SimPace.Until(() => RoamAvatarsMoved(before, RoamAvatarsForPath()), waitMs, ct)", roam);
        Assert.Contains("Jitter.Of((int)(RoamAvatarBackoffS(avatarWaits) * 1000))", roam);
        Assert.Contains("RoamAvatarWaitStep(clear,", Src("ClientPilot.cs"));
    }

    [Fact] public void Sits_SendAgentSitOnTheSimsAnswer_AndStandWaitsForStanding()
    {
        Assert.Contains("await RequestSitThenSit(seatId);", Src("HeightGuard.cs"));
        Assert.Contains("await RequestSitThenSit(new UUID(seat));", Src("RlvPlace.cs"));
        Assert.DoesNotContain("RequestSit(seatId, Vector3.Zero); await Task.Delay(1200)", Src("HeightGuard.cs"));
        Assert.Contains("await UntilSeated(2500);", Src("Program.cs"));
        Assert.Contains("StandFaceFirst(); await UntilStood(1200);", Src("SeatPose.cs"));
    }
}
