using System;
using System.IO;
using GalatayText;
using Xunit;

// 2026-12-07 14:22 PT (David): "you opened the door before you stood up or was ready to walk so you ran into it".
// 'wander sit tub' from an AO ground sit: the route opened side-room-1 at 14:22:01 (read open 14:22:04), the AO stand-up ran 14:22:08 -> 14:22:21
// (inside the first steering autopilot, whose sync idle-pose exit gives up after 8 s), and the door guard found the door closed again 0.2 m ahead.
public class WalkStandDoorsTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));
    static string Body(string src, string sig)
    {
        int i = src.IndexOf(sig, StringComparison.Ordinal); Assert.True(i >= 0, sig);
        int j = src.IndexOf("\n    }\n", i, StringComparison.Ordinal); return src[i..j];
    }

    [Theory]
    [InlineData(true, false, 1.0, null, 2)]     // closed: touch again before the first step
    [InlineData(true, false, 20.2, 12.0, 2)]    // closed, old touch: touch again
    [InlineData(true, true, 2.0, null, 0)]           // open, fresh touch: go
    [InlineData(true, true, 20.2, null, 0)]          // open, no observed open time yet: trust the reading
    [InlineData(true, true, 20.2, 12.0, 1)]      // open, but the touch is older than the observed open time: re-read first
    [InlineData(true, true, 5.0, 12.0, 0)]
    [InlineData(false, false, 1.0, null, 0)]         // not in view: EnsureDoorsOpen's own stop handles it
    public void DoorBeforeFirstStep(bool known, bool open, double since, double? observed, int want)
        => Assert.Equal(want, (int)Program.DoorBeforeFirstStep(known, open, since, observed));

    [Fact]
    public void ObservedOpenTimeKeepsTheShortestSeen()
    {
        var id = LibreMetaverse.UUID.Random();
        Assert.Null(Program.DoorObservedOpenS(id));
        Program.DoorNoteOpenTime(id, 14.0);
        Program.DoorNoteOpenTime(id, 11.5);
        Program.DoorNoteOpenTime(id, 18.0);
        Program.DoorNoteOpenTime(id, -1);
        Assert.Equal(11.5, Program.DoorObservedOpenS(id)!.Value, 3);
    }

    [Theory]
    [InlineData("RouteNav.cs", "static async Task<(bool ok, string msg)> FollowPoly(", "door(s) {dS:F1} m ahead at the start")]
    [InlineData("NavWalk.cs", "static async Task<bool> WalkPath(", "EnsureDoorsOpen(doors, ct")]
    public void WalkStartersStandUpBeforeOpeningStartDoors(string file, string sig, string doorMarker)
    {
        var b = Body(Src(file), sig);
        int stand = b.IndexOf("await StandReadyBeforeWalk(", StringComparison.Ordinal);
        int door = b.IndexOf(doorMarker, StringComparison.Ordinal);
        Assert.True(stand >= 0, $"{file}: StandReadyBeforeWalk missing");
        Assert.True(door >= 0, $"{file}: door marker missing");
        Assert.True(stand < door, $"{file}: the stand-up must come before the start door is opened");
    }

    [Fact]
    public void NavAndPilotStandUpFromTheIdlePoseThroughTheSharedStep()
    {
        Assert.Contains("await StandReadyBeforeWalk(\"nav\", ct);", Body(Src("NavPlan.cs"), "static async Task<bool> NavWalkTo("));
        var pilot = Body(Src("ClientPilot.cs"), "internal static async Task<PilotResult> PilotWalkTo(");
        Assert.Contains("await StandReadyBeforeWalk(\"pilot\", ct);", pilot);
        Assert.DoesNotContain("IdlePoseExitBeforeMove(", pilot);   // the 8 s sync wait
        Assert.Contains("await DoorsBeforeFirstStep(", pilot);
    }

    [Fact]
    public void TheStandUpAwaitsTheIdlePoseExitInFull()
    {
        var b = Body(Src("WalkStandDoors.cs"), "static async Task StandReadyBeforeWalk(");
        Assert.Contains("await IdlePoseExitAsync(\"walk\");", b);
        Assert.DoesNotContain("IdlePoseExitBeforeMove(", b);
        int idle = b.IndexOf("await IdlePoseExitAsync", StringComparison.Ordinal), seat = b.IndexOf("await EnsureStandingForWalk", StringComparison.Ordinal);
        Assert.True(idle >= 0 && seat > idle);
    }

    [Fact]
    public void AutopilotIsNotSentWhileTheIdlePoseExitRuns()
    {
        var b = Body(Src("NavWalk.cs"), "static bool AutoPilotTo(");
        int gate = b.IndexOf("if (!IdleExitClearForMove(\"autopilot\")) return false;", StringComparison.Ordinal);
        int send = b.IndexOf("client.Self.AutoPilot(", StringComparison.Ordinal);
        Assert.True(gate >= 0 && send > gate);
        Assert.DoesNotContain("IdlePoseExitBeforeMove(", b);
    }

    [Fact]
    public void RouteWalkRechecksTheDoorsRightBeforeItsFirstSteering()
    {
        var b = Body(Src("RouteNav.cs"), "static async Task<(bool ok, string msg)> FollowPoly(");
        int recheck = b.IndexOf("await DoorsBeforeFirstStep(o.Label, ahead0, ct);", StringComparison.Ordinal);
        int steerSend = b.IndexOf("if (!AutoPilotTo(c)) continue;", StringComparison.Ordinal);
        int guard = b.IndexOf("DOOR GUARD - {string.Join", StringComparison.Ordinal);
        Assert.True(recheck >= 0 && steerSend > recheck, "recheck before the first steering autopilot");
        Assert.True(guard >= 0 && recheck > guard, "the door guard has already run in this tick");
        // the start pre-open waits until a leaf reads open
        Assert.Contains("await WaitDoorsReadOpen(shutS, o.Label, ct);", b);
    }

    [Fact]
    public void WalkLegRechecksDoorsBeforeItsFirstAutopilot()
    {
        var b = Body(Src("NavWalk.cs"), "static async Task<bool> WalkLeg(");
        int stand = b.IndexOf("await StandReadyBeforeWalk(", StringComparison.Ordinal);
        int doors = b.IndexOf("await DoorsBeforeFirstStep(", StringComparison.Ordinal);
        int send = b.IndexOf("AutoPilotTo(goal);", StringComparison.Ordinal);
        Assert.True(stand >= 0 && doors > stand && send > doors);
    }

    [Fact]
    public void TheDoorWatcherLearnsHowLongADoorStaysOpen()
        => Assert.Contains("await WatchDoorCloses(d, t0);", Src("NavPlan.cs"));
}
