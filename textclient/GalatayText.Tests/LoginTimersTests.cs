using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible". The login and logout waits end on the event itself or stretch
// with the measured server speed (SimPace.cs); these pin the conversions so a fixed wait does not come back at these spots.
public class LoginTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void ActiveGroup_WaitsForTheServersAgentDataUpdate_NotEightSeconds()
    {
        var s = Src("ActiveGroup.cs");
        Assert.Contains("SimPace.Until(() => agentDataSeen, 8000)", s);
        Assert.Contains("AgentDataReply +=", s);
        Assert.DoesNotContain("Task.Delay(8000)", s);
        Assert.Contains("HookAgentDataSeen(client)", Src("Program.cs"));
    }

    [Fact] public void LoginHealth_IsOkTheMomentTheRegionIsThere_AndABrokenLoginWaitsTheStretchedDeadline()
    {
        var s = Src("LoginHealth.cs");
        Assert.Matches(new Regex(@"SimPace\.Until\(\(\) => .*Problem\(\) == null, LoginHealthDelaySec \* 1000\)"), s);
        Assert.DoesNotContain("Task.Delay(LoginHealthDelaySec", s);
    }

    [Fact] public void LoginLoops_WakeOnTheNextUpdate_AndDeadlinesStretch()
    {
        Assert.Contains("await SimPace.NextChange();", Src("LoginCover.cs"));
        Assert.Contains("new CancellationTokenSource(SimPace.Ms(45000))", Src("LoginCover.cs"));
        Assert.Equal(2, Regex.Matches(Src("LoginJoin.cs"), @"await SimPace\.NextChange\(\);").Count >= 2 ? 2 : 0);
        Assert.Contains("UntilNotWorn(new[] { item }, ms)", Src("LoginVeilEvox.cs"));
        Assert.Contains("SimPace.Ms(i == waves.Count - 1 ? finalSettleMs : settleMs)", Src("LoginVeil.cs"));
    }
}
