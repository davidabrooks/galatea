using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GalatayText;
using Xunit;
using P = GalatayText.Program;

// 2026-11-25 09:22 PT (fixed 2026-11-29): a rent-check login failed on the secrets read before it ever reached the grid, yet the
// relog restore it had started from Hook() waited 2 min, logged Authorizer "not worn after login: its saved restrictions
// dropped" and saved an empty rlv-state.json (holdRegion null) over the real one. A login that never succeeds must leave the
// file alone; a real login that never sees the item still drops it and saves (unchanged design).
public class RlvRestoreLoginTests
{
    static P.RlvStateDoc Saved() => new(
        new List<P.RlvSaved> { new("9b6f0c1e-0000-4000-8000-000000000001", "Authorizer", new List<string> { "tplure:44ce5a36-c1c7-4a68-ac9a-635ddfff6233", "sendim:44ce5a36-c1c7-4a68-ac9a-635ddfff6233" }) },
        null, null, "Peronaut");

    // the save step writes the doc the way RlvSaveState would after a "dropped" restore: empty sources, no region
    static (string path, Action save, Func<int> saves) TempStateFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rlv-state-test-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(Saved()));
        int n = 0;
        return (path, () => { n++; File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new P.RlvStateDoc(new(), null, null, null))); }, () => n);
    }

    static Task Run(P.RlvStateDoc doc, Func<bool> up, Func<P.RlvSaved, bool> restore, List<string> log, Action<P.RlvStateDoc> placement, Action save, int tries = 60)
        => P.RlvRestoreRunAsync(doc, up, restore, () => Task.CompletedTask, log.Add, placement, save, tries);

    [Fact]
    public async Task NeverConnected_LeavesTheStateFileUntouched()
    {
        var (path, save, saves) = TempStateFile();
        try
        {
            var before = File.ReadAllBytes(path); var log = new List<string>(); int placed = 0;
            await Run(Saved(), () => false, _ => throw new Exception("must not look for worn items"), log, _ => placed++, save);
            Assert.Equal(0, saves()); Assert.Equal(0, placed);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.DoesNotContain(log, l => l.Contains("not worn after login") || l.Contains("dropped"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SessionLostDuringTheWait_AbortsWithoutDroppingOrSaving()
    {   // e.g. LoginHealthCheck fails the login at +15 s, or the connection drops before the attachments rez
        var (path, save, saves) = TempStateFile();
        try
        {
            var before = File.ReadAllBytes(path); var log = new List<string>(); int checks = 0, placed = 0;
            await Run(Saved(), () => ++checks < 4, _ => false, log, _ => placed++, save);
            Assert.Equal(0, saves()); Assert.Equal(0, placed);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.DoesNotContain(log, l => l.Contains("not worn after login"));
            Assert.Contains(log, l => l.Contains("left as it is"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SuccessfulLogin_ItemNeverWorn_StillDropsAndSaves()
    {
        var (path, save, saves) = TempStateFile();
        try
        {
            var log = new List<string>(); int looked = 0, placed = 0;
            Assert.True(await P.RlvRestoreRunAsync(Saved(), () => true, _ => { looked++; return false; }, () => Task.CompletedTask, log.Add, _ => placed++, save));
            Assert.Equal(60, looked);   // the full 2 min (60 x 2 s) wait
            Assert.Equal(1, saves()); Assert.Equal(1, placed);
            Assert.Contains(log, l => l.Contains("'Authorizer'") && l.Contains("not worn after login: its saved restrictions dropped"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SuccessfulLogin_ItemWorn_RestoresAndSaves_NothingDropped()
    {
        var log = new List<string>(); int looked = 0, saves = 0;
        Assert.True(await P.RlvRestoreRunAsync(Saved(), () => true, _ => ++looked >= 3, () => Task.CompletedTask, log.Add, _ => { }, () => saves++));
        Assert.Equal(3, looked); Assert.Equal(1, saves);
        Assert.DoesNotContain(log, l => l.Contains("dropped"));
    }

    [Fact]
    public async Task NothingSaved_DoesNothing()
    {
        int saves = 0; var log = new List<string>();
        Assert.False(await P.RlvRestoreRunAsync(new P.RlvStateDoc(new(), null, null, "Peronaut"), () => true, _ => true, () => Task.CompletedTask, log.Add, _ => { }, () => saves++));
        Assert.False(await P.RlvRestoreRunAsync(null, () => true, _ => true, () => Task.CompletedTask, log.Add, _ => { }, () => saves++));
        Assert.Equal(0, saves); Assert.Empty(log);
    }

    [Fact]
    public void Save_OutsideARegion_KeepsTheSavedHoldRegion()
    {
        Assert.Equal("Peronaut", P.RlvHoldRegionForSave(null, "Peronaut"));
        Assert.Equal("Warehouse 21", P.RlvHoldRegionForSave("Warehouse 21", "Peronaut"));
        Assert.Null(P.RlvHoldRegionForSave(null, null));
    }

    [Fact]
    public void TheTestRun_NeverUsesTheLiveStateFile()
    {
        Assert.NotEqual("/workspace/secondlife/rlv/rlv-state.json", P.RlvStateFile);
        Assert.StartsWith(Path.GetTempPath(), P.RlvStateFile);
    }

    static string Src(string f) { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return File.ReadAllText(Path.Combine(d!.FullName, "textclient/galatay-text", f)); }

    [Fact]
    public void Restore_StartsOnlyAfterTheGridLoginSucceeded()
    {   // not from Hook()/RlvHook() (they run before the password read), and in LoginCoreAsync only past the failure return
        var rlvHook = Regex.Match(Src("Rlv.cs"), @"static void RlvHook\(\)[\s\S]*?\n    \}").Value;
        Assert.DoesNotMatch(@"^\s*RlvRestoreAtLogin\(\);", string.Join("\n", rlvHook.Split('\n').Select(l => l.Split("//")[0])));
        var prog = Src("Program.cs");
        var core = prog[prog.IndexOf("static async Task<string> LoginCoreAsync()")..];
        core = core[..core.IndexOf("return msg;")];
        int call = core.IndexOf("RlvRestoreAtLogin();"), fail = core.IndexOf("return \"FAILED: \" + client.Network.LoginMessage;"), pw = core.IndexOf("ReadPassword()");
        Assert.True(call > 0 && fail > 0 && pw > 0);
        Assert.True(call > fail && call > pw, "RlvRestoreAtLogin must come after the password read and the failed-login return");
        Assert.Equal(call, core.LastIndexOf("RlvRestoreAtLogin();"));
    }
}
