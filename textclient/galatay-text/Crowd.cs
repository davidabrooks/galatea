// Crowd.cs (2026-10-05 18:20 PT, David: "see large groups" at Warehouse 21).
// - Interest list: SL's default interest list only streams what is in the camera frustum, so a headless client in a crowd
//   got the avatars but almost none of their attachment prims (Warehouse 21: 8 of 52 avatars after 6 min). The old
//   Set360() ran at SimChanged, before the new region's caps existed, so the 360 POST silently went nowhere after a
//   teleport. Now: per region, wait for the InterestList cap, POST 360, verify, log [interest], retry; 'interest' shows it.
// - Coarse locations: 'avatars' also counts avatars the sim reports on the map but has not streamed yet, so she never says
//   "no avatars" at a busy spot just after arriving (the Sunday-night public-spot reports). Neighbor regions' map
//   entries get their names requested on arrival too (2026-10-06: the first 'avatars' after someone appeared across a
//   border listed a bare UUID, because names were only looked up when the list was printed).
// - 'crowd': per avatar, attachments the sim lists (AvatarAppearance) vs attachment roots actually received.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using LibreMetaverse;
using LibreMetaverse.Messages.Linden;
using LibreMetaverse.StructuredData;

namespace GalatayText;

public static partial class Program
{
    // ---- interest list ----------------------------------------------------------------------------------------------
    static readonly ConcurrentDictionary<ulong, (string region, bool ok, string how, DateTime t)> interestState = new();
    static int interestGen;

    // pure: retry delays for the per-region 360 POST (cap not there yet / POST failed). Total ~60 s, then give up.
    internal static IReadOnlyList<int> InterestRetryDelaysMs() => new[] { 500, 1000, 2000, 3000, 5000, 8000, 10000, 15000, 15000 };

    static async Task Ensure360ForCurrentRegion(string why)
    {
        int gen = Interlocked.Increment(ref interestGen);
        var sim = client.Network.CurrentSim; if (sim == null) return;
        string last = "no InterestList cap yet";
        foreach (var d in InterestRetryDelaysMs())
        {
            if (gen != interestGen || client.Network.CurrentSim != sim) return;   // a newer region change took over
            if (sim.Caps?.CapabilityURI("InterestList") != null)
            {
                bool ok = false;
                try { ok = await client.InterestList.SetModeOnSimAsync(sim, InterestListMode.Panoramic360); last = ok ? "POST 360 ok" : "POST 360 failed"; }
                catch (Exception ex) { last = "POST 360 error: " + ex.GetBaseException().Message; }
                if (ok)
                {
                    interestState[sim.Handle] = (sim.Name, true, last, DateTime.Now);
                    Log("interest", $"360 on {sim.Name} ({why}): ok");
                    return;
                }
            }
            await Task.Delay(Jitter.Of(d));
        }
        interestState[sim.Handle] = (sim.Name, false, last, DateTime.Now);
        Log("interest", $"360 on {sim.Name} ({why}): FAILED after retries ({last}); objects behind the camera may not stream");
    }

    static async Task<string> InterestCmd(string[] a)
    {
        var sub = a.Length > 0 ? a[0].ToLowerInvariant() : "status";
        var sim = client.Network.CurrentSim;
        if (sub == "360" || sub == "default")
        {
            if (sim == null) return "not connected";
            var mode = sub == "360" ? InterestListMode.Panoramic360 : InterestListMode.Default;
            bool ok = await client.InterestList.SetModeOnSimAsync(sim, mode);
            if (sub == "360") interestState[sim.Handle] = (sim.Name, ok, ok ? "POST 360 ok (manual)" : "POST 360 failed (manual)", DateTime.Now);
            return $"interest list {sub} on {sim.Name}: {(ok ? "ok" : "FAILED")}";
        }
        var sb = new StringBuilder();
        sb.AppendLine($"client mode: {client.InterestList.CurrentMode}; current region {sim?.Name ?? "-"} cap {(sim?.Caps?.CapabilityURI("InterestList") != null ? "present" : "missing")}");
        foreach (var kv in interestState.Values.OrderByDescending(v => v.t))
            sb.AppendLine($"  {kv.region}: {(kv.ok ? "360 ok" : "NOT 360")} ({kv.how}) at {kv.t:HH:mm:ss} PT");
        return sb.ToString().TrimEnd();
    }

