using System.IO;
using System.Linq;
using GalatayText;
using Xunit;
// GAL-24 (2026-12-07): the AO's SELECT button (link 5) sent no ground-sit menu from 2026-11-11 17:43 on, so every idle ground sit logged "chooser did not open" and she
// stayed standing for good (Nov 16, Nov 18 x56, Nov 23, Nov 30, Dec 2, Dec 6, Dec 7). The entry now says WHICH failure it was, raises one alarm per streak, and sits in the
// AO's own current pose (force sit needs no chooser). These tests fail on the old code (no such helpers, one "stay standing" path).
public class GroundSitChooserFallbackTests
{
    static string Root() { var d = new DirectoryInfo(System.AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void FailText_SaysNoMenuVersusAnotherMenu_AndKeepsThePrefix()
    {
        var none = Program.AoChooserFailText(null, "link 5 face 4");
        var blank = Program.AoChooserFailText("  ", "link 5 face 4");
        var other = Program.AoChooserFailText("Select the Typing animation to use:\n1. A", "link 5 face 4");
        Assert.StartsWith("AO ground-sit chooser did not open", none);
        Assert.Contains("no menu", none); Assert.Equal(none, blank);
        Assert.Contains("another menu", other); Assert.Contains("Typing", other); Assert.DoesNotContain("\n", other);
        foreach (var t in new[] { none, other }) { Assert.False(Program.GroundSitPickConfirmed(t)); Assert.True(Program.GroundSitChooserFailure(t)); }
    }
    [Fact] public void OnlyAChooserFailureTriggersTheStandInPose()
    {
        Assert.False(Program.GroundSitChooserFailure(null));
        Assert.False(Program.GroundSitChooserFailure("ground sit 5 VAMOSITG22 pressed but the AO did not confirm (current unknown); left as is"));
        Assert.False(Program.GroundSitChooserFailure("could not reach ground sit 9"));
        Assert.False(Program.GroundSitChooserFailure("pre-pick error boom"));
    }
    [Fact] public void TheAlarmFiresOncePerStreak_AWorkingChooserClearsIt()
    {
        Assert.Equal((true, true), Program.AoChooserOutcome(false, false));    // first failure: announce
        Assert.Equal((true, false), Program.AoChooserOutcome(true, false));    // still failing: quiet
        Assert.Equal((false, false), Program.AoChooserOutcome(true, true));    // repaired
        Assert.Equal((false, false), Program.AoChooserOutcome(false, true));
    }
    [Fact] public void TheLiveEntry_RetriesOnceWithoutTheChooser_NeverWithACollarPose_AndRotationDoesNotHammerTheAo()
    {
        var src = Src("IdlePose.cs");
        var enter = src[src.IndexOf("static async Task<string> IdlePoseEnter(")..]; enter = enter[..enter.IndexOf("finally { idleLock.Release();")];
        var first = enter.IndexOf("GroundSitEntry.Run(new GroundSitSteps(why))");
        var fb = enter.IndexOf("GroundSitEntry.Run(new GroundSitSteps(why, skipPick: true))");
        Assert.True(first > 0 && fb > first);
        Assert.Contains("!entry.entered && GroundSitChooserFailure(entry.pick)", enter);
        Assert.True(enter.IndexOf("ground sit FALLBACK") > fb && enter.IndexOf("ground sit FALLBACK") < enter.IndexOf("if (!entry.entered)"));   // the stand-still path is only reached when the fallback failed too
        // the skip path sends no touch: PreSelectPose returns before AoGroundSitSwitch
        var steps = src[src.IndexOf("sealed class GroundSitSteps")..]; steps = steps[..steps.IndexOf("public async Task<string> SitDown()")];
        Assert.True(steps.IndexOf("if (skipPick) return (true") is var skip and > 0 && skip < steps.IndexOf("AoGroundSitSwitch()"));
        // rotation: no touch while the chooser is known broken; the flag clears at login and when a chooser opens
        var rot = src[src.IndexOf("static async Task<string> IdlePoseRotate()")..]; rot = rot[..rot.IndexOf("if (cur.kind != \"collar\") return")];
        Assert.True(rot.IndexOf("if (aoChooserBroken)") is var guard and > 0 && guard < rot.IndexOf("AoGroundSitSwitch()"));
        Assert.Contains("aoChooserBroken = false; IdleNoteActivity();", src);
        Assert.Contains("aoChooserBroken = false;\n", src.Replace("\r", ""));
        // one failure path logs the HUD prims and notifies
        Assert.Contains("Notify(\"idlepose_chooser_broken\"", src); Assert.Contains("WornLinks(\"ao\")", src);
    }
    [Fact] public void NoHudButtonIsPressedByTheFallback()
    {
        var src = Src("IdlePose.cs");
        var fn = src[src.IndexOf("static async Task AoChooserFailed(")..]; fn = fn[..fn.IndexOf("static async Task<string> AoGroundSitSwitch()")];
        Assert.DoesNotContain("touch-attachment", fn);   // read-only: prim data and a notification, never a HUD click (second-life-ao-hud skill)
    }
}
