// RedressFast.cs (2026-10-08 ~18:58 PT, David "Yes" to skipping the ~20 s colour re-check on a same-outfit re-dress, and
// the #121 batch + immediate bake applied to the bikini change in/out).
// 1) Re-dressing the SAME outfit (after the tub / beach / toilet / relog) re-wears the very same inventory items, and an
//    item keeps its HUD-applied texture state, so the HUD attach + press + verify + detach is skipped when the remembered
//    colour was applied to exactly these items. Any doubt (no record yet, a piece with a different item id = a fresh copy,
//    a piece not actually worn) runs the HUD step as before. A real outfit switch (new random colour) and the shorts colour
//    match on a switch always run it.
// 2) Every outfit wear (the bikini on/off included): attachments detached together, layer COF links removed / added in one
//    batch each, and the bake requested right away instead of after LibreMetaverse's 5 s debounce per layer change.
using System.Text.Json;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    // Pure: why the HUD step can be skipped on a re-dress (null = run it).
    internal static string RedressHudSkipReason(bool keepColor, string lastPick, IReadOnlyCollection<UUID> recordedItems,
                                                IReadOnlyCollection<UUID> clothing, ISet<UUID> wornNow)
    {
        if (!keepColor) return null;                                       // real outfit switch: new colour
        if (string.IsNullOrWhiteSpace(lastPick)) return null;              // nothing remembered
        if (recordedItems == null || recordedItems.Count == 0) return null; // never recorded which items got it: learn once
        if (clothing == null || clothing.Count == 0) return null;
        var rec = recordedItems.ToHashSet();
        if (!clothing.All(rec.Contains)) return null;                      // fresh copy / different item: re-apply
        if (wornNow == null || !clothing.All(wornNow.Contains)) return null; // not (yet) worn: let the HUD step verify
        return $"same item(s) as when '{lastPick}' was applied, colour kept by the items";
    }

    // Pure: the items that now carry a HUD's colour. A new pick replaces the record; a re-applied remembered colour adds.
    internal static List<UUID> HudColouredItemsAfter(IEnumerable<UUID> before, IEnumerable<UUID> clothing, bool newPick) =>
        (newPick ? clothing : (before ?? Enumerable.Empty<UUID>()).Concat(clothing)).Where(u => u != UUID.Zero).Distinct().OrderBy(u => u.ToString()).ToList();

    internal static string FormatItemList(IEnumerable<UUID> ids) => string.Join(",", ids.Select(i => i.ToString()));
    internal static List<UUID> ParseItemList(string s) =>
        (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Select(x => UUID.TryParse(x, out var u) ? u : UUID.Zero).Where(u => u != UUID.Zero).Distinct().ToList();

    // ---- which items each HUD's remembered colour was applied to (run/hud-last-items.json) ---------------------------
    static string HudLastItemsFile => Env("GT_HUD_LAST_ITEMS", Path.Combine(Path.GetDirectoryName(LastNamedOutfitFile) ?? "/tmp", "hud-last-items.json"));
    static List<UUID> HudLastItems(UUID hud)
    {
        try { return File.Exists(HudLastItemsFile) && ParseHudLastPicks(File.ReadAllText(HudLastItemsFile)).TryGetValue(hud.ToString(), out var v) ? ParseItemList(v) : new(); }
        catch { return new(); }
    }
    static void SaveHudLastItems(UUID hud, IEnumerable<UUID> clothing, bool newPick)
    {
        try
        {
            var d = File.Exists(HudLastItemsFile) ? ParseHudLastPicks(File.ReadAllText(HudLastItemsFile)) : new(StringComparer.OrdinalIgnoreCase);
            d[hud.ToString()] = FormatItemList(HudColouredItemsAfter(newPick ? null : HudLastItems(hud), clothing, newPick));
            Directory.CreateDirectory(Path.GetDirectoryName(HudLastItemsFile)!);
            File.WriteAllText(HudLastItemsFile, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log("hud", "last-items save: " + ex.Message); }
    }

    // ---- outfit wear order ----------------------------------------------------------------------------------------
    internal enum SwapStep { DetachAll, LayersOff, BodyOn, LayersOn, CofLinksOff, CofLinksOn, BodyLinksOn, RebakeNow, AttachAll, DetachRest, AttachCover, DetachCover, VeilOn }

    // Pure: the order of an outfit wear (the bikini on/off included). Old attachments all detached at once, layer changes
    // sent together, COF links removed / added in one batch each, the bake right away; new attachments only after that
    // (and after the short pause that keeps a new hair from landing on the old one).
    // 2026-10-12 16:13 (beach swap interrupted by a 96 s freeze left her naked): put the NEW things on first, then take
    // the old ones off, so an interrupted swap leaves her wearing both outfits, never nothing.
    // 2026-12-06 (GAL-23, David t3734u/t3745u: "your human clothes appeared before you put the veil over your robot body"): the swap veil is a
    // SYSTEM body alpha: it hides the system avatar and BOM skin on the LaraX body, never mesh with its own textures (Kay body and head pieces,
    // clothes). offFirst (veil on, either direction) therefore runs in phases, so the mesh that is NOT hidden never shows next to the mesh
    // that goes away and the head never floats without a body (2026-12-07 10:37-10:38 test, GAL-23 follow-up):
    //   1 DetachAll    old "other" pieces (clothes, jewellery, shoes, HUD-less extras): the LaraX clothes must not sit on the Kay body
    //   2 LayersOff, BodyOn (new shape/skin), CofLinksOff (old links), LayersOn, CofLinksOn, RebakeNow: the human/android skin is baked before
    //     anything else changes, so the head (BOM) shows the new skin early
    //   3 AttachCover  the NEW mesh body family on (body, add-on, skeleton, hands, feet, Kay HP): hidden by the veil when BOM, else visible,
    //                  while the OLD body is still on, so the head always has a body
    //   4 DetachCover  the OLD body family off (Kay body/hands/feet/headphones/HP, or the LaraX body and add-on)
    //   5 AttachAll    the rest of the new outfit (hair, eyes, clothes, ...)
    //   6 DetachRest   old hair, eyes and head pieces last: eyes and hair are swapped, never missing
    // coverOn / coverOff / lateOff say how many of attach / detach belong to phases 3, 4 and 6; without them (and without offFirst) the order is
    // the one from before: new things on, old things off.
    internal static List<SwapStep> OutfitSwapOrder(int detach, int layersOff, int bodyParts, int layersOn, int attach, bool offFirst = false,
        int coverOn = 0, int coverOff = 0, int lateOff = 0, bool veilLate = false)
    {
        var s = new List<SwapStep>();
        if (offFirst)
        {
            if (detach - coverOff - lateOff > 0) s.Add(SwapStep.DetachAll);
            if (layersOff > 0) s.Add(SwapStep.LayersOff);
            if (bodyParts > 0) s.Add(SwapStep.BodyOn);
            if (detach > 0 || layersOff > 0 || bodyParts > 0) s.Add(SwapStep.CofLinksOff);
            if (layersOn > 0) s.Add(SwapStep.LayersOn);
            if (layersOn > 0) s.Add(SwapStep.CofLinksOn);
            if (bodyParts > 0) s.Add(SwapStep.BodyLinksOn);   // GAL-26: the new shape/skin links go in before this bake (they used to be linked only after the loop)
            if (layersOff > 0 || layersOn > 0 || bodyParts > 0) s.Add(SwapStep.RebakeNow);
            if (coverOn > 0) s.Add(SwapStep.AttachCover);
            if (veilLate) s.Add(SwapStep.VeilOn);             // GAL-26: human -> android: the body veil only once the new android body is on (it would hide the BOM LaraX body)
            if (coverOff > 0) s.Add(SwapStep.DetachCover);
            if (attach - coverOn > 0) s.Add(SwapStep.AttachAll);
            if (lateOff > 0) s.Add(SwapStep.DetachRest);
            return s;
        }
        if (bodyParts > 0) s.Add(SwapStep.BodyOn);
        if (layersOn > 0) s.Add(SwapStep.LayersOn);
        if (attach > 0) s.Add(SwapStep.AttachAll);
        if (detach > 0) s.Add(SwapStep.DetachAll);
        if (layersOff > 0) s.Add(SwapStep.LayersOff);
        if (detach > 0 || layersOff > 0 || bodyParts > 0) s.Add(SwapStep.CofLinksOff);   // GAL-26: the replaced body-part links too
        if (layersOn > 0) s.Add(SwapStep.CofLinksOn);
        if (bodyParts > 0) s.Add(SwapStep.BodyLinksOn);
        if (layersOff > 0 || layersOn > 0 || bodyParts > 0) s.Add(SwapStep.RebakeNow);
        return s;
    }

    // Pure (tested): the order new attachments go on in a swap. The mesh body first, on its own (the rest waits until it is worn), then its
    // add-ons, head, skeleton, hands and feet, hair, and clothing last; same rank keeps the outfit's order. 2026-12-06 (GAL-23): the LaraX
    // Petite add-on and the top rezzed two seconds BEFORE the body; the add-on must find the body worn to switch its chest to Petite.
    internal static int SwapAttachRank(string name)
    {
        var n = name ?? "";
        bool addOn = n.Contains("Add-on", StringComparison.OrdinalIgnoreCase);
        bool hud = OutfitSendRank(n) == 8;
        if (!hud && !addOn && (OutfitGroup(n) == "body" || (BodyFamily(n) != null && System.Text.RegularExpressions.Regex.IsMatch(n, @"\bBody\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))))
            return 0;                                                                             // the mesh body itself
        if (!hud && addOn && BodyFamily(n) != null) return 1;                                     // its add-on, right after it
        int r = OutfitSendRank(n);
        return r == 0 ? 4 : r + 1;                                                                // 'Body' in a garment name is no body
    }

    static readonly System.Text.RegularExpressions.Regex SwapEyesRx = new(@"eyes?\b|lel evox|teeth|gums", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex KayHpRx = new(@"^\s*Kay\s+HP\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    internal enum SwapClass { Other, Cover, Late }

    /// <summary>Pure (tested): which swap phase an attachment belongs to. Cover = a mesh body family piece (Kay / CALISTA / LaraX body and add-on,
    /// Kay HP), Late = hair, head, eyes, teeth (swapped last so they are never missing), Other = everything else (clothes, jewellery, shoes).
    /// HUDs are Other.</summary>
    internal static SwapClass ClassifySwap(string name)
    {
        var n = name ?? "";
        if (OutfitSendRank(n) == 8) return SwapClass.Other;
        if (OutfitGroup(n) is "hair" or "head" || SwapEyesRx.IsMatch(n)) return SwapClass.Late;
        if (BodyFamily(n) != null || KayHpRx.IsMatch(n)) return SwapClass.Cover;
        return SwapClass.Other;
    }

    internal sealed record SwapPhases(List<UUID> DetachOther, List<UUID> DetachCover, List<UUID> DetachLate, List<UUID> AttachCover, List<UUID> AttachRest);

    /// <summary>Pure (tested): the veil's phases for a planned swap (see OutfitSwapOrder). Cover attaches come out body first.</summary>
    internal static SwapPhases PlanVeiledSwap(IReadOnlyList<(UUID id, string name)> detach, IReadOnlyList<(UUID id, string name)> attach)
    {
        var d = detach ?? Array.Empty<(UUID, string)>(); var a = attach ?? Array.Empty<(UUID, string)>();
        var cover = a.Where(x => ClassifySwap(x.name) == SwapClass.Cover).ToList();
        var rest = a.Where(x => ClassifySwap(x.name) != SwapClass.Cover).ToList();
        var (cf, cr) = SwapAttachOrder(cover); var (rf, rr) = SwapAttachOrder(rest);
        return new SwapPhases(
            d.Where(x => ClassifySwap(x.name) == SwapClass.Other).Select(x => x.id).ToList(),
            d.Where(x => ClassifySwap(x.name) == SwapClass.Cover).Select(x => x.id).ToList(),
            d.Where(x => ClassifySwap(x.name) == SwapClass.Late).Select(x => x.id).ToList(),
            cf.Concat(cr).ToList(), rf.Concat(rr).ToList());
    }

    // GAL-26 (2026-12-07 14:09-14:11 PT, David t3779u + 14:12: in both directions "you never hid your face, so it was floating by itself and
    // had the wrong shape until the very end"). Two causes:
    //  - shape: the early CofLinksOff removed the OLD shape/skin links, but the NEW body-part links were only added after the whole step loop
    //    ('outfit swap (body parts)' 14:09:39 / 14:11:02), so the early bake (COF v4317 14:09:33, v4361 14:10:58) had NO shape linked.
    //    Fix: SwapStep.BodyLinksOn right before the early RebakeNow.
    //  - head: the LeLutka EvoX head is in BOTH outfits and stays on; the swap veil is a body-only system alpha, which hides the BOM LaraX
    //    body but not the mesh EvoX head nor the Kay mesh. So whenever the veil was on and the Kay pieces were not worn, only the head showed.
    //    human -> android: veil on 14:09:30, Kay on 14:09:33-37 -> veil only after the new Kay family is worn (SwapStep.VeilOn).
    //    android -> human: Kay off 14:11:00, veil off 14:11:14 -> the old Kay family comes off only after the veil is off.
    internal enum BodySwapDir { None, HumanToAndroid, AndroidToHuman }

    /// <summary>Pure (tested): which way a body swap goes, from the body families worn and in the target outfit.</summary>
    internal static BodySwapDir BodySwapDirection(IEnumerable<string> wornNames, IEnumerable<string> targetNames)
    {
        var worn = (wornNames ?? Enumerable.Empty<string>()).Where(n => OutfitSendRank(n) != 8).Select(BodyFamily).Where(f => f != null).ToHashSet();   // the LaraX HUD stays on in android outfits
        var target = (targetNames ?? Enumerable.Empty<string>()).Select(BodyFamily).Where(f => f != null).ToHashSet();
        bool wornAndroid = worn.Any(IsAndroidFamily), targetAndroid = target.Any(IsAndroidFamily);
        bool wornHuman = worn.Contains("larax"), targetHuman = target.Contains("larax");
        if (wornHuman && targetAndroid && !wornAndroid) return BodySwapDir.HumanToAndroid;
        if (wornAndroid && targetHuman && !targetAndroid) return BodySwapDir.AndroidToHuman;
        return BodySwapDir.None;
    }

    internal static (List<UUID> first, List<UUID> rest) SwapAttachOrder(IReadOnlyList<(UUID id, string name)> attach)
    {
        var ordered = (attach ?? Array.Empty<(UUID, string)>()).Select((a, i) => (a, i, r: SwapAttachRank(a.name)))
                                    .OrderBy(x => x.r).ThenBy(x => x.i).ToList();
        var first = ordered.Where(x => x.r == 0).Select(x => x.a.id).ToList();
        return (first, ordered.Where(x => x.r != 0).Select(x => x.a.id).ToList());
    }
}
