using System;
using System.IO;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible". Inventory moves/trash/mkdir, group join/accept/leave, picks
// and mutes read back until the change shows (SimPace.ReadUntil) instead of a flat 1.5-3 s sleep before one read.
public class InvGroupTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void InventoryWrites_ReadBackUntilListed()
    {
        Assert.Contains("SimPace.ReadUntil(() => ReadFolderRO(dest, ct), l => l.Any(k => k.UUID == id), 3000, ct)", Src("InvMove.cs"));
        Assert.Contains("SimPace.ReadUntil(() => ReadFolderRO(pid, cts.Token), l => l.Any(k => k.UUID == fid), 3000, cts.Token)", Src("InvMove.cs"));
        Assert.Contains("l => moved.All(m => l.Any(k => k.UUID == m.Id)), 4000, ct2.Token)", Src("InvTrash.cs"));
        Assert.DoesNotContain("await Task.Delay(Jitter.Of(1500)", Src("InvMove.cs"));
        Assert.DoesNotContain("await Task.Delay(Jitter.Of(2000)", Src("InvTrash.cs"));
    }

    [Fact] public void GroupsPicksMutes_ReadBackUntilTheChangeShows()
    {
        var g = Src("GroupPicks.cs");
        Assert.Contains("r => r.groups.ContainsKey(g.GroupId), 6000)", g);
        Assert.Contains("r => r.fresh && !r.groups.ContainsKey(gid), 6000)", g);
        Assert.Contains("p => p != null && p.ContainsKey(pickId), 5000)", g);
        Assert.DoesNotContain("await Task.Delay(Jitter.Of(", g);
        var m = Src("MuteGuard.cs");
        Assert.Contains("on => on, 3000)", m); Assert.Contains("on => !on, 3000)", m);
    }
}