    static string FarCmd(string[] a)
    {
        var mv = client.Self.Movement;
        if (a.Length > 0 && float.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f >= 16 && f <= 512)
        { mv.Camera.Far = f; mv.SendUpdate(true); Log("camera", $"draw distance set to {f:F0} m"); }
        return $"draw distance (Far) {mv.Camera.Far:F0} m";
    }

    static string ThrottleCmd(string[] a)
    {
        var t = client.Throttle;
        if (a.Length >= 2 && a[0].Equals("task", StringComparison.OrdinalIgnoreCase) && F(a[1], out var kbps) && kbps >= 100 && kbps <= 1338)
        { t.Task = kbps * 1000f; t.Set(); Log("throttle", $"task -> {t.Task / 1000:F0} kbps (sent AgentThrottle)"); }
        else if (a.Length > 0) return "usage: throttle [task <100-1338 kbps>]";
        return $"throttle kbps: task {t.Task / 1000:F0}, land {t.Land / 1000:F0}, texture {t.Texture / 1000:F0}, asset {t.Asset / 1000:F0}, resend {t.Resend / 1000:F0}, total {t.Total / 1000:F0}";
    }

    // ---- coarse locations (the region map's avatar list) --------------------------------------------------------------
    static volatile IReadOnlyDictionary<UUID, Vector3> coarseNow = new Dictionary<UUID, Vector3>();
    static Simulator coarseSim;
    static void HookCoarse()
    {
        client.Grid.CoarseLocationUpdate += (s, e) =>
        {
            if (e.Simulator != client.Network.CurrentSim) return;
            coarseSim = e.Simulator; coarseNow = e.Positions;
            // names for map-only avatars (UUIDNameReply -> Remember), so `avatars` doesn't list bare UUIDs
            RequestCoarseNames(e.NewEntries);
        };
        // the new region's first map update can land before SimChanged fires: keep it rather than wiping it
        client.Network.SimChanged += (s, e) => { rawChildren.Clear(); if (coarseSim != client.Network.CurrentSim) coarseNow = new Dictionary<UUID, Vector3>(); };
    }

    // names for map-only avatars, current region and neighbors alike (UUIDNameReply -> Remember)
    static void RequestCoarseNames(IEnumerable<UUID> newEntries)
    {
        var unknown = CoarseNamesToRequest(newEntries, client.Self.AgentID, id => NameOf(id) != id.ToString());
        if (unknown.Count > 0) try { client.Avatars.RequestAvatarNames(unknown); } catch { }
    }
    // pure: which new map entries need a name lookup (not me, not zero, not known yet, each once, at most 40 per update)
    internal static List<UUID> CoarseNamesToRequest(IEnumerable<UUID> newEntries, UUID me, Func<UUID, bool> known) =>
        newEntries.Where(id => id != me && id != UUID.Zero && !known(id)).Distinct().Take(40).ToList();

    static bool CoarseReceived => client.Network.CurrentSim != null && coarseSim == client.Network.CurrentSim;

    // pure: the `avatars` line when nobody is streamed. Right after a teleport the region map's avatar list has not
    // arrived yet; "none on the region map" then was a false negative (Sunday 2026-10-04: "no avatars at public spots").
    internal static string NoAvatarsLine(bool coarseReceived, bool coarseOthers) =>
        coarseOthers ? "(no avatars streamed to me yet)"
        : coarseReceived ? "(no avatars in view, none on the region map)"
        : "(no avatars streamed yet, and the region map's avatar list hasn't arrived yet: ask again in a few seconds)";

    // pure: avatars on the coarse map that are not streamed as objects yet (and not me), nearest first.
    // Coarse Z is 4 m steps capped at 1020 (Z byte 255 = "above 1020 m"): compare horizontally when either Z is unknown.
    internal static List<(UUID id, float dist)> CoarseOnly(IReadOnlyDictionary<UUID, Vector3> coarse, ISet<UUID> streamed, UUID me, Vector3 myPos)
    {
        var list = new List<(UUID, float)>();
        foreach (var (id, p) in coarse)
        {
            if (id == me || streamed.Contains(id)) continue;
            bool zUnknown = p.Z >= 1020f || myPos.Z >= 1020f;
            var d = zUnknown ? Vector2.Distance(new Vector2(p.X, p.Y), new Vector2(myPos.X, myPos.Y)) : Vector3.Distance(p, myPos);
            list.Add((id, d));
        }
        return list.OrderBy(x => x.Item2).ToList();
    }

