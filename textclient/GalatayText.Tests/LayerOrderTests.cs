using LibreMetaverse;
using Xunit;

namespace GalatayText.Tests;

// 2026-12-07 14:28 PT (David): after getting dressed following the tub "you left off the neck fix".
public class LayerOrderTests
{
    static UUID A(int n) => new($"00000000-0000-0000-0000-{n:D12}");
    const string Neck = "VELOUR: BODY NECKFIX (DUNE) Evo X", Angel = "VELOUR: ANGEL Skin for LaraX (SLIM/DUNE)", Jani = "[Glam Affair] Jani [Lelutka EvoX] Chantilly B";

    [Fact]
    public void Saved_outfit_order_is_restored_when_the_cof_links_were_renumbered()
    {
        var outfit = new[]
        {
            new Program.LayerRef(A(1), Angel, WearableType.Tattoo, "@1400"),
            new Program.LayerRef(A(2), Jani, WearableType.Tattoo, "@1401"),
            new Program.LayerRef(A(3), Neck, WearableType.Tattoo, "@1402"),
        };
        var cof = new (UUID, Program.LayerRef)[]
        {
            (A(11), new Program.LayerRef(A(3), Neck, WearableType.Tattoo, "@1400")),
            (A(12), new Program.LayerRef(A(1), Angel, WearableType.Tattoo, "@1401")),
            (A(13), new Program.LayerRef(A(2), Jani, WearableType.Tattoo, "@1402")),
        };
        var (changes, after, _) = Program.PlanLayerOrder(cof, outfit);
        Assert.Equal("@1402", changes[A(11)]);
        Assert.Equal("@1400", changes[A(12)]);
        Assert.Equal("@1401", changes[A(13)]);
        Assert.Equal(new[] { Angel, Jani, Neck }, after[WearableType.Tattoo].Select(r => r.Name));
    }

    [Fact]
    public void Without_a_saved_order_the_neck_fix_goes_on_top_and_unordered_links_get_numbers()
    {
        var outfit = new[] { new Program.LayerRef(A(1), Angel, WearableType.Tattoo, "") };
        var cof = new (UUID, Program.LayerRef)[]
        {
            (A(11), new Program.LayerRef(A(3), Neck, WearableType.Tattoo, "@1400")),
            (A(12), new Program.LayerRef(A(1), Angel, WearableType.Tattoo, "")),
            (A(13), new Program.LayerRef(A(2), Jani, WearableType.Tattoo, "@1401")),
        };
        var (changes, after, _) = Program.PlanLayerOrder(cof, outfit);
        Assert.Equal(Neck, after[WearableType.Tattoo].Last().Name);
        Assert.Equal("@1402", changes[A(11)]);
    }

    [Fact]
    public void Correct_order_is_left_alone()
    {
        var outfit = new[]
        {
            new Program.LayerRef(A(1), Angel, WearableType.Tattoo, "@1400"),
            new Program.LayerRef(A(3), Neck, WearableType.Tattoo, "@1401"),
        };
        var cof = new (UUID, Program.LayerRef)[]
        {
            (A(11), new Program.LayerRef(A(1), Angel, WearableType.Tattoo, "@1400")),
            (A(12), new Program.LayerRef(A(3), Neck, WearableType.Tattoo, "@1401")),
        };
        var (changes, _, _) = Program.PlanLayerOrder(cof, outfit);
        Assert.Empty(changes);
    }

    [Fact]
    public void New_links_take_the_saved_outfit_numbers()
    {
        var outfit = new[]
        {
            new Program.LayerRef(A(1), Angel, WearableType.Tattoo, "@1400"),
            new Program.LayerRef(A(2), Jani, WearableType.Tattoo, "@1401"),
            new Program.LayerRef(A(3), Neck, WearableType.Tattoo, "@1402"),
        };
        var d = Program.NewLayerDescs(new[] { (A(3), WearableType.Tattoo), (A(1), WearableType.Tattoo), (A(2), WearableType.Tattoo) },
            Array.Empty<(UUID, WearableType)>(), outfit, Array.Empty<Program.LayerRef>());
        Assert.Equal("@1400", d[A(1)]);
        Assert.Equal("@1401", d[A(2)]);
        Assert.Equal("@1402", d[A(3)]);
    }
}
