// Peronaut home seats beyond the upper floor (David's tour 2026-10-05): catalogued seats in routes/_seats-peronaut-home.json
// are reached over the path graph (porch, beach, GOOSE 3-step stair + Mooring deck, Burgundy pier). Per-seat rules:
//  - group: several chairs at one spot -> pick one at random
//  - special "shower": Bikini on, menu Single* > random F1/F2, touch the valve child prim to start the water, touch it again before standing
//  - special "undress": undress before sitting (clawfoot tub), dress again after standing
//  - special "toilet": legs bare + The V before sitting, random female pose, the same clothes back after standing (Toilet.cs)
using System.Globalization;
using System.Text;
using System.Text.Json;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal sealed record HomeSeatInfo(UUID Id, string Name, Vector3 Pos, string Level, string Group, string Special,
                                        List<string> MenuFixed, List<string> MenuChoice, UUID TouchChild, bool Wander, Vector3? ChangeSpot = null,
                                        (int min, int max)? StayS = null, Vector3? StandSpot = null, Vector3? Approach = null, string Mode = null,
                                        string Place = null, bool Adult = false);

    internal static List<HomeSeatInfo> ParseHomeSeats(string json)
    {
        var res = new List<HomeSeatInfo>();
        using var doc = JsonDocument.Parse(json);
        // 2026-10-09 David: the boats at the Burgundy pier live in a separate "boats" array (mode "boat": teleport-sit, Boats.cs)
        foreach (var arrName in new[] { "seats", "boats" })
        {
        if (!doc.RootElement.TryGetProperty(arrName, out var seats) || seats.ValueKind != JsonValueKind.Array) continue;
        foreach (var s in seats.EnumerateArray())
        {
            if (!s.TryGetProperty("uuid", out var u) || !UUID.TryParse(u.GetString(), out var id)) continue;
            string Str(string k) => s.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var pos = Vector3.Zero;
            if (s.TryGetProperty("pos", out var pv) && pv.ValueKind == JsonValueKind.Array && pv.GetArrayLength() >= 3)
                pos = new Vector3((float)pv[0].GetDouble(), (float)pv[1].GetDouble(), (float)pv[2].GetDouble());
            var fixedSteps = new List<string>(); var choice = new List<string>();
            if (s.TryGetProperty("menu", out var mv) && mv.ValueKind == JsonValueKind.Array)
                foreach (var step in mv.EnumerateArray())
                {
                    if (step.ValueKind == JsonValueKind.String) fixedSteps.Add(step.GetString());
                    else if (step.ValueKind == JsonValueKind.Array) { choice = step.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)).ToList(); break; }
                }
            var touch = UUID.Zero; var tc = Str("touch_child"); if (tc != null) UUID.TryParse(tc, out touch);
            bool wander = !s.TryGetProperty("wander", out var wv) || wv.ValueKind != JsonValueKind.False;
            Vector3? cs = null;
            if (s.TryGetProperty("change_spot", out var cv) && cv.ValueKind == JsonValueKind.Array && cv.GetArrayLength() >= 3)
                cs = new Vector3((float)cv[0].GetDouble(), (float)cv[1].GetDouble(), (float)cv[2].GetDouble());
            Vector3? ss = null;   // optional "stand_spot": clear floor point to step to right after standing (2026-10-08 sink)
            if (s.TryGetProperty("stand_spot", out var sp) && sp.ValueKind == JsonValueKind.Array && sp.GetArrayLength() >= 3)
                ss = new Vector3((float)sp[0].GetDouble(), (float)sp[1].GetDouble(), (float)sp[2].GetDouble());
            Vector3? ap = null;   // optional "approach": the clear floor point she walks to before sitting (2026-10-09 bed)
            if (s.TryGetProperty("approach", out var av) && av.ValueKind == JsonValueKind.Array && av.GetArrayLength() >= 3)
                ap = new Vector3((float)av[0].GetDouble(), (float)av[1].GetDouble(), (float)av[2].GetDouble());
            (int, int)? stay = null;   // optional "stay_s": [min, max] seconds for this seat (2026-10-08: toilet, sink 30-60)
            if (s.TryGetProperty("stay_s", out var sv) && sv.ValueKind == JsonValueKind.Array && sv.GetArrayLength() >= 2
                && sv[0].ValueKind == JsonValueKind.Number && sv[1].ValueKind == JsonValueKind.Number
                && sv[0].TryGetInt32(out var smin) && sv[1].TryGetInt32(out var smax) && smin > 0 && smax >= smin)
                stay = (smin, smax);
            var mode = Str("mode") ?? (arrName == "boats" ? BoatMode : null);
            if (mode == BoatMode && BoatExcluded(Str("name"))) wander = false;   // never the submarine, whatever the file says
            res.Add(new HomeSeatInfo(id, Str("name") ?? "?", pos, Str("level") ?? "", Str("group"), Str("special"), fixedSteps, choice, touch, wander, cs, stay, ss, ap, mode,
                Str("place"), s.TryGetProperty("adult", out var adv) && adv.ValueKind == JsonValueKind.True));
        }
        }
        return res;
    }

    static List<HomeSeatInfo> LoadHomeSeats()
    {
        try { return File.Exists(HomeSeatsFile) ? ParseHomeSeats(File.ReadAllText(HomeSeatsFile)) : new(); }
        catch (Exception ex) { WLog("home seats file: " + ex.Message); return new(); }
    }

    // Graph distance with a level penalty: the upper patio sits right above the beach, so a plain horizontal
    // projection would put the outdoor shower (z20.9) on the patio edge (z29). 2.5 m of slack keeps sloped paths as before.
    internal static float GDist(Vector3 q, Vector3 x) => HDist(q, x) + 3f * Math.Max(0f, Math.Abs(q.Z - x.Z) - 2.5f);

    // 2026-10-08 14:51 David: the home wander sits only on furniture in the seat list (wander: true). Unlisted
    // seat-named objects are never used, so new furniture waits until it is listed with its rules.
    internal static Dictionary<UUID, HomeSeatInfo> HomeWanderSeatInfos(IEnumerable<HomeSeatInfo> seats) =>
        seats.Where(i => i.Wander).GroupBy(i => i.Id).ToDictionary(x => x.Key, x => x.First());
    internal static bool HomeWanderSeatAllowed(UUID id, IReadOnlyDictionary<UUID, HomeSeatInfo> wanderSeats) => wanderSeats.ContainsKey(id);

    // 2026-10-08 14:51 David: how long one home sit lasts. A seat's "stay_s" [min, max] (toilet, sink: 30-60 s) wins,
    // otherwise the usual 2-4 min. The hand wash after the toilet passes its own 20-40 s (WashHands.cs).
    // 2026-11-09 David (t3194u): a bath is a proper soak, not a 2-4 min sit: 15-25 min on a wander visit, and when he sends me to the
    // bath (the wander_sit command) I stay until told otherwise (stand, a wander pause/stop) - capped at 4 h so a forgotten bath ends.
    internal const int HomeSitMinS = 120, HomeSitMaxS = 240, BathSoakMinS = 900, BathSoakMaxS = 1500, BathOnRequestS = 4 * 3600;
    internal static bool IsBathSoak(HomeSeatInfo i) => i != null && (i.Special == "undress" || string.Equals(i.Place, "tub", StringComparison.OrdinalIgnoreCase));
    internal static int HomeSitStaySeconds(HomeSeatInfo i, Random r, bool onRequest = false)
    {
        if (i?.StayS == null && IsBathSoak(i) && onRequest) return BathOnRequestS;
        var (lo, hi) = i?.StayS ?? (IsBathSoak(i) ? (BathSoakMinS, BathSoakMaxS) : (HomeSitMinS, HomeSitMaxS));
        return r.Next(lo, hi + 1);
    }

    // pure (tested): when the next pose change of a stay happens. Short stays (< 10 min): ONE change at 40-60 % (as before; none
    // under 3 min). Long stays (a bath soak): the first at 3-5 min, then every 4-7 min, while she is still seated.
    internal const int LongStayRotateS = 600;
    internal static double FirstPoseChangeAt(double stay, bool menu, Random r) =>
        !menu || stay < 180 ? double.MaxValue : stay >= LongStayRotateS ? 180 + r.NextDouble() * 120 : stay * (0.4 + r.NextDouble() * 0.2);
    internal static double NextPoseChangeAt(double elapsed, double stay, Random r) =>
        stay < LongStayRotateS ? double.MaxValue : elapsed + 240 + r.NextDouble() * 180;

    // menu for this sit: fixed steps + one random choice (shower: Single* > F1|F2)
    internal static List<string> HomeSeatMenu(HomeSeatInfo i, Random r)
    {
        if (i == null || (i.MenuFixed.Count == 0 && i.MenuChoice.Count == 0)) return null;
        var m = i.MenuFixed.ToList();
        var choice = i.Special == "toilet" ? ToiletFemaleButtons(i.MenuChoice) : i.MenuChoice; // toilet: female poses only
        if (choice.Count > 0) m.Add(choice[r.Next(choice.Count)]);
        return m;
    }

    // pure: an explicit seat-list menu path that starts in a solo submenu (Solo* / Single*): an ADULT-named seat
    // (sink, shower) may join the solo wander without a singles menu seen this session (2026-10-08 sink)
    internal static bool HomeSeatSoloMenuPath(HomeSeatInfo i) =>
        i != null && i.MenuFixed.Count > 0 && PoseIsSoloMenu(i.MenuFixed[0]) && !PoseIsCouplesNamed(i.MenuFixed[0]) && !PoseIsAdultMenu(i.MenuFixed[0]);

    // seat spot key: grouped chairs count as one spot (pick the spot, then a random free chair in it)
    internal static string HomeSeatSpot(UUID id, IReadOnlyDictionary<UUID, HomeSeatInfo> infos) =>
        infos.TryGetValue(id, out var i) && !string.IsNullOrEmpty(i.Group) ? "group:" + i.Group : id.ToString();

    // path to a seat: graph route to the nearest graph point + a final approach (SeatFinalApproach: the seat's "approach"
    // point if listed, else 1.2 m short of the seat, pushed out of any furniture footprint; 2026-10-09 she walked onto the bed)
    static (List<Vector3> pts, Vector3 pathPt, float fromPath, string err) HomeSeatRoute(Graph g, Vector3 from, Vector3 seat, Vector3? approach = null)
    {
        var (q, d) = NearestOnGraph(g, seat);
        var (pts, err) = GraphRouteTo(g, from, q);
        if (err != null) return (null, q, d, err);
        List<FurnitureBox> boxes;
        try { var f = Path.Combine(RouteDir, "_graph-Peronaut.json"); boxes = File.Exists(f) ? ParseFurnitureBoxes(File.ReadAllText(f)) : new(); } catch { boxes = new(); }
        var fin = SeatFinalApproach(q, seat, approach, boxes);
        // a point pushed out beyond the graph point replaces it (no walk up to the furniture and back)
        if (fin != null) { if (approach == null && pts.Count > 0 && HDist(fin.Value, seat) > HDist(q, seat)) pts[^1] = fin.Value; else pts.Add(fin.Value); }
        return (pts, q, d, null);
    }

    // 2026-11-03 David ("when you are walking to the couch you are getting too close to it"): the Lalou sofa's graph point was 0.4 m
    // from its footprint (y 66.6 vs end 67.0) and no step was computed (graph point within 2.2 m), so she stopped against it.
    // The last walk point must clear every footprint by SeatApproachMargin: her half depth (~0.3 m) + the walk's overshoot (~0.3 m).
    internal const float SeatApproachMargin = 0.6f, SeatPushOutMax = 1.5f;
    // pure: the last point before sitting (null = the graph point is fine). Never inside a furniture footprint + margin:
    // far from the seat: the 1.2 m point moved back toward the path until clear; near it: the graph point pushed straight
    // away from the seat (the side she arrives on) until clear, at most SeatPushOutMax.
    internal static Vector3? SeatFinalApproach(Vector3 pathPt, Vector3 seat, Vector3? approach, IEnumerable<FurnitureBox> boxes)
    {
        if (approach != null) return HDist(pathPt, approach.Value) > 0.3f ? approach : null;
        float total = HDist(pathPt, seat);
        var dir = total < 0.01f ? Vector3.UnitX : Vector3.Normalize(new Vector3(pathPt.X - seat.X, pathPt.Y - seat.Y, 0));
        if (total > 2.2f)
        {
            float z = Math.Min(pathPt.Z, seat.Z + 0.6f);
            for (float r = 1.2f; r < total - 0.3f; r += 0.1f)
            {
                var p = new Vector3(seat.X + dir.X * r, seat.Y + dir.Y * r, z);
                if (InFurnitureMargin(p, boxes, SeatApproachMargin) == null) return p;
            }
        }
        if (InFurnitureMargin(pathPt, boxes, SeatApproachMargin) == null) return null;
        for (float k = 0.1f; k <= SeatPushOutMax + 0.001f; k += 0.05f)
        {
            var p = new Vector3(pathPt.X + dir.X * k, pathPt.Y + dir.Y * k, pathPt.Z);
            if (InFurnitureMargin(p, boxes, SeatApproachMargin) == null) return p;
        }
        return null;
    }
    internal static FurnitureBox InFurnitureMargin(Vector3 p, IEnumerable<FurnitureBox> boxes, float m) =>
        boxes?.FirstOrDefault(b => p.X >= b.X0 - m && p.X <= b.X1 + m && p.Y >= b.Y0 - m && p.Y <= b.Y1 + m);

    // ---- per-seat specials --------------------------------------------------------------------------------
    static string pendingDressOutfit; // set while undressed for the tub; dressed again once she stands

    static readonly HashSet<WearableType> UndressLayerTypes = new() { WearableType.Shirt, WearableType.Pants, WearableType.Underpants, WearableType.Undershirt,
        WearableType.Jacket, WearableType.Skirt, WearableType.Socks, WearableType.Shoes, WearableType.Gloves, WearableType.Alpha };

    // 2026-10-08 18:36 (David: long delay before the legs alpha comes off): clothing attachments and every alpha / clothing
    // layer in one batch, COF links in one call, bake right away (FastLayers.UndressOrder); the topless extras after that.
    static async Task<string> UndressForSeat(CancellationToken ct)
        => await WithWardrobe("undress", async () => { var r = await UndressForSeatLocked(ct); WardrobeUndressedNow(); return r; }, ct);

    static async Task<string> UndressForSeatLocked(CancellationToken ct)
    {
        var sb = new StringBuilder(); var t0 = DateTime.Now;
        outfitChangeUntil = DateTime.Now.AddSeconds(60);
        try
        {
            var prot = OutfitProtectedIds();
            var roots = WornPrims(); await EnsureProperties(Sim, roots);
            var atts = new List<(UUID id, string nm)>();
            foreach (var r in roots)
            {
                if (IsHudAttachPoint(r.PrimData.AttachmentPoint)) continue;
                var id = AttachItemId(r); var nm = r.Properties?.Name ?? "";
                if (id == UUID.Zero || prot.Contains(id) || OutfitGroup(nm) != null || !ClothingNameRx.IsMatch(nm) || atts.Any(x => x.id == id)) continue;
                atts.Add((id, nm));
            }
            List<AppearanceManager.WearableData> cur; try { cur = client.Appearance.GetWearables().ToList(); } catch { cur = new(); }
            var layers = new List<InventoryItem>(); bool android = AndroidWorn();
            // android (Kay/CALISTA) look: its alpha hides the human ears -> alphas stay; no LaraX extras later
            foreach (var w in cur.Where(w => UndressLayerTypes.Contains(w.WearableType) && !(android && w.WearableType == WearableType.Alpha)).GroupBy(w => w.ItemID).Select(x => x.First()))
            { var it = await FetchItemRO(w.ItemID, ct); if (it != null) layers.Add(it); }
            foreach (var step in UndressOrder(atts.Count, layers.Count, 0, orphanCheck: false))
                switch (step)
                {
                    case LegStep.LayersOff: client.Appearance.RemoveFromOutfit(layers); AlphaFollowAfterRemove(layers.Select(l => l.UUID), "undress (tub)"); break;
                    case LegStep.DetachClothing: foreach (var (id, nm) in atts) { DetachItem(id, "undress (tub)"); sb.Append($"off '{nm}'; "); } break;
                    case LegStep.CofLinksOff: await CofLinksOffBatch(atts.Select(x => x.id).Concat(layers.Select(l => l.UUID)), "undress (tub)", ct); break;
                    case LegStep.RebakeNow: await RebakeNow("undress (tub)"); break;
                }
            if (layers.Count > 0) sb.Append($"layers off: {string.Join(", ", layers.Select(l => "'" + l.Name + "'"))}; bake asked at +{(DateTime.Now - t0).TotalSeconds:F1} s");
            await SimPace.Settle(1000, ct);
            // 2026-10-14 15:07: only the COF links went; the Bimbette alphas stayed worn ("wearables (no COF link)"), likely
            // racing the login outfit. Verify against the wearables actually worn and remove leftovers again (3 tries).
            for (int tryN = 1; tryN <= 3 && layers.Count > 0; tryN++)
            {
                List<UUID> worn; try { worn = client.Appearance.GetWearables().Select(w => w.ItemID).ToList(); } catch { worn = new(); }
                var left = UndressLeftovers(layers.Select(l => l.UUID), worn);
                if (left.Count == 0) { if (tryN > 1) sb.Append("; verified: layers gone"); break; }
                var li = layers.Where(l => left.Contains(l.UUID)).ToList();
                WLog($"UNDRESS verify {tryN}/3: still worn {string.Join(", ", li.Select(l => "'" + l.Name + "'"))}; removing again");
                client.Appearance.RemoveFromOutfit(li); await RebakeNow("undress verify"); await SimPace.Settle(2000, ct);
                if (tryN == 3)
                {
                    try { worn = client.Appearance.GetWearables().Select(w => w.ItemID).ToList(); } catch { }
                    var still = UndressLeftovers(li.Select(l => l.UUID), worn);
                    sb.Append(still.Count == 0 ? "; verified: layers gone" : $"; STILL WORN after 3 tries: {string.Join(", ", layers.Where(l => still.Contains(l.UUID)).Select(l => "'" + l.Name + "'"))}");
                }
            }
        }
        finally { outfitChangeUntil = DateTime.Now.AddSeconds(15); }
        var res = sb.Length == 0 ? "nothing to take off" : sb.ToString().TrimEnd(' ', ';');
        WLog("UNDRESS before the tub: " + res);
        if (AndroidWorn()) { WLog("undress: android body worn, no LaraX extras (The V)"); return res + "; android body: LaraX extras skipped"; }
        try { res += "; " + await ToplessExtrasOn(ct); } catch (Exception ex) { WLog("topless extras on failed: " + ex.GetBaseException().Message); }
        return res;
    }

    // pure (test): undress layers still worn after RemoveFromOutfit
    internal static List<UUID> UndressLeftovers(IEnumerable<UUID> removed, IEnumerable<UUID> wornNow)
    { var w = wornNow.ToHashSet(); return removed.Where(w.Contains).Distinct().ToList(); }

    // 'undress' (2026-10-07, David: The V): the same undress as before the tub, wherever she stands (never while seated)
    static async Task<string> UndressCmd()
    {
        if (client.Self.SittingOn != 0) return "refused: seated; stand first (undress on the floor, not on furniture)";
        using var cts = new CancellationTokenSource(Jitter.Of(80000));
        return await UndressForSeat(cts.Token);
    }

    // undress / dress only standing on the floor beside the tub (David 09:06): within 0.8 m of the seat's change_spot and
    // at its floor height (not up on the tub rim)
    internal static bool AtChangeSpot(Vector3 here, Vector3 spot) => HDist(here, spot) <= 0.8f && Math.Abs(here.Z - spot.Z) <= 0.5f;

    static async Task<bool> GoToChangeSpot(Vector3? spot, string why, CancellationToken ct)
    {
        if (spot == null) return true;
        for (int k = 0; k < 3; k++)
        {
            if (AtChangeSpot(client.Self.SimPosition, spot.Value)) return true;
            try { await WalkLeg(spot.Value, 0.5f, "change spot (" + why + ")", ct, precise: true); } catch (OperationCanceledException) { throw; } catch (Exception ex) { WLog("change spot walk: " + ex.GetBaseException().Message); }
            await SimPace.Settle(800, ct);
        }
        var ok = AtChangeSpot(client.Self.SimPosition, spot.Value);
        WLog($"change spot for {why}: {(ok ? "reached" : "NOT reached")} (at {V(client.Self.SimPosition)}, spot {V(spot.Value)})");
        return ok;
    }

    static Vector3? pendingDressSpot;

    static async Task DressAfterSeatIfPending()
    {
        if ((pendingToilet != null || pendingDressOutfit != null) && client.Self.SittingOn == 0)
            using (var cc = new CancellationTokenSource(Jitter.Of(30000)))   // ClearFloor.cs: not on the furniture she just left
                try { await ClearFloorForOutfitChange("re-dress after seat", null, cc.Token); } catch (Exception ex) { WLog("STEP CLEAR (re-dress after seat): " + ex.GetBaseException().Message); }
        await ToiletRestoreIfPending();
        var name = pendingDressOutfit; if (name == null || client.Self.SittingOn != 0) return;
        try { await EnsureStandingForWalk(CancellationToken.None); using var cts = new CancellationTokenSource(Jitter.Of(45000)); await GoToChangeSpot(pendingDressSpot, "dressing", cts.Token); } catch (Exception ex) { WLog("dress spot: " + ex.GetBaseException().Message); }
        pendingDressOutfit = null;
        try
        {
            var r = BikiniNameRx.IsMatch(name) ? await BikiniOn() : await WearOutfitWithHuds(name, keepColor: true);
            WLog($"DRESSED again after the tub ('{name}'): " + r.Replace("\n", " | ")[..Math.Min(400, r.Length)]);
            try { WLog("topless extras off: " + await ToplessExtrasOff()); } catch (Exception ex) { WLog("topless extras off failed: " + ex.GetBaseException().Message); }
        }
        catch (Exception ex) { WLog("dress after the tub failed: " + ex.GetBaseException().Message); pendingDressOutfit = name; }
    }

    // routes/_topless-extras.txt: attachments worn only while topless (nipple rings); "<uuid> <exact name>" per line
    internal static List<(UUID id, string name)> ParseToplessExtras(string text)
    {
        var res = new List<(UUID, string)>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var l = raw.Trim(); if (l.Length == 0 || l.StartsWith("#")) continue;
            var sp = l.IndexOf(' '); if (sp <= 0) continue;
            if (!UUID.TryParse(l[..sp], out var id) || id == UUID.Zero) continue;
            var nm = l[(sp + 1)..].Trim(); if (nm.Length == 0) continue;
            if (!res.Any(r => r.Item1 == id)) res.Add((id, nm));
        }
        return res;
    }

    static List<(UUID id, string name)> ToplessExtras()
    {
        try { var f = Path.Combine(RouteDir, "_topless-extras.txt"); return File.Exists(f) ? ParseToplessExtras(File.ReadAllText(f)) : new(); }
        catch { return new(); }
    }

    static async Task<string> ToplessExtrasOn(CancellationToken ct)
    {
        var sb = new StringBuilder();
        var worn = WornPrims().Select(AttachItemId).ToHashSet();
        var send = new List<(InventoryItem, AttachmentPoint)>();
        foreach (var (id, nm) in ToplessExtras())
        {
            if (worn.Contains(id)) { sb.Append($"'{nm}' already worn; "); continue; }
            var inv = await FetchItemRO(id, ct);
            if (inv == null || !string.Equals(inv.Name?.Trim(), nm, StringComparison.OrdinalIgnoreCase)) { sb.Append($"'{nm}' not found / name mismatch; "); continue; }
            send.Add((inv, AttachmentPoint.Default)); // ADD, never replace
        }
        if (send.Count > 0)
        {   // verified: a re-attach right after a detach can be dropped by the sim (WearOps.AttachVerified re-sends once)
            var got = await AttachVerified(send, ct);
            foreach (var (inv, _) in send) sb.Append($"on '{inv.Name}' ({got[inv.UUID]}); ");
        }
        var r = sb.Length == 0 ? "no topless extras configured" : sb.ToString().TrimEnd(' ', ';');
        WLog("TOPLESS extras: " + r);
        return r;
    }

    static async Task<string> ToplessExtrasOff()
    {
        var sb = new StringBuilder();
        foreach (var (id, nm) in ToplessExtras())
            sb.Append($"'{nm}': {await DetachItemAsync(id, "dressed again (topless extras off)")}; "); // detach also removes the COF link
        return sb.Length == 0 ? "none configured" : sb.ToString().TrimEnd(' ', ';');
    }

    static bool TouchChildPrim(UUID child, string why)
    {
        var p = Sim?.ObjectsPrimitives.Values.FirstOrDefault(x => x != null && x.ID == child);
        if (p == null) { WLog($"{why}: prim {child} not in view"); return false; }
        client.Self.Touch(p.LocalID); WLog($"{why}: touched {child} (local {p.LocalID})");
        return true;
    }

    // ---- planner check (no walking): which catalogued seats the graph planner can reach ----------------------
    static async Task<string> HomeSeatsCheck(Graph g)
    {
        var sb = new StringBuilder(); int ok = 0, bad = 0;
        var sim = Sim; var me = client.Self.SimPosition;
        var starts = new List<(string name, Vector3 p)> { ("here", me) };
        foreach (var pl in new[] { "front", "beach" }) if (g.Places.TryGetValue(pl, out var pn)) starts.Add((pl, g.N[pn.node]));
        foreach (var i in LoadHomeSeats().Where(i => i.Wander))
        {
            var prim = sim.ObjectsPrimitives.Values.FirstOrDefault(x => x != null && x.ID == i.Id);
            var pos = prim?.Position ?? i.Pos;
            var (q, d) = NearestOnGraph(g, pos);
            var why = new List<string>();
            if (prim == null) why.Add("not in view right now (catalogued position used)");
            if (d > 6f) why.Add($"{d:F1} m from the path graph");
            string routeNote = "";
            foreach (var (sn, sp) in starts)
            {
                var (pts, _, _, err) = HomeSeatRoute(g, sp, pos);
                if (err != null) { why.Add($"no route from {sn}: {err}"); continue; }
                var poly = new Poly(pts);
                var bnd = await CheckBounds(poly, new RouteOpts { Label = "seat check", Idle = true });
                if (bnd != null) why.Add($"from {sn}: {bnd}");
                else if (sn == "front") routeNote = $"{poly.Len:F0} m from front";
            }
            bool reach = d <= 6f && !why.Any(w => w.StartsWith("no route") || w.StartsWith("from "));
            if (reach) ok++; else bad++;
            sb.AppendLine($"{(reach ? "OK  " : "FAIL")} '{i.Name}' {i.Id} {P3(pos)} [{i.Level}{(i.Group != null ? ", group " + i.Group : "")}{(i.Special != null ? ", " + i.Special : "")}] graph {d:F1} m {routeNote}{(why.Count > 0 ? " — " + string.Join("; ", why) : "")}");
        }
        return $"home seat planner check: {ok} reachable, {bad} not\n" + sb.ToString().TrimEnd();
    }

    // ---- offline selftest over the repo's graph + seat catalogue ------------------------------------------
    static string FindRoutesDirForTest()
    {
        var env = Environment.GetEnvironmentVariable("GT_TEST_ROUTE_DIR");
        if (!string.IsNullOrEmpty(env) && File.Exists(Path.Combine(env, "_graph-Peronaut.json"))) return env;
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
            {
                foreach (var cand in new[] { Path.Combine(d.FullName, "textclient", "routes"), Path.Combine(d.FullName, "routes") })
                    if (File.Exists(Path.Combine(cand, "_graph-Peronaut.json")) && File.Exists(Path.Combine(cand, "_seats-peronaut-home.json"))) return cand;
            }
        return RouteDir;
    }

    internal static string HomeSeatsSelfTest()
    {
        var sb = new StringBuilder(); int pass = 0, fail = 0;
        void C(bool ok, string w) { if (ok) pass++; else fail++; sb.AppendLine($"{(ok ? "PASS" : "FAIL")} {w}"); }
        var dir = FindRoutesDirForTest();
        var g = LoadGraphFile(Path.Combine(dir, "_graph-Peronaut.json"));
        var seats = ParseHomeSeats(File.ReadAllText(Path.Combine(dir, "_seats-peronaut-home.json")));
        C(g != null && seats.Count > 0, $"graph + seats loaded from {dir}");
        var infos = seats.ToDictionary(s => s.Id);
        UUID U(string s) => UUID.Parse(s);
        var front = g.N[g.Places["front"].node]; var beach = g.N[g.Places["beach"].node];
        var boatSpot = ParseBoatSpot(File.ReadAllText(Path.Combine(dir, "_seats-peronaut-home.json")));
        foreach (var s in seats.Where(s => s.Wander))
        {
            if (IsBoat(s))
            {   // boats are reached at the pier spot (Boats.cs), not over the graph
                var (bq, bd) = boatSpot == null ? (Vector3.Zero, 999f) : NearestOnGraph(g, boatSpot.Pos);
                C(boatSpot != null && bd <= 1.5f && GraphRouteTo(g, beach, boatSpot.Pos).err == null && !BoatExcluded(s.Name),
                  $"boat '{s.Name}' {s.Id.ToString()[..8]}: pier spot on the graph ({bd:F1} m) and reachable from the beach");
                continue;
            }
            var (q, d) = NearestOnGraph(g, s.Pos);
            bool level = Math.Abs(q.Z - s.Pos.Z) < 2.6f;
            var r1 = HomeSeatRoute(g, front, s.Pos); var r2 = HomeSeatRoute(g, beach, s.Pos);
            C(d <= 6f && level && r1.err == null && r2.err == null, $"'{s.Name}' {s.Id.ToString()[..8]} reachable from front + beach (graph {d:F1} m, path z {q.Z:F1} vs seat {s.Pos.Z:F1})");
        }
        // new tour seats are there, with their spot groups and specials
        string[] tour = { "e386ff1e-825c-14ec-715d-3dfc2df5e54b", "c78d42b6-c75c-df84-aa8c-8f78cbd2cb6c", "1f6e8ba6-3ea2-02c3-6e3b-2618f4c1b6aa", "81f12788-a433-0222-8c30-9eeae62cf80e",
                          "889748ee-b571-128e-7868-64aafad8f7ab", "4f86d9a9-97de-3e9e-d1c4-d6ba9a843f1d", "a3f619bd-52c2-0e1f-e8c3-7f95375f2ae9", "e352f3a5-1c88-1747-b5fb-b9bc703eb2db",
                          "9970956b-d6dc-8328-224a-6f527268eb3f", "6ddb08d2-f9bd-4118-d602-af6f0386bd28", "753e6d7c-5cc0-5ab2-d015-f80b6ef5abf6", "90a518f7-e954-b6f1-3d4f-eb0c7ed1449f" };
        // 2026-10-08 (#109): David swapped the two mooring-deck poolside chairs (tour[7], tour[8]) for a hot tub
        C(tour.Where((t, k) => k is not (7 or 8)).All(t => infos.TryGetValue(U(t), out var i) && i.Wander)
          && new[] { 7, 8 }.All(k => infos.TryGetValue(U(tour[k]), out var i) && !i.Wander), "10 tour seats in the wander, the 2 removed deck chairs out");
        C(HomeSeatSpot(U(tour[0]), infos) == HomeSeatSpot(U(tour[1]), infos) && HomeSeatSpot(U(tour[3]), infos) == HomeSeatSpot(U(tour[4]), infos)
          && HomeSeatSpot(U(tour[7]), infos) == HomeSeatSpot(U(tour[8]), infos), "porch rockers / Nerenzo chairs / deck poolside chairs are one random-pick spot each");
        C(new[] { 9, 10, 11 }.Select(k => HomeSeatSpot(U(tour[k]), infos)).Distinct().Count() == 3, "the 3 pier benches are separate spots");
        var sh = infos[U(tour[5])];
        C(sh.Special == "shower" && sh.TouchChild == U("fd4c7e59-f20c-c393-1d40-54a4c1f08ecd"), "shower: special + valve child prim");
        var picks = Enumerable.Range(0, 40).Select(k => HomeSeatMenu(sh, new Random(k))).ToList();
        C(picks.All(m => m.Count == 2 && m[0] == "Single*" && (m[1] == "F1" || m[1] == "F2")) && picks.Select(m => m[1]).Distinct().Count() == 2, "shower menu: Single* then a random F1/F2");
        C(infos.TryGetValue(U("53f8929b-0abc-6e12-fac9-f9d6f9bfe6bc"), out var tub) && tub.Special == "undress", "clawfoot tub: undress before, dress after");
        var tx = ParseToplessExtras("# c\n\nf2a379d0-2952-3cc5-9b88-ca554cbfdec2 [BB] Nipple Rings - X (Orig.)\nbad line\n00000000-0000-0000-0000-000000000000 zero\nf2a379d0-2952-3cc5-9b88-ca554cbfdec2 dup\n");
        C(tx.Count == 1 && tx[0].name == "[BB] Nipple Rings - X (Orig.)", "topless extras: uuid + name with spaces, comments/bad/zero/dup skipped");
        var txf = Path.Combine(dir, "_topless-extras.txt");
        C(File.Exists(txf) && ParseToplessExtras(File.ReadAllText(txf)).Any(e => e.name.Contains("Nipple Rings")), "topless extras data file lists the nipple rings");
        var txl = File.Exists(txf) ? ParseToplessExtras(File.ReadAllText(txf)) : new();
        C(txl.Any(e => e.id == new UUID("3034de7b-4f25-3d3a-980c-8a00134f240d") && e.name.Contains("The V") && e.name.Contains("LaraX"))
          && txl.Any(e => e.id == new UUID("8b537b4b-009a-395d-95d7-70945f1b4a6b") && e.name.Contains("Play HUD")), "undress extras: The V (LaraX sculpted) + its Play HUD");
        C(tub?.ChangeSpot is Vector3 cs && HDist(cs, tub.Pos) is > 1f and < 2.5f && NearestOnGraph(g, cs).Item2 < 0.5f && cs.Z <= tub.Pos.Z + 0.5f, "tub change spot: beside the tub, on the floor path");
        C(tub?.ChangeSpot != null && AtChangeSpot(tub.ChangeSpot.Value + new Vector3(0.3f, 0, 0.2f), tub.ChangeSpot.Value) && !AtChangeSpot(tub.ChangeSpot.Value + new Vector3(0, 0, 0.9f), tub.ChangeSpot.Value)
          && !AtChangeSpot(tub.Pos, tub.ChangeSpot.Value), "change spot check: beside on the floor yes, up on the tub no");
        // 2026-10-08 toilet: female menu, change spot = graph node behind side-room-2 (the living-room side is walled off)
        C(infos.TryGetValue(U("48b303e0-8dcc-58e2-39bf-23e9f9f895b9"), out var wc) && wc.Special == "toilet" && wc.Wander && wc.MenuChoice.Count == 3
          && ToiletFemaleButtons(wc.MenuChoice).Count == 3 && wc.ChangeSpot is Vector3 ws && HDist(ws, g.N[g.Places["toilet"].node]) < 0.2f
          && NearestOnGraph(g, wc.Pos).Item2 < 1.5f && GraphRoute(g, front, g.Places["toilet"].node).Item1?.Any(p => HDist(p, g.N[g.Places["east-door-room"].node]) < 0.3f) == true,
          "toilet: female menu, change spot on the graph, reached through side-room-2");
        C(seats.Any(s => s.Id.ToString().StartsWith("fee00d83") && !s.Wander), "Nerenzo parasol is not a seat");
        C(!seats.Any(s => HDist(s.Pos, new Vector3(217f, 24f, 21f)) < 1.5f && s.Pos.Z < 23f), "multi-seat boat under the pier is not catalogued");
        // level-aware projection: the shower is under the patio edge but must land on the beach
        var (qs, _) = NearestOnGraph(g, sh.Pos);
        C(qs.Z < 23f, $"shower projects onto the beach (z {qs.Z:F1}), not the patio above");
        // nav links: GOOSE 3-step stair beach<->deck, Burgundy pier path south
        int N(string p) => g.Places[p].node;
        bool Edge(string a, string b) => g.E.Any(e => (e.a == N(a) && e.b == N(b)) || (e.a == N(b) && e.b == N(a)));
        // 2026-10-09 stair centre-line fix: rowboat -> straight run-up node(s) on the stair centre line (y = deck-stair's y) -> stair foot
        bool RunUp() { var np = GraphNodePath(g.E, N("rowboat"), N("deck-stair")); return np != null && np.Count <= 3 && np.Skip(1).SkipLast(1).All(k => Math.Abs(g.N[k].Y - g.N[N("deck-stair")].Y) < 0.05f); }
        C(Edge("deck-stair", "deck-top") && RunUp() && Edge("deck-top", "mooring-deck"), "graph: beach (rowboat) <-> GOOSE 3-step stair <-> Mooring deck");
        // 2026-10-07 pier fix: pier -> pier-south / pier-end run along the long axis via ramp/axis nodes (no direct edges)
        bool PierPath(string a, string b) { var np = GraphNodePath(g.E, N(a), N(b)); return np != null && np.Skip(1).SkipLast(1).All(k => Math.Abs(g.N[k].X - 216.3f) < 0.2f); }
        C(Edge("pier-start", "pier") && PierPath("pier", "pier-south") && PierPath("pier", "pier-end"), "graph: Burgundy pier path south from the beach (along the axis)");
        var (pp, perr) = GraphRoute(g, g.N[N("porch")], N("pier-end"));
        C(perr == null && pp.Any(p => HDist(p, g.N[N("front-steps")]) < 0.5f) && pp.Any(p => HDist(p, g.N[N("beach-east")]) < 0.5f), "porch -> pier end goes via the front steps, east stairs and beach");
        // her own position on the beach under the patio starts on the beach graph, not on the patio
        var (bp, berr) = GraphRoute(g, new Vector3(223.3f, 54.6f, 21.5f), N("mooring-deck"));
        C(berr == null && bp.All(p => p.Z < 24f), "from the beach under the patio: route stays on the lower level");
        // 2026-10-06: Mirage bed / east-deck only through side-room doorways (no wall-cutting 8-12 / 7-11)
        var places = g.Places.ToDictionary(kv => kv.Key, kv => kv.Value.node, StringComparer.OrdinalIgnoreCase);
        var (doorOk, doorDetail) = PeronautDoorwayGraphOk(places, g.E);
        C(doorOk, "doorway routing: " + doorDetail);
        var (frBed, frErr) = GraphRoute(g, g.N[N("front")], N("bed"));
        C(frErr == null && frBed.Any(p => Math.Abs(p.Y - 75.35f) < 0.6f && p.X > 221f && p.X < 227f),
          "front->bed passes side-room-1 doorway band (y~75.35 door-cell centre, x~222-226)");
        var (bedEast, beErr) = GraphRoute(g, g.N[N("bed")], N("east-deck"));
        C(beErr == null && bedEast.Any(p => Math.Abs(p.Y - 75.35f) < 0.6f && p.X < 223.5f)
          && bedEast.Any(p => Math.Abs(p.Y - 75.35f) < 0.6f && p.X > 233f),
          "bed->east-deck passes west then east side-room doorway bands");
        return $"home seats selftest: {pass} PASS, {fail} FAIL\n" + sb.ToString().TrimEnd();
    }
}