    static string CoarseOnlyLines(int max = 12)
    {
        var sim = client.Network.CurrentSim;
        if (sim == null) return "";
        var streamed = TrackedAvatars().Select(x => x.id).ToHashSet();
        foreach (var (ns, _) in ViewSims())
            foreach (var a in ns.ObjectsAvatars.Values)
                if (a != null) streamed.Add(a.ID);
        var sb = new StringBuilder();
        // neighbor regions' maps (Neighbors.cs): avatars across a border not streamed to her, in this region's frame
        var nbCoarse = new Dictionary<UUID, Vector3>(); var nbRegion = new Dictionary<UUID, string>();
        foreach (var (ns, off) in ViewSims().Skip(1))
            if (SimGeo.Adjacent(sim.Handle, ns.Handle) && coarseBy.TryGetValue(ns.Handle, out var cm))   // not regions a teleport left behind (128 km away)
                foreach (var (id, p) in cm) if (!nbCoarse.ContainsKey(id)) { nbCoarse[id] = p.Z >= 1020f ? new Vector3(p.X + off.X, p.Y + off.Y, p.Z) : p + off; nbRegion[id] = ns.Name; }
        var nbOnly = CoarseOnly(nbCoarse, streamed, client.Self.AgentID, client.Self.SimPosition).Where(x => !coarseNow.ContainsKey(x.id)).ToList();
        if (nbOnly.Count > 0)
        {
            List<UUID> unknown; lock (nameToId) unknown = nbOnly.Select(x => x.id).Where(i => !idToName.ContainsKey(i)).Take(40).ToList();
            if (unknown.Count > 0) try { client.Avatars.RequestAvatarNames(unknown); } catch { }
        }
        if (coarseSim != sim) return NbCoarseLines(nbOnly, nbRegion, max);
        var only = CoarseOnly(coarseNow, streamed, client.Self.AgentID, client.Self.SimPosition);
        if (only.Count == 0) return NbCoarseLines(nbOnly, nbRegion, max);
        sb.AppendLine($"+ {only.Count} more avatar(s) in the region on the map (coarse position only; not streamed to me yet, or beyond draw distance):");
        foreach (var (id, d) in only.Take(max)) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  ~{0,5:F0}m  {1}  {2}", d, id, NameOf(id)));
        if (only.Count > max) sb.AppendLine($"  ... and {only.Count - max} more");
        return sb.ToString() + NbCoarseLines(nbOnly, nbRegion, max);
    }

