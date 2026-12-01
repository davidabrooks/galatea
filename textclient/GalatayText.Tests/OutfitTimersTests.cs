using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible": outfit and attach waits end on the rez / detach / dialog itself
// (SimPace.Until / NextChange) or stretch with the measured server speed (SimPace.Settle); every verified attach feeds that measure.
public class OutfitTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void WaitWorn_EndsOnTheRez_AndFeedsTheAttachPace()
    {
        var s = Src("WearOps.cs");
        Assert.Contains("await UntilWorn(items, ms, ct)", s);
        Assert.Contains("SimPace.NoteAttach(sent, DateTime.Now)", s);
    }

    [Fact] public void ItemAndDialogWaits_AreDeadlinesStretchedByServerSpeed_NotCountedTicks()
    {
        foreach (var f in new[] { "OutfitSafe.cs", "CollarStealth.cs" })
        {
            var s = Src(f);
            Assert.DoesNotMatch(new Regex(@"i < ms / 250"), s);
            Assert.Contains("DateTime.UtcNow.AddMilliseconds(SimPace.Ms(ms))", s);
        }
        Assert.Contains("await UntilNotWorn(new[] { itemId }, 1500)", Src("BodyReattach.cs"));
    }
}
