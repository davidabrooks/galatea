using System;
using System.Linq;
using System.Threading;
using GalatayText;
using Xunit;
using static GalatayText.Program;
// 2026-11-30 David: "if a fixed timer is truly unavoidable, build random variance (jitter) into it; never use an exact constant interval".
public class JitterTests
{
    [Fact] public void Of_StretchesUpToAQuarter_NeverShortens()
    {
        Assert.Equal(1000, Jitter.Of(1000, 0));
        Assert.Equal(1250, Jitter.Of(1000, 1));
        Assert.Equal(1125, Jitter.Of(1000, 0.5));
        Assert.Equal(1000, Jitter.Of(1000, double.NaN));
        Assert.Equal(Timeout.Infinite, Jitter.Of(Timeout.Infinite));   // "wait forever" stays forever
        Assert.Equal(0, Jitter.Of(0));
        Assert.Equal(Timeout.InfiniteTimeSpan, Jitter.Of(Timeout.InfiniteTimeSpan));
    }

    [Fact] public void Of_IsNeverTheSameConstant()
    {
        var ms = Enumerable.Range(0, 200).Select(_ => Jitter.Of(4000)).ToList();
        Assert.All(ms, v => Assert.InRange(v, 4000, 5000));
        Assert.True(ms.Distinct().Count() > 20, "jitter must vary");
        var ts = Enumerable.Range(0, 50).Select(_ => Jitter.Of(TimeSpan.FromSeconds(40))).ToList();
        Assert.All(ts, t => Assert.InRange(t.TotalSeconds, 40, 50));
        Assert.True(ts.Distinct().Count() > 5);
    }

    [Fact] public void RoamAvoidanceWait_UsesThisWaitsJitteredThresholds()
    {
        // PR 510's avoidance wait: the "stood still" and cap thresholds are jittered once per wait by the caller (ClientPilot.cs)
        Assert.Equal(RoamWaitVerdict.Wait, RoamAvatarWaitStep(false, 3, 2.2, 1, stillS: 2.4, capS: 13));
        Assert.Equal(RoamWaitVerdict.GiveUp, RoamAvatarWaitStep(false, 3, 2.5, 1, stillS: 2.4, capS: 13));
        Assert.Equal(RoamWaitVerdict.GiveUp, RoamAvatarWaitStep(false, 13.1, 0.1, 1, stillS: 2.4, capS: 13));
        var src = System.IO.File.ReadAllText(System.IO.Path.Combine(Root(), "textclient/galatay-text/ClientPilot.cs"));
        Assert.Contains("double stillJ = Jitter.Of(RoamAvatarStillS), capJ = Jitter.Of(RoamAvatarWaitCapS);", src);
    }

    static string Root() { var d = new System.IO.DirectoryInfo(AppContext.BaseDirectory); while (d != null && !System.IO.Directory.Exists(System.IO.Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
}
