using System;
using System.IO;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible": teleport, region restart and crossing waits end on the state
// (standing, the seat or pillows rezzed, the AO playing again) or stretch with the measured server speed (SimPace.cs).
public class TeleportTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void RegionRestart_ReSitWaitsForTheSeatItself_AndSitHomeForBothPillows()
    {
        var s = Src("RegionRestart.cs");
        Assert.Contains("await SimPace.Until(() => (p = sim.ObjectsPrimitives.Values.FirstOrDefault(x => x != null && x.ID == id)) != null, 20000, ct)", s);
        Assert.Contains("DateTime.UtcNow.AddMilliseconds(SimPace.Ms(20000))", s);
        Assert.Contains("StandFaceFirst(); await UntilStood(1500, ct);", s);
    }

    [Fact] public void JoinDavid_AndPilot_WaitForTheStateNotAClock()
    {
        Assert.Equal(2, Src("JoinDavid.cs").Split("await UntilStood(2500)").Length - 1);
        Assert.Contains("await SimPace.Until(() => AoStateNow().active, 1000, ct)", Src("ClientPilot.cs"));
    }
}
