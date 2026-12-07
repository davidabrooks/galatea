// LayerOrder.cs (2026-12-07, David 14:28 PT: after getting dressed following the tub, "you left off the neck fix"; a
// force rebake did not help). Bakes-on-Mesh layers of one wearable type (tattoos, alphas, universals) are stacked by the
// order number in their Current Outfit link description ("@<type*100 + n>", n = 0 bottom). The fast COF link batch
// (FastLayers.cs) numbered NEW links by counting the layers of that type in the library's wearables list, and links added
// by the COF sync got no order string at all. When the android -> human swap (14:10:57) removed and re-added the human
// skin tattoos, the new links got numbers that did not match the saved outfit's order, and the server baked the body skin
// above 'VELOUR: BODY NECKFIX'. The earlier tub redress (10:58, morning) removed no layers, so it kept the order.
//
// Now: after every outfit wear / redress the COF layer links are checked against the saved outfit's own layer order
// (the descriptions of the links in the My Outfits folder, which Firestorm's "save outfit" keeps); links whose order
// differs are rewritten, new links are created with the saved order, and the result is logged bottom -> top.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal readonly record struct LayerRef(UUID Item, string Name, WearableType Type, string Desc);

    // Pure: "@<type*100 + n>" as the viewer writes it (same rules as LibreMetaverse's TryParseCofLinkDescription)
    internal static bool TryParseLayerDesc(string desc, out WearableType type, out int n)
    {
        type = WearableType.Invalid; n = 0;
        if (string.IsNullOrEmpty(desc) || desc[0] != '@' || !int.TryParse(desc.Substring(1), out var order) || order < 0
            || order / 100 >= (int)WearableType.Invalid) return false;
        type = (WearableType)(order / 100); n = order % 100;
        return true;
    }

    internal static bool IsLayeredType(WearableType t) =>
        t is not (WearableType.Shape or WearableType.Skin or WearableType.Hair or WearableType.Eyes or WearableType.Physics or WearableType.Invalid);

    static string LayerDesc(WearableType t, int n) => $"@{(int)t * 100 + n}";

    // Pure: the order the saved outfit gives the layers of one type, or null when its links carry no usable order
    // (none, or two layers with the same number). Bottom -> top.
    internal static List<UUID>? OutfitTypeOrder(IEnumerable<LayerRef> outfit, WearableType type)
    {
        var ls = outfit.Where(o => o.Type == type).GroupBy(o => o.Item).Select(g => g.First()).ToList();
        if (ls.Count == 0) return null;
        var parsed = new List<(UUID item, int n)>();
        foreach (var l in ls)
        {
            if (!TryParseLayerDesc(l.Desc, out var t, out var n) || t != type) return null;
            parsed.Add((l.Item, n));
        }
        if (parsed.Select(p => p.n).Distinct().Count() != parsed.Count) return null;
        return parsed.OrderBy(p => p.n).Select(p => p.item).ToList();
    }

    // Pure: neck fix layers go on top of the skin layers of their type (David's saved order; JuicyBomb: body skin ->
    // face skin -> neck fix on top). Only used when the saved outfit has no usable order.
    internal static bool IsNeckFixLayer(string name) => (name ?? "").Contains("neckfix", StringComparison.OrdinalIgnoreCase)
        || (name ?? "").Contains("neck fix", StringComparison.OrdinalIgnoreCase);

    // Pure: plan new descriptions for the COF layer links.
    // cof: the clothing-layer links in the COF now (with their descriptions); outfit: the saved outfit's links (with theirs).
    // fallbackBefore: COF layer order remembered from before this change (bottom -> top), used when the outfit has none.
    // Result: link -> new description, only for links that must change; plus the resulting bottom -> top order per type.
    internal static (Dictionary<UUID, string> changes, Dictionary<WearableType, List<LayerRef>> orderAfter, List<string> notes) PlanLayerOrder(
        IReadOnlyList<(UUID link, LayerRef r)> cof, IReadOnlyList<LayerRef> outfit, IReadOnlyDictionary<WearableType, List<UUID>> fallbackBefore = null)
    {
        var changes = new Dictionary<UUID, string>();
        var after = new Dictionary<WearableType, List<LayerRef>>();
        var notes = new List<string>();
        foreach (var type in cof.Select(c => c.r.Type).Where(IsLayeredType).Distinct())
        {
            var links = cof.Where(c => c.r.Type == type).GroupBy(c => c.r.Item).Select(g => g.First()).ToList();
            if (links.Count < 2) continue;   // a single layer has nothing to be stacked against
            List<UUID> wanted = null; string src = null;
            var outfitOrder = OutfitTypeOrder(outfit, type);
            if (outfitOrder != null && links.All(l => outfitOrder.Contains(l.r.Item))) { wanted = outfitOrder.Where(i => links.Any(l => l.r.Item == i)).ToList(); src = "saved outfit"; }
            else if (fallbackBefore != null && fallbackBefore.TryGetValue(type, out var fb) && links.All(l => fb.Contains(l.r.Item)))
            { wanted = fb.Where(i => links.Any(l => l.r.Item == i)).ToList(); src = "order before the change"; }
            else
            {
                // current order as the server reads it: ordered links by number first, unordered ones on top, by name
                var cur = links.Select(l =>
                {
                    var valid = TryParseLayerDesc(l.r.Desc, out var t, out var n) && t == type;
                    return (l, valid, n);
                }).OrderBy(x => x.valid ? 0 : 1).ThenBy(x => x.n).ThenBy(x => x.l.r.Name, StringComparer.Ordinal).Select(x => x.l.r.Item).ToList();
                // neck fix on top
                wanted = cur.Where(i => !IsNeckFixLayer(links.First(l => l.r.Item == i).r.Name))
                            .Concat(cur.Where(i => IsNeckFixLayer(links.First(l => l.r.Item == i).r.Name))).ToList();
                src = "neck fix on top (no saved order)";
            }
            var ordered = wanted.Select(i => links.First(l => l.r.Item == i)).ToList();
            after[type] = ordered.Select(l => l.r).ToList();
            bool changed = false;
            for (int k = 0; k < ordered.Count; k++)
            {
                var want = LayerDesc(type, k);
                var valid = TryParseLayerDesc(ordered[k].r.Desc, out var t, out var n) && t == type;
                if (!valid || n != k) { changes[ordered[k].link] = want; changed = true; }
            }
            if (changed) notes.Add($"{type}: reordered by {src}");
        }
        return (changes, after, notes);
    }

    // Pure: descriptions for layer links about to be created: the saved outfit's order when it has one for every layer
    // of that type (existing COF links included), else the count-based numbering (LayerLinkDescs).
    internal static Dictionary<UUID, string> NewLayerDescs(IEnumerable<(UUID id, WearableType type)> adding,
        IEnumerable<(UUID id, WearableType type)> wornBefore, IReadOnlyList<LayerRef> outfit, IReadOnlyList<LayerRef> cofNow)
    {
        var add = adding.GroupBy(a => a.id).Select(g => g.First()).ToList();
        var res = LayerLinkDescs(add, wornBefore);
        foreach (var type in add.Select(a => a.type).Where(IsLayeredType).Distinct())
        {
            var outfitOrder = OutfitTypeOrder(outfit, type);
            if (outfitOrder == null) continue;
            var all = cofNow.Where(c => c.Type == type).Select(c => c.Item).Concat(add.Where(a => a.type == type).Select(a => a.id)).Distinct().ToList();
            if (!all.All(outfitOrder.Contains)) continue;
            var ordered = outfitOrder.Where(all.Contains).ToList();
            foreach (var a in add.Where(a => a.type == type)) res[a.id] = LayerDesc(type, ordered.IndexOf(a.id));
        }
        return res;
    }

    // Layer links of a folder (COF or a saved outfit): the link's own description carries the order number
    static async Task<List<(UUID link, LayerRef lr)>> LayerLinksOf(UUID folder, CancellationToken ct)
    {
        var res = new List<(UUID, LayerRef)>();
        foreach (var l in (await ReadFolderRO(folder, ct)).OfType<InventoryItem>().Where(i => i.ParentUUID == folder && i.IsLink()))
        {
            if (await FetchItemRO(l.AssetUUID, ct) is not InventoryWearable w || w.AssetType == AssetType.Bodypart || !IsLayeredType(w.WearableType)) continue;
            res.Add((l.UUID, new LayerRef(w.UUID, w.Name ?? l.Name, w.WearableType, l.Description ?? "")));
        }
        return res;
    }

    static string LayerOrderText(Dictionary<WearableType, List<LayerRef>> order) =>
        string.Join("; ", order.Select(kv => $"{kv.Key} bottom->top: " + string.Join(" < ", kv.Value.Select(r => $"'{r.Name}'"))));

    // Check (and fix) the COF layer order against the saved outfit. Returns a report line; rebakes when it changed something.
    static async Task<string> CheckLayerOrder(InventoryFolder outfit, string why, CancellationToken ct)
    {
        try
        {
            var cof = await CofFolder(ct); if (cof == null) return "layer order: Current Outfit folder not found";
            var cofLinks = await LayerLinksOf(cof.UUID, ct);
            var outfitLinks = outfit == null ? new List<(UUID, LayerRef)>() : await LayerLinksOf(outfit.UUID, ct);
            var (changes, after, notes) = PlanLayerOrder(cofLinks, outfitLinks.Select(o => o.Item2).ToList());
            var orderTxt = LayerOrderText(after);
            if (changes.Count == 0) { var ok = $"layer order ok ({why}){(orderTxt.Length > 0 ? ": " + orderTxt : "")}"; Log("outfit", ok); return ok; }
            var done = new List<string>();
            foreach (var (link, c) in cofLinks)
            {
                if (!changes.TryGetValue(link, out var want)) continue;
                bool updated = false;
                try
                {
                    if (client.AisClient.IsAvailable) updated = await client.AisClient.UpdateItemAsync(link, new LibreMetaverse.StructuredData.OSDMap { ["desc"] = want }, ct);
                    if (!updated) { var li = (await FetchItemRO(link, ct)); if (li != null) { li.Description = want; client.Inventory.RequestUpdateItem(li); updated = true; } }
                }
                catch (Exception ex) { Log("outfit", $"layer order: update of '{c.Name}' failed: {ex.GetBaseException().Message}"); }
                done.Add($"'{c.Name}' '{c.Desc}' -> '{want}'{(updated ? "" : " (FAILED)")}");
            }
            string bake = "";
            try { await client.Appearance.RequestSetAppearance(true); bake = "; bake requested"; } catch (Exception ex) { bake = "; bake request failed: " + ex.Message; }
            var msg = $"layer order fixed ({why}): {string.Join(", ", notes)}: {string.Join(", ", done)}{bake}; now {orderTxt}";
            Log("outfit", msg); return msg;
        }
        catch (Exception ex) { return "layer order check failed: " + ex.GetBaseException().Message; }
    }
}