    static string NbCoarseLines(List<(UUID id, float dist)> nbOnly, Dictionary<UUID, string> nbRegion, int max)
    {
        if (nbOnly.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine($"+ {nbOnly.Count} avatar(s) in neighbor regions on their maps (coarse position only, not streamed to me):");
        foreach (var (id, d) in nbOnly.Take(max)) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  ~{0,5:F0}m  {1}  {2}  [{3}]", d, id, NameOf(id), nbRegion.GetValueOrDefault(id, "?")));
        if (nbOnly.Count > max) sb.AppendLine($"  ... and {nbOnly.Count - max} more");
        return sb.ToString();
    }

    // ---- crowd completeness ----------------------------------------------------------------------------------------------
    // pure: attachments other viewers will receive, from the AvatarAppearance list (attach point bytes; the 0x80 "add"
    // bit masked off). HUD points 31-38 are never sent to anyone else, so counting them would leave a HUD wearer
    // "partial" forever.
    internal static int ExpectedAttachments(IEnumerable<byte> points) => points.Count(p => (p & 0x7F) is < 31 or > 38);
    static int ExpectedOf(Avatar a) { lock (a) return a.Attachments == null ? 0 : ExpectedAttachments(a.Attachments.Select(x => x.AttachmentPoint)); }
    // pure: an avatar's attachment state from the sim's own list (expected) and the roots we hold (have).
    internal static string AttachState(int expected, int have) =>
        have == 0 ? (expected == 0 ? "unknown" : "bare") : expected > 0 && have < expected ? "partial" : "complete";

    static Dictionary<uint, int> AttachRootsByAvatar(Simulator sim)
    {
        var avIds = sim.ObjectsAvatars.Values.Where(a => a != null).Select(a => a.LocalID).ToHashSet();
        var d = new Dictionary<uint, int>();
        foreach (var p in sim.ObjectsPrimitives.Values)
            if (p != null && avIds.Contains(p.ParentID)) d[p.ParentID] = d.GetValueOrDefault(p.ParentID) + 1;
        return d;
    }

    static string CrowdCmd(string[] a)
    {
        float r = 40; if (a.Length > 0 && !F(a[0], out r)) return "usage: crowd [radius]";
        var sim = Sim; var me = client.Self.SimPosition;
        var roots = AttachRootsByAvatar(sim);
        var tracked = TrackedAvatars(r).Where(t => t.av != null).ToList();
        var near = tracked.Where(t => t.sim == sim).ToList();
        var nb = tracked.Where(t => t.sim != sim).ToList();
        var sb = new StringBuilder(); var counts = new Dictionary<string, int>();
        foreach (var (id, av, nsim, pos, d) in near)
        {
            int exp = ExpectedOf(av);
            int have = roots.GetValueOrDefault(av.LocalID);
            int raw = rawChildren.TryGetValue(av.LocalID, out var rk) ? rk.Count : 0;
            var st = AttachState(exp, have); counts[st] = counts.GetValueOrDefault(st) + 1;
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,6:F1}m  {1,-28} attachments {2,3}/{3,-3} {4}{5}", d, av.Name, have, exp, st, raw != have ? $" (raw updates seen: {raw})" : ""));
        }
        // neighbor regions (Neighbors.cs): avatars across the border, attachment roots counted in their own region
        var nbRoots = new Dictionary<Simulator, Dictionary<uint, int>>();
        foreach (var (id, av, nsim, pos, d) in nb)
        {
            if (!nbRoots.TryGetValue(nsim, out var rr)) nbRoots[nsim] = rr = AttachRootsByAvatar(nsim);
            int exp = ExpectedOf(av), have = rr.GetValueOrDefault(av.LocalID);
            var st = AttachState(exp, have); counts[st] = counts.GetValueOrDefault(st) + 1;
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,6:F1}m  {1,-28} attachments {2,3}/{3,-3} {4}{5}", d, av.Name, have, exp, st, RegionTag(nsim)));
        }
        var head = $"crowd within {r:F0} m: {near.Count} avatar(s) streamed{(nb.Count > 0 ? $" + {nb.Count} in neighbor regions" : "")} ({sim.ObjectsAvatars.Count} in region objects, {coarseNow.Count} on the map); " +
                   string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Value} {k.Key}")) +
                   $"; objects={sim.ObjectsPrimitives.Count}; interest={(interestState.TryGetValue(sim.Handle, out var s) && s.ok ? "360" : "NOT 360")}";
        return head + "\n" + ObjectCacheStatus() + "\n" + sb.ToString().TrimEnd();
    }

    internal static string CrowdSelfTest()
    {
        var sb = new StringBuilder(); int pass = 0, fail = 0;
        void C(bool ok, string w) { if (ok) pass++; else fail++; sb.AppendLine($"{(ok ? "PASS" : "FAIL")} {w}"); }
        var me = UUID.Random(); var a = UUID.Random(); var b = UUID.Random(); var c = UUID.Random();
        var coarse = new Dictionary<UUID, Vector3> { [me] = new(10, 10, 20), [a] = new(12, 10, 20), [b] = new(50, 10, 20), [c] = new(11, 10, 1020) };
        var only = CoarseOnly(coarse, new HashSet<UUID> { a }, me, new Vector3(10, 10, 2004));
        C(only.Count == 2 && !only.Any(x => x.id == me || x.id == a), "coarse-only skips me and streamed avatars");
        C(only[0].id == c && Math.Abs(only[0].dist - 1f) < 0.01f, "Z 1020 (skybox, unknown height) compares horizontally");
        var o2 = CoarseOnly(new Dictionary<UUID, Vector3> { [a] = new(40, 10, 20), [b] = new(12, 10, 20) }, new HashSet<UUID>(), me, new Vector3(10, 10, 20));
        C(o2[0].id == b && o2[1].id == a, "nearest first");
        C(AttachState(0, 0) == "unknown" && AttachState(12, 0) == "bare" && AttachState(12, 5) == "partial" && AttachState(12, 12) == "complete" && AttachState(0, 3) == "complete",
          "attachment state: unknown / bare / partial / complete");
        var dl = InterestRetryDelaysMs();
        C(dl.Count >= 5 && dl.Sum() >= 30000 && dl.Sum() <= 90000 && dl.Zip(dl.Skip(1)).All(p => p.Second >= p.First), "360 retry: growing delays, 30-90 s total");
        C(LookAttachWaitDone(Enumerable.Repeat(2, 10).ToArray(), 52, 5000, 500, 25000) == "stalled" && LookAttachWaitDone(new[] { 2, 8, 20 }, 52, 1500, 500, 25000) == null
          && LookAttachWaitDone(new[] { 52 }, 52, 500, 500, 25000) == "complete" && LookAttachWaitDone(new[] { 5, 9 }, 52, 25000, 500, 25000) == "timeout",
          "look attachment wait: complete / stalled (no progress 4 s) / timeout / keep waiting while it grows");
        C(ExpectedAttachments(new byte[] { 2, 5, 31, 38, 39, 0x80 | 2, 0x80 | 33, 40 }) == 5, "expected attachments: HUD points 31-38 (and 0x80|HUD) not counted");
        C(LookAttachWaitDone(new[] { 30, 31, 31, 31, 31, 31, 31, 31, 31, 31 }, 50, 5000, 500, 30000, 8000) == null
          && LookAttachWaitDone(Enumerable.Repeat(31, 18).ToArray(), 50, 9000, 500, 30000, 8000) == "stalled",
          "look wait: an 8 s stall window keeps waiting at 4.5 s without progress, stops after 8.5 s");
        var bid = new UUID("0123abcd-0000-0000-0000-000000000001");
        C(BakeCachePath("/c", bid) == "/c/01/0123abcd-0000-0000-0000-000000000001.j2c" && BakeCachePath("/c", UUID.Zero) == null && BakeCachePath("", bid) == null,
          "bake cache path: keyed by bake texture id, sharded, none for a zero id or no cache dir");
        C(ObjectCacheSelfTest(out var ocWhy), "object disk cache: file and block round trip " + ocWhy);
        C(LookStallMs(2, 61, 10000) == 3000 && LookStallMs(3, 61, 10000) == 3000 && LookStallMs(4, 61, 10000) == 10000
          && LookStallMs(2, 10, 10000) == 3000 && LookStallMs(3, 10, 10000) == 10000 && LookStallMs(0, 0, 2000) == 2000,
          "look wait: 3 s stall window once only a few stragglers remain (max(2, 5%)), full window otherwise");
        var bn = BakesNeeded(new[] { new UUID("9742065b-19b5-297c-858a-29711d539043"), UUID.Random(), new UUID("5a9f4a74-30f2-821c-b88d-70499d3e7183") });
        C(bn.SetEquals(new[] { "head", "upper", "lower", "eyes", "aux1" }) && BakesNeeded(Array.Empty<UUID>()).Count == 4,
          "bakes needed: system body channels + channels the avatar's attachments show");
        {
            var prim1 = new OSDMap { ["id"] = OSD.FromUUID(UUID.Random()), ["scale"] = OSD.FromVector3(new Vector3(1, 2, 3)), ["phantom"] = false, ["name"] = "a" };
            var prim2 = new OSDMap { ["id"] = OSD.FromUUID(UUID.Random()), ["textures"] = new OSDArray { OSD.FromInteger(0), OSD.FromReal(1.5) }, ["n"] = 0 };
            var rest = new OSDMap { ["region"] = "R", ["radius"] = 32.0, ["avatars"] = new OSDArray { new OSDMap { ["name"] = "x", ["local_id"] = 7 } }, ["materials"] = new OSDMap() };
            var full = new OSDMap(); full["prims"] = new OSDArray { prim1, prim2 }; foreach (KeyValuePair<string, OSD> kv in rest) full[kv.Key] = kv.Value;
            var ms = new MemoryStream();
            WriteJsonPrimsThenRest(ms, st => { st.Write(System.Text.Encoding.UTF8.GetBytes(OSDParser.SerializeJsonString(prim1))); st.WriteByte((byte)','); st.Write(System.Text.Encoding.UTF8.GetBytes(OSDParser.SerializeJsonString(prim2))); }, rest);
            var streamed = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
            var whole = System.Text.Json.Nodes.JsonNode.Parse(OSDParser.SerializeJsonString(full));
            C(System.Text.Json.Nodes.JsonNode.DeepEquals(streamed, whole), "scene.json streamed prim by prim = the whole-document serialization");
        }
        var fz = new Vector3(100, 100, 2004);
        C(GroundSlab(new Vector3(150, 100, 2003), Quaternion.Identity, new Vector3(64, 64, 0.5f), fz, 32)
          && !GroundSlab(new Vector3(150, 100, 2003), Quaternion.Identity, new Vector3(64, 64, 4f), fz, 32)
          && !GroundSlab(new Vector3(150, 100, 2003), Quaternion.CreateFromAxisAngle(1, 0, 0, MathF.PI / 2), new Vector3(64, 64, 0.5f), fz, 32)
          && !GroundSlab(new Vector3(200, 100, 2003), Quaternion.Identity, new Vector3(64, 64, 0.5f), fz, 32)
          && !GroundSlab(new Vector3(150, 100, 1990), Quaternion.Identity, new Vector3(64, 64, 0.5f), fz, 32),
          "ground slab: a big flat floor reaching within r is exported; thick, wall, too far, other level are not");
        C(MemberReach(new Vector3(197, 100, 2004), new Vector3(19, 5, 10), fz) <= 96f + 1e-3f && MemberReach(new Vector3(197, 100, 2004), new Vector3(19, 5, 10), fz) > 87f
          && MemberReach(new Vector3(101, 100, 2004), new Vector3(4, 1, 1), fz) == 0f,
          "linkset reach: a 19 m wall 97 m away reaches within a 96 m export; a member around me reaches 0");
        {
            var k = UUID.Random();
            var req = CoarseNamesToRequest(new[] { me, a, k, a, UUID.Zero }, me, id => id == k);
            C(req.Count == 1 && req[0] == a && CoarseNamesToRequest(Enumerable.Range(0, 60).Select(_ => UUID.Random()), me, _ => false).Count == 40,
              "map names: request unknown ones once, never me / zero / known, at most 40 per update");
        }
        C(MapTag(0, 0, 99) == "map  none yet" && MapTag(0, 5, 1.2) == "map   0, 1s ago" && MapTag(83, 40, 0.4) == "map  83, 0s ago",
          "regions map column: 'none yet' when the region never sent a map update, else count and age");
        C(NoAvatarsLine(false, false).Contains("hasn't arrived") && NoAvatarsLine(true, false).Contains("none on the region map")
          && NoAvatarsLine(false, true) == "(no avatars streamed to me yet)", "no-avatars line: map not received yet is not 'none on the map'");
        return $"crowd selftest: {pass} PASS, {fail} FAIL\n" + sb.ToString().TrimEnd();
    }

    // pure: should the pre-look attachment wait stop? samples = avatars-with-attachments count per tick (oldest first).
    // Stop when everyone has some, when there was no progress for 4 s, or at the hard budget. null = keep waiting.
    internal static string LookAttachWaitDone(IReadOnlyList<int> samples, int total, int elapsedMs, int tickMs, int budgetMs, int stallMs = 4000)
    {
        if (samples.Count > 0 && samples[^1] >= total) return "complete";
        if (elapsedMs >= budgetMs) return "timeout";
        int window = Math.Max(1, stallMs / Math.Max(1, tickMs));
        if (samples.Count > window && samples[^1] <= samples[^(window + 1)]) return "stalled";
        return null;
    }
}
