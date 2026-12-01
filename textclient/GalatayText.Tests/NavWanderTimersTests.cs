using System;
using System.IO;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible". Walking, doors, wander and roam waits end on her standing,
// seated or back-in-place state, the door's dialog, the AO coming on or a friend's online notice; swing/settle times stretch with server speed.
public class NavWanderTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void Walk_And_Doors_EndOnState()
    {
        var w = Src("NavWalk.cs");
        Assert.Contains("await UntilStood(3000, ct);", w);
        Assert.Contains("await SimPace.Until(() => Vector3.Distance(client.Self.SimPosition, back) <= 0.6f, 3000, ct);", w);
        var d = Src("Doors.cs");
        Assert.Contains("await SimPace.Until(() => dlg != null, 1200, ct);", d);
        Assert.Contains("await SimPace.Until(() => HDist(client.Self.SimPosition, back) <= 0.4f, 3000, ct);", d);
        Assert.Contains("await SimPace.Until(On, 3000);", Src("FriendWatch.cs"));
    }

    [Fact] public void Wander_SitStandAndAo_EndOnState()
    {
        var w = Src("Wander.cs");
        Assert.Equal(2, CountOf(w, "await UntilSeated(2000, ct);"));
        Assert.Equal(2, CountOf(w, "StandFaceFirst(); await UntilStood(1500, ct);"));
        Assert.Contains("await SimPace.Until(() => AoStateNow().active, 30000, cts.Token);", w);
        Assert.Contains("await UntilStood(5000, ct);", Src("RoamLife.cs"));
    }

    static int CountOf(string s, string x) { int n = 0, i = 0; while ((i = s.IndexOf(x, i, StringComparison.Ordinal)) >= 0) { n++; i += x.Length; } return n; }
}
