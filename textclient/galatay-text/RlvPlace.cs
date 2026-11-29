// RlvPlace.cs (2026-10-19, David): when RLV sits her, stands her or teleports her, the chat webhook gets an 'rlv_placed'
// event (object, where she is, whether @unsit is on). After an RLV sit she is HELD there: wander pauses ('rlv'), autofollow
// is snoozed, and any automatic stand-up (wander, follow, pose fixes, height guard, ...) is undone by sitting her back on
// the same seat, until she is released: the 'stand' command (David asked), @unsit=force, MAYDAY or rlv_clear.
// ponytail: re-sit after the fact instead of blocking each of the 17 Stand() call sites; ceiling = a 2 s visible hop.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    // pure (tested): may she stand by her own choice? Only explicit RLV restrictions lock standing (the collar's Force Sit
    // "Strict" sends @unsit=n). The soft hold after a placement never blocks a deliberate stand. (TPE has nothing to do with it:
    // N° 9 README, Force Sit section.)
    internal static string SelfStandBlock(bool unsitRestricted) =>
        unsitRestricted ? "refused (RLV @unsit is on, e.g. the collar's Strict force-sit; say MAYDAY or use 'rlv clear' to release)" : null;

    static volatile string rlvHoldSeat;   // object uuid as string, null = not held
    static string rlvHoldName;

    // pure (tested): should the hold guard re-sit her now?
    internal static bool RlvHoldResit(string holdSeat, uint sittingOn, bool releasing) => holdSeat != null && sittingOn == 0 && !releasing;
    // pure (tested): stand requests that release the hold (not the automatic ones)
    internal static bool RlvReleasesHold(string why) => why is "stand command" or "rlv unsit" or "safeword" or "rlv clear" or "source gone";

    static volatile bool rlvReleasing;
    static void RlvPlaced(string how, string objName, UUID obj)
    {
        string where = "";
        try { where = $"{client.Network.CurrentSim?.Name} {Fmt(client.Self.SimPosition)}"; } catch { }
        bool unsitOn = rlv.Has("unsit");
        if (how == "sit") { rlvHoldSeat = obj.ToString(); rlvHoldName = objName; RlvSaveState(); try { SetPauseNow("rlv", $"RLV sat me on '{objName}'"); } catch { } afSnoozeUntil = DateTime.MaxValue; }
        var text = $"RLV {how}: {(how == "sit" ? $"sat on '{objName}'" : how == "stand" ? "stood up" : $"teleported")}; now at {where}; @unsit {(unsitOn ? "ON (can't stand)" : "off")}{(how == "sit" ? "; held here (no wander/follow/auto-stand) until David says stand or I'm released" : "")}";
        RlvLog("placement: " + text);
        try { Notify("rlv_placed", objName, obj, text, null); } catch { }
    }
    static void RlvRelease(string why)
    {
        if (rlvHoldSeat == null || !RlvReleasesHold(why)) return;
        RlvLog($"hold on '{rlvHoldName}' released ({why})");
        rlvHoldSeat = null; afSnoozeUntil = DateTime.Now; RlvSaveState();
        try { if (wanderPause == "rlv") wanderPause = null; } catch { }
    }
    static void RlvHoldLoopRun() => _ = Task.Run(async () =>
    {
        while (true)
        {
            await Task.Delay(2000);
            try
            {
                var seat = rlvHoldSeat;
                if (!LoggedIn || !RlvHoldResit(seat, client.Self.SittingOn, rlvReleasing)) continue;
                RlvLog($"hold: something stood me up from '{rlvHoldName}': sitting back down");
                client.Self.RequestSit(new UUID(seat), Vector3.Zero); await Task.Delay(1200); client.Self.Sit();
            }
            catch { }
        }
    });

    // ---- persistence across a relog (prim ids change; items do not) ----
    // GT_RLV_STATE: the xUnit run points this at a temp file (HermeticTestEnv) so no test can touch the live state
    internal static readonly string RlvStateFile = Env("GT_RLV_STATE", "/workspace/secondlife/rlv/rlv-state.json");
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<UUID, UUID> rlvSrcItem = new();
    internal sealed record RlvSaved(string item, string name, List<string> keys);
    internal sealed record RlvStateDoc(List<RlvSaved> sources, string holdSeat, string holdName, string holdRegion, LeashSaved leash = null, bool leashWalk = false, bool leashWanderOff = true);
    static readonly object rlvSaveLock = new();
    static RlvStateDoc RlvReadState()
    {
        try { if (File.Exists(RlvStateFile)) return System.Text.Json.JsonSerializer.Deserialize<RlvStateDoc>(File.ReadAllText(RlvStateFile)); } catch { }
        return null;
    }
    // 2026-11-29: not in a region (logged out, mid-login) keeps the saved region instead of writing null over it
    internal static string RlvHoldRegionForSave(string currentSim, string saved) => currentSim ?? saved;
    static void RlvSaveState()
    {
        try
        {
            lock (rlvSaveLock)
            {
                var sim = client?.Network?.CurrentSim?.Name;
                var doc = new RlvStateDoc(rlv.Export().Where(e => rlvSrcItem.ContainsKey(e.src))
                                             .Select(e => new RlvSaved(rlvSrcItem[e.src].ToString(), e.name, e.keys)).ToList(),
                                          rlvHoldSeat, rlvHoldName, RlvHoldRegionForSave(sim, sim == null ? RlvReadState()?.holdRegion : null),
                                          LeashExport(), leashWalk, leashWanderOff);
                File.WriteAllText(RlvStateFile, System.Text.Json.JsonSerializer.Serialize(doc));
            }
        }
        catch { }
    }

    // 2026-11-29 (Nov 25 09:22 rent-check): the restore used to start from Hook(), before the password read. That login
    // failed 3 s later, the restore waited 2 min for an Authorizer that could never be worn, "dropped" its restrictions and
    // saved an empty rlv-state.json over the real one. Now LoginCoreAsync starts it only after the grid login succeeded,
    // and the run below gives up WITHOUT saving (and without "not worn" lines) the moment the session is gone.
    // Returns true when it finished and saved.
    internal static async Task<bool> RlvRestoreRunAsync(RlvStateDoc doc, Func<bool> sessionUp, Func<RlvSaved, bool> tryRestore,
        Func<Task> wait, Action<string> log, Action<RlvStateDoc> placement, Action save, int tries = 60)
    {
        if (doc == null || (doc.sources.Count == 0 && doc.holdSeat == null && doc.leash == null)) return false;
        if (!sessionUp()) { log("relog: not logged in: saved restrictions not restored, rlv-state.json left as it is"); return false; }
        log($"relog: restoring {doc.sources.Sum(x => x.keys.Count)} saved restriction(s) from {doc.sources.Count} item(s){(doc.holdSeat != null ? $", hold on '{doc.holdName}'" : "")}");
        var left = doc.sources.ToList();
        for (int i = 0; i < tries && left.Count > 0; i++)   // up to 2 min for the attachments to show up
        {
            await wait();
            if (!sessionUp()) break;
            foreach (var sv in left.ToList()) if (tryRestore(sv)) left.Remove(sv);
        }
        if (!sessionUp()) { log("relog: session ended before the restore finished: nothing dropped, rlv-state.json left as it is"); return false; }
        foreach (var sv in left) log($"relog: '{sv.name}' ({sv.item}) not worn after login: its saved restrictions dropped");
        placement(doc);
        save();
        return true;
    }

    // called by LoginCoreAsync right after a successful grid login, once per new GridClient
    static void RlvRestoreAtLogin()
    {
        var c = client;
        var doc = RlvReadState();   // read now, before any collar command can save over it
        if (doc != null) { leashWalk = doc.leashWalk; leashWanderOff = doc.leashWanderOff; }   // Leash.cs option
        bool SessionUp() => ReferenceEquals(client, c) && c?.Network?.Connected == true;
        bool TryRestore(RlvSaved sv)
        {
            var p = WornPrims().FirstOrDefault(x => AttachItemId(x).ToString() == sv.item); if (p == null) return false;
            rlvSrcItem[p.ID] = AttachItemId(p);
            foreach (var k in sv.keys) { var i = k.IndexOf(':'); rlv.Add(p.ID, sv.name, i < 0 ? k : k[..i], i < 0 ? "" : k[(i + 1)..]); }
            RlvLog($"relog: restored {string.Join(",", sv.keys)} for '{sv.name}' (now {p.ID})");
            return true;
        }
        void Placement(RlvStateDoc d)
        {
            bool quick = RestorePlacementAfterRelog(loginGap);
            if (!quick && (d.holdSeat != null || d.leash != null))
            {
                RlvLog($"relog after {(loginGap == null ? "an unknown gap" : $"{loginGap.Value.TotalMinutes:F0} min")} (>= {ShortAbsence.TotalMinutes:F0} min): saved placement/hold{(d.leash != null ? " and leash" : "")} dropped; normal entry point; collar restrictions kept");
                d = d with { holdSeat = null, holdName = null, leash = null };
            }
            if (d.holdSeat != null && d.holdRegion == c.Network.CurrentSim?.Name)
            {   // the collar normally re-sits her itself (@sit:..=force); the hold loop sits her back if it doesn't
                rlvHoldName = d.holdName; rlvHoldSeat = d.holdSeat; afSnoozeUntil = DateTime.MaxValue;
                try { SetPauseNow("rlv", $"relog: held on '{d.holdName}'"); } catch { }
                RlvLog($"relog: hold on '{d.holdName}' restored; re-sit there if not seated");
            }
            if (d.leash != null && (d.leash.region == c.Network.CurrentSim?.Name || d.leash.mode == "leash")) LeashRestore(d.leash);   // Leash.cs
        }
        _ = Task.Run(() => RlvRestoreRunAsync(doc, SessionUp, TryRestore, () => Task.Delay(2000), RlvLog, Placement, RlvSaveState));
    }

    // @tpto:<global x>/<global y>/<z>=force
    static string RlvTpTo(string o)
    {
        var p = o.Split('/'); if (p.Length < 3 || !float.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x)
            || !float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y)
            || !float.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var z)) return "bad tpto";
        if (rlv.Has("tploc")) return "refused: @tploc";
        MoverClaim(MoverKind.Teleport, "rlv @tpto", forced: true);   // Movers.cs
        uint gx = (uint)(Math.Floor(x / 256) * 256), gy = (uint)(Math.Floor(y / 256) * 256);
        client.Self.RequestTeleport(Utils.UIntsToLong(gx, gy), new Vector3(x - gx, y - gy, z));
        return $"teleport requested to {x:F0}/{y:F0}/{z:F0}";
    }
}
