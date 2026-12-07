// TheVFace.cs (2026-11-03, David: whenever an adult pose is selected, play The V HUD's "Pure Pleasure" face animation, and
// press The V HUD's STOP when that pose ends: a switch to a non-adult pose, standing up, or leaving the seat).
// One tick (ParcelWatchTick, with the re-dress tick) decides from SexualPoseRunningNow(): start once an adult pose runs and the
// Naked flow is done; stop once it has not been adult for TheVFaceStopAfterS (the mid-sit menu walk BACKs through non-adult
// menus for a moment, 2026-11-03 14:48:44), and at once when she is no longer seated. The stop also runs right before any
// re-dress, because dressing again takes The V HUD off.
// Buttons come from routes/the-v-face.json (prim name + face, touched with TouchAttachment like the pubes / piercing buttons):
//   {"pleasure": {"prim": "face_menu_1_2", "face": 3, "open": [{"prim": "sidebar", "face": 1}]}, "stop": {"prim": "sidebar_1", "face": 4}}
// "open" = touches that show the right face page first. Until a button is mapped it is skipped and logged (never guessed).
using System.Text.Json;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const double TheVFaceStopAfterS = 6;
    internal sealed record TheVButton(string Prim, int Face);
    internal sealed record TheVFaceMap(List<TheVButton> Open, TheVButton Pleasure, TheVButton Stop);
    static readonly string TheVFaceFile = Path.Combine(RouteDir, "the-v-face.json");
    static volatile bool theVFaceOn;
    static DateTime theVNotAdultSince = DateTime.MinValue;
    static int theVFaceBusy;
    static volatile string theVFacePose = "";   // the pose path the face was (re)started for

    // 2026-11-03, David: the face stops when the adult pose changes and pressing Pure Pleasure again brings it back -> restart it on every adult pose change.
    // pure: "restart" when it plays for an older adult pose than the one running now
    internal static string TheVFaceRestart(bool faceOn, bool seated, bool adultPoseNow, bool flowBusy, string facePose, string poseNow)
        => faceOn && seated && adultPoseNow && !flowBusy && !string.IsNullOrEmpty(poseNow) && !string.Equals(facePose ?? "", poseNow, StringComparison.OrdinalIgnoreCase) ? "restart" : null;
    static string PoseKeyNow() => string.Join(" > ", wLastPosePath ?? new());

    // 2026-11-03, David: STOP the face before anything else when the adult pose ends: every stand-up goes through here
    static void StandFaceFirst(string why = "standing up")
    {
        Interlocked.Increment(ref theVStopNoRestore);
        try
        {
            if (theVFaceOn) { try { TheVFaceStop(why).Wait(Jitter.Of(4000)); } catch { } }
            client.Self.Stand();
        }
        finally { Interlocked.Decrement(ref theVStopNoRestore); }
    }

    internal static TheVFaceMap ParseTheVFaceMap(string json)
    {
        TheVButton B(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("prim", out var p) && p.ValueKind == JsonValueKind.String
            && e.TryGetProperty("face", out var f) && f.TryGetInt32(out var fi) && fi >= 0 ? new TheVButton(p.GetString(), fi) : null;
        try
        {
            using var d = JsonDocument.Parse(json); var r = d.RootElement;
            TheVButton pl = null, st = null; var open = new List<TheVButton>();
            if (r.TryGetProperty("pleasure", out var pe)) { pl = B(pe); if (pe.ValueKind == JsonValueKind.Object && pe.TryGetProperty("open", out var oe) && oe.ValueKind == JsonValueKind.Array) open = oe.EnumerateArray().Select(B).Where(x => x != null).ToList(); }
            if (r.TryGetProperty("stop", out var se)) st = B(se);
            return new TheVFaceMap(open, pl, st);
        }
        catch { return new TheVFaceMap(new(), null, null); }
    }
    static TheVFaceMap LoadTheVFaceMap() { try { return File.Exists(TheVFaceFile) ? ParseTheVFaceMap(File.ReadAllText(TheVFaceFile)) : new(new(), null, null); } catch { return new(new(), null, null); } }

    // pure: "start", "stop" or null. notAdultS = how long the pose has not been adult (0 while adult).
    internal static string TheVFaceAction(bool faceOn, bool seated, bool adultPoseNow, bool flowBusy, double notAdultS)
    {
        if (!faceOn) return seated && adultPoseNow && !flowBusy ? "start" : null;
        if (!seated) return "stop";
        if (adultPoseNow) return null;
        return notAdultS >= TheVFaceStopAfterS ? "stop" : null;
    }

    static void TheVFaceTick()
    {
        if (!LoggedIn || Volatile.Read(ref theVFaceBusy) == 1) return;
        bool seated = client.Self.SittingOn != 0, adult = SexualPoseRunningNow();
        if (adult || !theVFaceOn) theVNotAdultSince = DateTime.Now;
        var act = TheVFaceAction(theVFaceOn, seated, adult, nakedFlowBusy, (DateTime.Now - theVNotAdultSince).TotalSeconds);
        if (act == null && TheVFaceRestart(theVFaceOn, seated, adult, nakedFlowBusy, theVFacePose, PoseKeyNow()) != null) act = "restart";
        if (act == "start") _ = Task.Run(() => TheVFaceStart("adult pose selected"));
        else if (act == "restart") _ = Task.Run(() => TheVFaceStart("adult pose changed: " + PoseKeyNow(), restart: true));
        else if (act == "stop") _ = Task.Run(() => TheVFaceStop(seated ? "the pose is not adult any more" : "stood up"));
    }

    static async Task<string> TheVTouch(TheVButton b) => await TouchAttachment($"\"{TheVHudName}\" {b.Prim} {b.Face}");

    static async Task TheVFaceStart(string why, bool restart = false)
    {
        if (Interlocked.Exchange(ref theVFaceBusy, 1) == 1) return;
        try
        {
            var m = LoadTheVFaceMap();
            theVFaceOn = true; theVFacePose = PoseKeyNow();   // also when unmapped: one log line per adult pose, not one per tick
            if (m.Pleasure == null) { Log("thev", $"face: Pure Pleasure button not mapped in {TheVFaceFile}; skipped ({why})"); return; }
            foreach (var o in m.Open) { await TheVTouch(o); await SimPace.Settle(700); }
            Log("thev", $"face: Pure Pleasure {(restart ? "RESTART" : "ON")} ({why}): " + (await TheVTouch(m.Pleasure)).Split('\n')[0]);
        }
        catch (Exception ex) { Log("thev", "face start failed: " + ex.GetBaseException().Message); }
        finally { theVFaceBusy = 0; }
    }

    // 2026-12-07 (David: the face kept running in the tub): STOP touched 1 s after ON was not answered. The V answers a STOP with the owner-say
    // 'All animations played have been stopped..' (seen 10:58:35, 11:00:47; absent at 10:59:17). So a STOP is only done when that line came:
    // the touch is repeated (bounded, logged) until it does. The same line is also STOP-ALL: it stops EVERY animation, the seat's pose included
    // (11:00:47: she stood naked in the tub). Whoever pressed it (us or David by hand), a stop-all while seated restores the seat pose.
    internal const int TheVStopAttempts = 3, TheVStopReplyWaitMs = 4000;
    internal const string TheVStopReplyText = "All animations played have been stopped";
    static long theVStopReplies;                 // count of The V stop replies seen
    static int theVStopNoRestore;                // >0: a pose switch / stand follows the STOP; the seat pose is not restored
    static int seatRestoreBusy;

    /// <summary>Pure (tested): is this chat line The V's answer to STOP?</summary>
    internal static bool TheVStopReplyLine(string fromName, string msg) =>
        !string.IsNullOrEmpty(msg) && msg.TrimStart().StartsWith(TheVStopReplyText, StringComparison.OrdinalIgnoreCase)
        && (fromName ?? "").IndexOf("The V", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>Pure (tested): after a STOP touch: "done" (reply seen), "retry" (no reply, attempts left), "give-up".</summary>
    internal static string TheVStopNext(bool replySeen, int attempt, int maxAttempts, bool touched)
        => replySeen ? "done" : !touched ? "give-up" : attempt < maxAttempts ? "retry" : "give-up";

    /// <summary>Pure (tested): restore the seat pose after a stop-all? Only while seated, when no switch/stand follows, no pose pick runs and David is not choosing.</summary>
    internal static string SeatRestoreBlock(bool seated, bool noRestoreHeld, bool posePicking, bool davidOnSeat)
        => !seated ? "not seated" : noRestoreHeld ? "a pose switch or stand follows this STOP" : posePicking ? "a pose pick is running" : davidOnSeat ? "David is on the seat (his pick)" : null;

    static void TheVStopHook()
    {
        client.Self.ChatFromSimulator += (s, e) =>
        {
            try
            {
                if (e.Type != ChatType.OwnerSay || e.SourceType != ChatSourceType.Object || e.OwnerID != client.Self.AgentID || !TheVStopReplyLine(e.FromName, e.Message)) return;
                Interlocked.Increment(ref theVStopReplies); SimPace.Pulse();
                if (SeatRestoreBlock(client.Self.SittingOn != 0, Volatile.Read(ref theVStopNoRestore) > 0, seatPosePicking > 0, poseDavidOnSeat) is string why)
                { if (client.Self.SittingOn != 0) Log("thev", $"stop-all seen while seated: seat pose not restored ({why})"); return; }
                _ = Task.Run(() => SeatPoseRestoreAfterStopAll("The V stop-all"));
            }
            catch { }
        };
    }

    static bool SeatAnimPlayingNow() { lock (animLock) return ownAnims.Any(kv => IsSeatSource(kv.Value.src)); }

    // A stop-all killed the seat's pose: press the same pose again (the menu header still shows it, so SeatPosePath is forced), check that a seat
    // animation plays, else fall back to a PG solo pick, so she never stays standing in the tub as she is.
    static async Task SeatPoseRestoreAfterStopAll(string why)
    {
        if (Interlocked.Exchange(ref seatRestoreBusy, 1) == 1) return;
        try
        {
            await SimPace.Settle(1500);   // the sim's answer to the stop-all; a stand that follows the STOP shows up now
            if (SeatRestoreBlock(client.Self.SittingOn != 0, Volatile.Read(ref theVStopNoRestore) > 0, seatPosePicking > 0, poseDavidOnSeat) is string block) { Log("thev", $"seat pose restore skipped ({why}): {block}"); return; }
            if (SeatAnimPlayingNow()) { Log("thev", $"seat pose restore not needed ({why}): the seat's animation still plays"); return; }
            var root = SeatedSeatRoot(); if (root == null) { Log("thev", $"seat pose restore skipped ({why}): seat object not loaded"); return; }
            if (root.Properties == null) await EnsureProperties(client.Network.CurrentSim, new() { root });
            var name = root.Properties?.Name ?? root.ID.ToString();
            using var cts = new CancellationTokenSource(Jitter.Of(40000));
            ClearKeptPoseCopies();
            var path = wLastPosePath.ToList(); string r;
            if (path.Count > 0 && PosePathBelongsToSeat(wLastPoseSeatKey, SeatedSeatKey()))
            { Log("thev", $"seat pose restore ({why}): pressing '{string.Join(" > ", path)}' again on '{name}'"); r = await SeatPosePath(root, name, path, cts.Token, force: true); }
            else r = "no pose path known for this seat";
            Log("thev", $"seat pose restore result: {r}");
            if (await SimPace.Until(SeatAnimPlayingNow, 6000, cts.Token)) { Log("thev", "seat pose restored: the seat's animation plays again"); return; }
            Log("thev", "seat pose restore: no seat animation after the press; picking a PG solo pose instead");
            r = await SeatPose(root, name, DateTime.Now, true, cts.Token, preferPgSolo: true);
            Log("thev", "seat pose restore (PG solo fallback): " + r);
        }
        catch (Exception ex) { Log("thev", "seat pose restore failed: " + ex.GetBaseException().Message); }
        finally { seatRestoreBusy = 0; }
    }

    // Callers that switch pose or stand right after the STOP hold theVStopNoRestore (a seat pose restore would fight them); the tick's STOP does not.
    static async Task TheVFaceStop(string why)
    {
        if (!theVFaceOn) return;
        for (int k = 0; k < 40 && Volatile.Read(ref theVFaceBusy) == 1; k++) await Task.Delay(Jitter.Of(250));
        if (Interlocked.Exchange(ref theVFaceBusy, 1) == 1) return;
        try
        {
            theVFaceOn = false; theVFacePose = "";
            var m = LoadTheVFaceMap();
            if (m.Stop == null) { Log("thev", $"face: STOP button not mapped in {TheVFaceFile}; skipped ({why})"); return; }
            for (int attempt = 1; ; attempt++)
            {
                long before = Volatile.Read(ref theVStopReplies);
                var t = (await TheVTouch(m.Stop)).Split('\n')[0];
                Log("thev", $"face: STOP ({why}){(attempt > 1 ? $" try {attempt}/{TheVStopAttempts}" : "")}: " + t);
                bool touched = t.StartsWith("touched", StringComparison.OrdinalIgnoreCase);
                bool reply = touched && await SimPace.Until(() => Volatile.Read(ref theVStopReplies) != before, TheVStopReplyWaitMs);
                var next = TheVStopNext(reply, attempt, TheVStopAttempts, touched);
                if (next == "done") { Log("thev", $"face: STOP confirmed by The V's reply (try {attempt})"); return; }
                if (next == "give-up") { Log("thev", touched ? $"face: STOP NOT confirmed after {attempt} tries: the face may still be running ({why})" : $"face: STOP could not be touched ({why}): {t}"); return; }
                Log("thev", $"face: STOP try {attempt} got no 'All animations played have been stopped' reply; touching it again");
            }
        }
        catch (Exception ex) { Log("thev", "face stop failed: " + ex.GetBaseException().Message); }
        finally { theVFaceBusy = 0; }
    }
}
