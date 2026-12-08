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
    public void Under_the_swap_veil_the_swap_runs_in_phases_with_the_head_never_bodiless()
    {
        var o = OutfitSwapOrder(detach: 15, layersOff: 2, bodyParts: 4, layersOn: 6, attach: 8, offFirst: true, coverOn: 4, coverOff: 5, lateOff: 3);
        Assert.Equal(new[]
        {
            SwapStep.BodyOn, SwapStep.OldBodyLinksOff, SwapStep.BodyLinksOn, SwapStep.RebakeNow,   // the target shape first
            SwapStep.DetachAll, SwapStep.LayersOff, SwapStep.CofLinksOff, SwapStep.LayersOn, SwapStep.CofLinksOn, SwapStep.RebakeNow,
            SwapStep.AttachCover, SwapStep.DetachCover, SwapStep.AttachAll, SwapStep.DetachRest,
        }, o);
        Assert.True(o.IndexOf(SwapStep.AttachCover) < o.IndexOf(SwapStep.DetachCover));   // the new body family is on before the old one goes: no floating head
        Assert.True(o.IndexOf(SwapStep.RebakeNow) < o.IndexOf(SwapStep.AttachCover));     // the new skin is baked before any Kay piece rezzes
        Assert.Equal(SwapStep.DetachRest, o[^1]);                                          // old hair and eyes last
    }

    [Fact]
    public void Human_to_android_clothes_come_off_the_body_before_the_Kay_pieces_go_on()
    {
        var o = OutfitSwapOrder(detach: 6, layersOff: 0, bodyParts: 2, layersOn: 0, attach: 9, offFirst: true, coverOn: 7, coverOff: 2, lateOff: 1);
        Assert.True(o.IndexOf(SwapStep.DetachAll) < o.IndexOf(SwapStep.AttachCover));
        Assert.DoesNotContain(SwapStep.LayersOff, o);
        Assert.Equal(1, o.Count(x => x == SwapStep.AttachAll));
    }

    [Fact]
    public void Phases_with_nothing_to_do_are_left_out()
    {
        var o = OutfitSwapOrder(detach: 5, layersOff: 0, bodyParts: 0, layersOn: 0, attach: 4, offFirst: true, coverOn: 4, coverOff: 5, lateOff: 0);
        Assert.Equal(new[] { SwapStep.CofLinksOff, SwapStep.AttachCover, SwapStep.DetachCover }, o);   // nothing 'other', nothing late, nothing besides the cover to attach
    }

    [Fact]
    public void Swap_classes_cover_late_and_other()
    {
        foreach (var n in new[] { "MISAKI -Kay Body", "MISAKI -Kay HandL", "MISAKI -Kay 3.0 Skeleton", "Kay HP", "MISAKI -Kay Headphones", "Maitreya Mesh Body - LaraX V1.1", "Maitreya Mesh Body - LaraX Petite Add-on V1.1", "CALISTA body" })
            Assert.Equal(SwapClass.Cover, ClassifySwap(n));
        foreach (var n in new[] { "CALISTA hair long (chrome cap)", "Cyber_Eyes(mech) L", "Cyber_Eyes(mech) R", "/ EYES / lel evox 4.0", "DOUX - Oasis Hairstyle [M/Long]" })
            Assert.Equal(SwapClass.Late, ClassifySwap(n));
        foreach (var n in new[] { "[ARTi'S] Strapless Top - Lara PetiteX", "TETRA Bodysuit - LaraX Petite", "Maitreya Mesh Body - LaraX HUD V1.1", "Heol earrings" })
            Assert.Equal(SwapClass.Other, ClassifySwap(n));
    }

    [Fact]
    public void Android_to_human_plan_Kay_head_pieces_leave_with_the_body_and_hair_and_eyes_last()
    {
        var p = PlanVeiledSwap(new List<(UUID, string)>
        {
            (U(1), "MISAKI -Kay Body"), (U(2), "MISAKI -Kay HandL"), (U(3), "MISAKI -Kay 3.0 Skeleton"), (U(4), "CALISTA hair long (chrome cap)"),
            (U(5), "Cyber_Eyes(mech) L"), (U(6), "Kay HP"), (U(7), "MISAKI -Kay Headphones"), (U(8), "Heol earrings"),
        }, new List<(UUID, string)>
        {
            (U(21), "[ARTi'S] Strapless Top - Lara PetiteX"), (U(22), "Maitreya Mesh Body - LaraX Petite Add-on V1.1"), (U(23), "DOUX - Oasis Hairstyle [M/Long]"),
            (U(24), "Maitreya Mesh Body - LaraX V1.1"), (U(25), "/ EYES / lel evox 4.0"),
        });
        Assert.Equal(new[] { U(8) }, p.DetachOther);
        Assert.Equal(new[] { U(1), U(2), U(3), U(6), U(7) }, p.DetachCover.OrderBy(x => x));   // body, hands, skeleton, HP and headphones together
        Assert.Equal(new[] { U(4), U(5) }, p.DetachLate);                                       // old hair and eyes after the new ones
        Assert.Equal(new[] { U(24), U(22) }, p.AttachCover);                                    // body first, then the add-on
        Assert.Equal(3, p.AttachRest.Count);
        Assert.True(p.AttachRest.IndexOf(U(23)) < p.AttachRest.IndexOf(U(21)));                 // hair before the top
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
        Assert.Equal(new[] { SwapStep.BodyOn, SwapStep.OldBodyLinksOff, SwapStep.BodyLinksOn, SwapStep.RebakeNow }, o);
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
