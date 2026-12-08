using GalatayText;
using LibreMetaverse;
using System.Linq;
using Xunit;
using static GalatayText.Program;

namespace GalatayText.Tests;

/// <summary>GAL-26 (2026-12-07 14:09-14:11 PT, David): in BOTH swap directions "you never hid your face, so it was floating by itself and had
/// the wrong shape until the very end". The LeLutka EvoX head is in both outfits (Android Base keeps it) and the body-only swap veil hides the
/// BOM LaraX body but not the mesh head or the Kay mesh; the new shape's COF link came only after the step loop.</summary>
public class Gal26SwapHeadTests
{
    static readonly string[] HumanWorn =
    {
        "Maitreya Mesh Body - LaraX V1.1", "Maitreya Mesh Body - LaraX Petite Add-on V1.1", "/ HEAD / lel evox / AVALON 4.0",
        "Beth Top :: PetiteX - White :: Pink Cream Pie", "DOUX - Oasis Hairstyle [M/Long]", "Maitreya Mesh Body - LaraX HUD V1.1",
    };
    static readonly string[] AndroidWorn =
    {
        "MISAKI -Kay Body", "MISAKI -Kay HandL", "Kay HP", "MISAKI -Kay Headphones", "/ HEAD / lel evox / AVALON 4.0",
        "CALISTA hair long (chrome cap)", "Maitreya Mesh Body - LaraX HUD V1.1",   // the LaraX HUD stays on in the android outfit
    };

    [Fact]
    public void Direction_human_to_android_and_android_to_human()
    {
        Assert.Equal(BodySwapDir.HumanToAndroid, BodySwapDirection(HumanWorn, AndroidWorn));
        Assert.Equal(BodySwapDir.AndroidToHuman, BodySwapDirection(AndroidWorn, HumanWorn));
        Assert.Equal(BodySwapDir.None, BodySwapDirection(HumanWorn, HumanWorn));
        Assert.Equal(BodySwapDir.None, BodySwapDirection(AndroidWorn, AndroidWorn));
    }

    [Fact]
    public void Under_the_veil_the_new_shape_links_go_in_before_the_early_bake_both_directions()
    {
        var o = OutfitSwapOrder(detach: 8, layersOff: 6, bodyParts: 4, layersOn: 2, attach: 15, offFirst: true, coverOn: 12, coverOff: 2, lateOff: 2);
        Assert.True(o.IndexOf(SwapStep.OldBodyLinksOff) < o.IndexOf(SwapStep.BodyLinksOn));   // old shape link out ...
        Assert.True(o.IndexOf(SwapStep.BodyLinksOn) < o.IndexOf(SwapStep.RebakeNow));      // ... new shape link in before the bake
        Assert.True(o.IndexOf(SwapStep.RebakeNow) < o.IndexOf(SwapStep.AttachCover));
    }

    [Fact]
    public void Without_the_veil_the_new_shape_links_also_go_in_before_the_bake()
    {
        var o = OutfitSwapOrder(detach: 0, layersOff: 0, bodyParts: 4, layersOn: 0, attach: 0);
        Assert.Equal(new[] { SwapStep.BodyOn, SwapStep.CofLinksOff, SwapStep.BodyLinksOn, SwapStep.RebakeNow }, o);
    }

    [Fact]
    public void Under_the_full_veil_the_target_shape_goes_on_first_before_any_attachment_changes_both_directions()
    {
        // 2026-12-07 16:04 PT, David: human -> android, the Kay body showed on the human shape with very large breasts
        foreach (var o in new[]
        {
            OutfitSwapOrder(detach: 8, layersOff: 6, bodyParts: 4, layersOn: 2, attach: 15, offFirst: true, coverOn: 12, coverOff: 2, lateOff: 2),   // human -> android
            OutfitSwapOrder(detach: 15, layersOff: 2, bodyParts: 4, layersOn: 6, attach: 8, offFirst: true, coverOn: 2, coverOff: 12, lateOff: 3),  // android -> human
        })
        {
            Assert.Equal(new[] { SwapStep.BodyOn, SwapStep.OldBodyLinksOff, SwapStep.BodyLinksOn, SwapStep.RebakeNow }, o.Take(4));
            int firstAttachChange = o.FindIndex(x => x is SwapStep.DetachAll or SwapStep.AttachCover or SwapStep.AttachAll);
            Assert.True(firstAttachChange > o.IndexOf(SwapStep.RebakeNow));   // no attachment changes before the shape bake
        }
    }

    [Fact]
    public void No_deferred_veil_and_no_old_body_kept_past_the_veil_off()
    {
        // the full veil hides the mesh too, so the old body family comes off under the veil (in its DetachCover phase)
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "textclient", "galatay-text", "OutfitSafe.cs"));
        Assert.DoesNotContain("SwapStep.VeilOn", src);
        Assert.DoesNotContain("deferred until the swap veil is off", src);
        var sv = File.ReadAllText(Path.Combine(RepoRoot(), "textclient", "galatay-text", "SwapVeil.cs"));
        Assert.DoesNotContain("_swap-veil.txt\"", sv);
        Assert.Contains("_login-veil.txt", sv);
    }

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "README.md"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
