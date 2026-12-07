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
    internal enum SwapStep { DetachAll, LayersOff, BodyOn, LayersOn, CofLinksOff, CofLinksOn, RebakeNow, AttachAll, DetachRest }

    // Pure: the order of an outfit wear (the bikini on/off included). Old attachments all detached at once, layer changes
    // sent together, COF links removed / added in one batch each, the bake right away; new attachments only after that
    // (and after the short pause that keeps a new hair from landing on the old one).
    // 2026-10-12 16:13 (beach swap interrupted by a 96 s freeze left her naked): put the NEW things on first, then take
    // the old ones off, so an interrupted swap leaves her wearing both outfits, never nothing.
    // 2026-12-06 (GAL-23, David t3734u/t3745u: "your human clothes appeared before you put the veil over your robot body"): on an
    // android -> human change the swap veil is a SYSTEM body alpha, so it hides the system avatar but never the Kay mesh. Log 21:45:14-16:
    // top, jeans and Petite add-on rezzed at :14, the LaraX body at :16, the Kay pieces only went at :16. offFirst (veil on) turns the order
    // round: the old mesh body pieces come off first (the veil hides the bare system body meanwhile), then the new body parts and layers,
    // the COF and the bake, then the new attachments (mesh body first, see SwapAttachOrder), and last the rest of the old attachments
    // (hair, eyes, headphones: off only once the new ones are on, so the head is never bald; see SplitVeiledDetach).
    internal static List<SwapStep> OutfitSwapOrder(int detach, int layersOff, int bodyParts, int layersOn, int attach, bool offFirst = false)
    {
        var s = new List<SwapStep>();
        if (offFirst)
        {
            if (detach > 0) s.Add(SwapStep.DetachAll);
            if (layersOff > 0) s.Add(SwapStep.LayersOff);
            if (bodyParts > 0) s.Add(SwapStep.BodyOn);
            if (detach > 0 || layersOff > 0 || bodyParts > 0) s.Add(SwapStep.CofLinksOff);
            if (layersOn > 0) s.Add(SwapStep.LayersOn);
            if (layersOn > 0) s.Add(SwapStep.CofLinksOn);
            if (layersOff > 0 || layersOn > 0 || bodyParts > 0) s.Add(SwapStep.RebakeNow);
            if (attach > 0) s.Add(SwapStep.AttachAll);
            if (detach > 0) s.Add(SwapStep.DetachRest);
            return s;
        }
        if (bodyParts > 0) s.Add(SwapStep.BodyOn);
        if (layersOn > 0) s.Add(SwapStep.LayersOn);
        if (attach > 0) s.Add(SwapStep.AttachAll);
        if (detach > 0) s.Add(SwapStep.DetachAll);
        if (layersOff > 0) s.Add(SwapStep.LayersOff);
        if (detach > 0 || layersOff > 0) s.Add(SwapStep.CofLinksOff);
        if (layersOn > 0) s.Add(SwapStep.CofLinksOn);
        if (layersOff > 0 || layersOn > 0) s.Add(SwapStep.RebakeNow);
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

    // Pure (tested): under the swap veil, which old attachments come off FIRST (the old mesh body family: Kay / CALISTA / LaraX pieces) and
    // which only after the new attachments are on (everything else).
    internal static (List<UUID> first, List<UUID> rest) SplitVeiledDetach(IReadOnlyList<(UUID id, string name)> detach)
    {
        var d = detach ?? Array.Empty<(UUID, string)>();
        return (d.Where(x => BodyFamily(x.name) != null).Select(x => x.id).ToList(), d.Where(x => BodyFamily(x.name) == null).Select(x => x.id).ToList());
    }

    internal static (List<UUID> first, List<UUID> rest) SwapAttachOrder(IReadOnlyList<(UUID id, string name)> attach)
    {
        var ordered = (attach ?? Array.Empty<(UUID, string)>()).Select((a, i) => (a, i, r: SwapAttachRank(a.name)))
                                    .OrderBy(x => x.r).ThenBy(x => x.i).ToList();
        var first = ordered.Where(x => x.r == 0).Select(x => x.a.id).ToList();
        return (first, ordered.Where(x => x.r != 0).Select(x => x.a.id).ToList());
    }
}
