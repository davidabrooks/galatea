using System;
using System.Collections.Generic;
using System.IO;
using GalatayText;
using Xunit;

// 2026-12-07 (David): after an adult pose she got dressed but walked off before her feet changed; the adult face ran in the tub; a STOP-all killed the
// seat pose; the keeper stopped the real pose anim; the tub's seatadjust IM. Pure rules + wiring of the PR "wait for the outfit and the feet before walking".
public class RedressFeetSettleTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    // ---- walk waits for the outfit change, then for the verified feet ----
    [Theory]
    [InlineData("swapping", true, false, false, "outfit job")]
    [InlineData("walking", true, false, false, "outfit job")]
    [InlineData("done", false, true, false, "running")]
    [InlineData("done", false, false, true, "due")]
    [InlineData(null, false, false, false, null)]
    [InlineData("post-steps", false, false, false, null)]   // ears / collar stealth are cosmetic: they never hold a walk
    public void OutfitChangeActiveWhy(string job, bool _, bool running, bool due, string contains)
    {
        var w = Program.OutfitChangeActiveWhy(job, "x", running, due, false);
        if (contains == null) Assert.Null(w); else Assert.Contains(contains, w);
    }
    [Fact] public void ZoneChangeHoldsTheWalkToo() => Assert.NotNull(Program.OutfitChangeActiveWhy(null, null, false, false, true));
    [Fact] public void TheWalkWaitsForTheFeetOnlyAfterAnOutfitChangeWasSeen()
    {
        Assert.Equal("outfit job", Program.OutfitWalkWait("outfit job", true, "feet f3 not verified"));          // still changing
        Assert.Equal("feet f3 not verified", Program.OutfitWalkWait(null, true, "feet f3 not verified"));        // changed, feet not verified: wait
        Assert.Null(Program.OutfitWalkWait(null, true, null));                                                  // changed and verified: go
        Assert.Null(Program.OutfitWalkWait(null, false, "feet f3 not verified"));                               // nothing changed: never wait for unrelated feet state
    }
    [Fact] public void TheUpperBoundIsFinite() => Assert.InRange(Program.OutfitSettleCapMs, 30000, 180000);

    // ---- The V: STOP is confirmed by its reply, retried, and a stop-all while seated restores the seat pose ----
    [Theory]
    [InlineData("The V - Bento by Session Skins & ASA Studios", "All animations played have been stopped..", true)]
    [InlineData("The V - Bento by Session Skins & ASA Studios", "  all animations played have been stopped", true)]
    [InlineData("Some Chair", "All animations played have been stopped..", false)]
    [InlineData("The V - Bento by Session Skins & ASA Studios", "Pure Pleasure on", false)]
    [InlineData(null, null, false)]
    public void StopReplyLine(string from, string msg, bool yes) => Assert.Equal(yes, Program.TheVStopReplyLine(from, msg));
    [Theory]
    [InlineData(true, 1, 3, true, "done")]
    [InlineData(false, 1, 3, true, "retry")]
    [InlineData(false, 2, 3, true, "retry")]
    [InlineData(false, 3, 3, true, "give-up")]      // bounded
    [InlineData(false, 1, 3, false, "give-up")]     // the HUD is not worn: nothing to retry
    public void StopNext(bool reply, int attempt, int max, bool touched, string next) => Assert.Equal(next, Program.TheVStopNext(reply, attempt, max, touched));
    [Fact] public void StopAttemptsAreBounded() => Assert.InRange(Program.TheVStopAttempts, 2, 5);
    [Theory]
    [InlineData(false, false, false, false, "not seated")]
    [InlineData(true, true, false, false, "switch")]
    [InlineData(true, false, true, false, "pick")]
    [InlineData(true, false, false, true, "David")]
    [InlineData(true, false, false, false, null)]
    public void SeatRestoreBlock(bool seated, bool hold, bool picking, bool david, string contains)
    {
        var b = Program.SeatRestoreBlock(seated, hold, picking, david);
        if (contains == null) Assert.Null(b); else Assert.Contains(contains, b);
    }

    // ---- the adult face only follows a pose chosen on THIS seat ----
    [Fact] public void ThePathOfAnotherSeatIsNotThePoseHere()
    {
        Assert.False(Program.PosePathBelongsToSeat("sofa-id", "tub-id"));      // 10:59:16: the sofa's 'Solo Adult*' path turned the tub's default pose adult
        Assert.True(Program.PosePathBelongsToSeat("tub-id", "TUB-ID"));
        Assert.True(Program.PosePathBelongsToSeat("", "tub-id"));              // unknown: the old behaviour
        Assert.True(Program.PosePathBelongsToSeat("sofa-id", ""));
    }
    [Fact] public void EveryPathAssignmentIsTaggedWithItsSeat()
    {
        Assert.Equal(2, CountOf(Src("SeatPose.cs"), "wLastPosePath = "));   // the declaration and SetLastPosePath itself
        Assert.Equal(0, CountOf(Src("SitFixes.cs"), "wLastPosePath = ")); Assert.Equal(0, CountOf(Src("Boats.cs"), "wLastPosePath = "));
        Assert.Contains("PosePathBelongsToSeat(wLastPoseSeatKey, SeatedSeatKey())", Src("AdultRedress.cs"));
    }

    // ---- the keeper never stops the real seat pose ----
    [Fact] public void AKeptCopyOfThisPosesAnimIsNotDroppedBecauseBoredIsStillAround()
    {
        Assert.True(Program.ShouldDropKeptPose(true, false, 1));                                        // old rule (no pose knowledge)
        Assert.False(Program.ShouldDropKeptPose(true, false, 1, seenForThisPose: true));                // 11:04:36: BORED around, copy of the real pose anim stays
        Assert.True(Program.ShouldDropKeptPose(true, false, 1, seenForThisPose: true, newSeatPoseStarted: true));   // the seat really switched pose: old copies go
        Assert.True(Program.ShouldDropKeptPose(false, false, 0, seenForThisPose: true));                // already stopped: forget it
        Assert.False(Program.ShouldDropKeptPose(true, true, 3));
    }

    [Fact] public void BoredAndOtherBuiltinIdlesAreNeverTheSeatsPose()
    {
        Assert.True(Program.IsNonPoseBuiltin(LibreMetaverse.Animations.BORED));       // 11:08:22: a lone BORED made her stand in the tub
        Assert.True(Program.IsNonPoseBuiltin(LibreMetaverse.Animations.STAND));
        Assert.False(Program.IsNonPoseBuiltin(LibreMetaverse.Animations.SIT));         // furniture that only plays the built-in sit stays a pose
        Assert.False(Program.IsNonPoseBuiltin(LibreMetaverse.UUID.Random()));          // an AVsitter anim (own asset)
    }
    [Fact] public void TheKeeperAndRecoveryIgnoreBuiltinIdles()
    {
        var a = Src("AttachWatch.cs");
        Assert.Contains("IsSeatSource(kv.Value.src) && !IsNonPoseBuiltin(kv.Key)", a);
        Assert.Contains("keptPose.ContainsKey(k) && !IsNonPoseBuiltin(k)", a);
        Assert.Contains("force: true", Src("SeatPose.cs"));                           // recovery re-presses the pose even though the menu header shows it
    }

    // ---- water seats: no IM ----
    [Fact] public void ANoWaterSeatUnmeasurableStillIms()
    {
        var set = new HashSet<string>();
        Assert.True(SeatAdjust.UnmeasurableNotifyDecision(set, "1|a", true, SeatAdjust.IsWaterSeat("Mirage bed")).send);
        foreach (var n in new[] { "Dutchie clawfoot bath tub adult", "Hot Tub", "Infinity Pool seat", "Spa lounger" })
            Assert.False(SeatAdjust.UnmeasurableNotifyDecision(set, "1|a", true, SeatAdjust.IsWaterSeat(n)).send, n);
    }

    // ---- wiring ----
    [Fact] public void WanderAndRoamWaitBeforeWalkingOff()
    {
        var w = Src("Wander.cs");
        Assert.Equal(2, CountOf(w, "OutfitSettledBeforeWalk(\"after standing up\", ct)"));
        Assert.Contains("OutfitSettledBeforeWalk(\"home leg\", ct)", w);
        Assert.Contains("OutfitSettledBeforeWalk(\"wander leg\", ct)", w);
        Assert.Contains("OutfitSettledBeforeWalk(\"roam leg\", ct)", Src("Roam.cs"));
        Assert.Contains("FALLBACK", Src("OutfitSettle.cs"));                           // the bound is logged
        Assert.Contains("h.OutfitChanging", Src("FeetAuto.cs"));                       // the feet loop holds its press during an outfit change
    }
    [Fact] public void TheStopHookAndTheNoRestoreHoldsAreWired()
    {
        Assert.Contains("TheVStopHook();", Src("Rlv.cs"));
        Assert.Contains("theVStopNoRestore", Src("AdultRedress.cs"));                  // a pose switch holds the restore
        Assert.Contains("Interlocked.Increment(ref theVStopNoRestore)", Src("TheVFace.cs"));   // a stand holds it
        Assert.Contains("force: true", Src("TheVFace.cs"));
    }
    static int CountOf(string s, string t) { int n = 0, i = 0; while ((i = s.IndexOf(t, i, StringComparison.Ordinal)) >= 0) { n++; i += t.Length; } return n; }
}
