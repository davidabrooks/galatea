using System;
using System.IO;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible". Face edits end on the object update that shows them, caps and
// names on their arrival, RLV tpto on the actual arrival; HUD/material settles stretch with server speed.
public class RestTimersTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public void FaceEdits_EndOnTheObjectUpdate()
    {
        Assert.Contains("await SimPace.Until(() => FormatColor(pr.Textures, n) != before, 1200);", Src("ColorSet.cs"));
        Assert.Contains("await SimPace.Until(() => FormatFullbright(pr.Textures, n) != before, 1200);", Src("FullbrightSet.cs"));
        Assert.Contains("await SimPace.Until(() => FormatGlow(p.Textures, n) != before, 1200);", Src("GlowSet.cs"));
        Assert.Contains("await SimPace.Until(() => FormatTextures(pr.Textures, n) != before, 1200);", Src("TextureSet.cs"));
    }

    [Fact] public void CapsNamesAndTeleports_EndOnArrival()
    {
        var n = Src("NewCmds.cs");
        Assert.Contains("CapabilityURI(\"FetchInventoryDescendents2\") != null, 15000, ct)) return null;", n);
        Assert.Contains("c => c != null && c.AssetUUID != item.AssetUUID && c.AssetUUID != UUID.Zero, 4000, ct)", n);
        Assert.Contains("StandFaceFirst(); await UntilStood(1500, ct);", n);
        Assert.Contains("(client.Network.CurrentSim?.Handle ?? 0) != h0 || Vector3.Distance(client.Self.SimPosition, p0) > 2f, 8000)", Src("Rlv.cs"));
        Assert.Contains("await SimPace.Until(() => NameOf(id) != id.ToString(), 3000);", Src("Voice.cs"));
    }
}
