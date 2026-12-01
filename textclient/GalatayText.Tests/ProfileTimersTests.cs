using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using GalatayText;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible". Profile / pick / upload writes read back until the change shows
// (SimPace.ReadUntil) instead of "sleep 1.5-2 s, read once"; offline-IM and pay waits end on their own events.
public class ProfileTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public async Task ReadUntil_ReturnsTheFirstReadThatShowsTheChange()
    {
        int n = 0; var sw = Stopwatch.StartNew();
        var v = await SimPace.ReadUntil(() => Task.FromResult(++n), x => x >= 1, 60000);
        Assert.Equal(1, v); Assert.True(sw.ElapsedMilliseconds < 1000, "a write that reads back at once must not wait");
        n = 0;
        v = await SimPace.ReadUntil(() => Task.FromResult(++n), x => x >= 3, 60000);
        Assert.Equal(3, v);   // re-read after 250 ms, then 500 ms
    }

    [Fact] public async Task ReadUntil_GivesUpAtTheDeadline_WithTheLastRead()
    {
        int n = 0; var sw = Stopwatch.StartNew();
        var v = await SimPace.ReadUntil(() => Task.FromResult(++n), _ => false, 600);
        Assert.True(n >= 2 && v == n);
        Assert.InRange(sw.ElapsedMilliseconds, 500, 5000);
    }

    [Fact] public void ProfileWrites_ReadBackInsteadOfFlatSleeps()
    {
        var p = Src("Program.cs");
        Assert.Contains("SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map[\"sl_about_text\"].AsString() == about", p);
        Assert.Contains("SimPace.ReadUntil(BalanceAsync, b => b.HasValue && b != balBefore", p);
        Assert.Contains("offlineImFetch = Task.Run(FetchOfflineIms)", p);
        Assert.Contains("await SimPace.Until(() => { lock (mbr) return mbr.Count > 0; }, 10000);", Src("Pay.cs"));
        Assert.Contains("== offlineImFetch && offlineImsViaCap) await SimPace.Settle(5000);", Src("OfferStore.cs"));
        Assert.Contains("a == null || !a.ContainsKey(id), 4000)", Src("ProfileTools.cs"));
    }
}
