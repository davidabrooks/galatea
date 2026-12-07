using GalatayText;
using LibreMetaverse;
using Xunit;
using static GalatayText.Program;

namespace GalatayText.Tests;

/// <summary>GAL-23 (2026-12-06, David t3734u/t3745u/t3748u): android -> human swaps put the human clothes on over the Kay mesh, left the
/// android shape and Misaki skin linked next to the human ones (the sim then drew the android shape), and rezzed the LaraX Petite add-on
/// and the top before the body.</summary>
public class Gal23SwapTests
{
    static UUID U(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    [Fact]
    public void Under_the_swap_veil_the_old_mesh_comes_off_before_anything_new_goes_on()
    {
        var o = OutfitSwapOrder(detach: 15, layersOff: 2, bodyParts: 4, layersOn: 6, attach: 8, offFirst: true);
        Assert.Equal(SwapStep.DetachAll, o[0]);
        Assert.Equal(SwapStep.DetachRest, o[^1]);                                      // hair, eyes etc. off only after the new ones are on
        Assert.Equal(SwapStep.AttachAll, o[^2]);
        Assert.True(o.IndexOf(SwapStep.BodyOn) < o.IndexOf(SwapStep.CofLinksOff));      // old body-part links go after the new parts are on
        Assert.True(o.IndexOf(SwapStep.CofLinksOff) < o.IndexOf(SwapStep.RebakeNow));   // and before the bake: never two shapes baked
        Assert.True(o.IndexOf(SwapStep.CofLinksOn) < o.IndexOf(SwapStep.RebakeNow));
        Assert.True(o.IndexOf(SwapStep.RebakeNow) < o.IndexOf(SwapStep.AttachAll));
        Assert.Equal(o.Count, o.Distinct().Count());
    }

    [Fact]
    public void Under_the_veil_only_the_old_body_pieces_come_off_first()
    {
        var (first, rest) = SplitVeiledDetach(new List<(UUID, string)>
        {
            (U(1), "MISAKI -Kay Body"), (U(2), "MISAKI -Kay HandL"), (U(3), "MISAKI -Kay 3.0 Skeleton"), (U(4), "CALISTA hair long (chrome cap)"),
            (U(5), "Cyber_Eyes(mech) L"), (U(6), "Kay HP"),
        });
        Assert.Equal(new[] { U(1), U(2), U(3) }, first);
        Assert.Equal(new[] { U(4), U(5), U(6) }, rest);   // no bald head: the old hair goes after the new hair is on
    }

    [Fact]
    public void Without_the_veil_the_order_is_unchanged_new_on_first()
    {
        var o = OutfitSwapOrder(2, 3, 4, 0, 2);
        Assert.True(o.IndexOf(SwapStep.AttachAll) < o.IndexOf(SwapStep.DetachAll));
        Assert.Equal(o, OutfitSwapOrder(2, 3, 4, 0, 2, offFirst: false));
    }

    [Fact]
    public void Body_parts_only_under_the_veil_still_bake()
    {
        var o = OutfitSwapOrder(0, 0, 4, 0, 0, offFirst: true);
        Assert.Equal(new[] { SwapStep.BodyOn, SwapStep.CofLinksOff, SwapStep.RebakeNow }, o);
        Assert.DoesNotContain(SwapStep.DetachRest, OutfitSwapOrder(2, 0, 4, 0, 2));   // never in the normal order
    }

    [Fact]
    public void The_mesh_body_goes_on_alone_first_then_its_add_on_and_clothing_last()
    {
        var items = new List<(UUID, string)>
        {
            (U(1), "[ARTi'S] Strapless Top - Lara PetiteX"),
            (U(2), "Maitreya Mesh Body - LaraX Petite Add-on V1.1"),
            (U(3), "Maitreya LaraX Vintage Jeans Low-Waist #3 (Flat)"),
            (U(4), "Maitreya Mesh Body - LaraX HUD V1.1"),
            (U(5), "DOUX - Oasis Hairstyle [M/Long]"),
            (U(6), "Maitreya Mesh Body - LaraX V1.1"),
            (U(7), "/ EYES / lel evox 4.0"),
            (U(8), "TETRA Bodysuit - LaraX Petite"),
        };
        var (first, rest) = SwapAttachOrder(items);
        Assert.Equal(new[] { U(6) }, first);                      // only the body, on its own
        Assert.Equal(U(2), rest[0]);                              // the Petite add-on right after it
        Assert.Equal(U(4), rest[^1]);                             // HUDs last
        Assert.True(rest.IndexOf(U(5)) < rest.IndexOf(U(1)));     // hair before clothing
        Assert.DoesNotContain(U(8), first);                       // 'Body' in a garment name is no mesh body
        Assert.Equal(items.Count, first.Count + rest.Count);
    }

    [Fact]
    public void Kay_body_first_for_the_android_outfit()
    {
        var (first, rest) = SwapAttachOrder(new List<(UUID, string)> { (U(1), "MISAKI -Kay HandL"), (U(2), "MISAKI -Kay Body"), (U(3), "MISAKI -Kay 3.0 Skeleton") });
        Assert.Equal(new[] { U(2) }, first);
        Assert.Equal(new[] { U(1), U(3) }, rest);
    }

    [Fact]
    public void Replaced_body_parts_come_from_the_library_list_and_the_cof()
    {
        var target = new[] { (U(10), WearableType.Shape), (U(11), WearableType.Skin) };   // Jani shape, VELOUR skin
        var lib = new[] { (U(10), WearableType.Shape), (U(11), WearableType.Skin), (U(30), WearableType.Eyes) };
        var cof = new[] { (U(20), WearableType.Shape), (U(21), WearableType.Skin), (U(10), WearableType.Shape) };   // android shape + Misaki still linked
        var r = ReplacedBodyParts(target, lib.Concat(cof));
        Assert.Equal(new[] { U(20), U(21) }, r);                // never the target's own parts, never a type the outfit doesn't bring
    }

    [Fact]
    public void Cof_sync_never_links_a_second_shape_or_skin()
    {
        var linked = new[] { (U(10), WearableType.Shape), (U(11), WearableType.Skin) };
        Assert.NotNull(CofSyncSkipReason(U(20), WearableType.Shape, new HashSet<UUID>(), linked));   // stale android shape from the library list
        Assert.NotNull(CofSyncSkipReason(U(21), WearableType.Skin, null, linked));                    // Misaki skin
        Assert.Null(CofSyncSkipReason(U(10), WearableType.Shape, null, linked));                      // the linked one itself
        Assert.Null(CofSyncSkipReason(U(30), WearableType.Eyes, null, linked));                       // a missing type still gets linked
        Assert.Null(CofSyncSkipReason(U(40), null, null, linked));                                    // attachments: unchanged
        Assert.NotNull(CofSyncSkipReason(U(40), null, new HashSet<UUID> { U(40) }, linked));          // just taken off
    }
}
