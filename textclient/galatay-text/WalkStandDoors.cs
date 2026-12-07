using System.Collections.Concurrent;
using LibreMetaverse;

// WalkStandDoors.cs (2026-12-07 14:22 PT, David: "you opened the door before you stood up or was ready to walk so you ran into it").
// 'wander sit tub' from an AO ground sit: the route walk (FollowPoly) opened side-room-1 3.5 m ahead at 14:22:01 (read open 14:22:04) while she was
// still sitting on the ground. Only the first steering autopilot (AutoPilotTo -> IdlePoseExitBeforeMove) stood her up: the AO toggle came at 14:22:08
// and the verified stand at 14:22:21, and that sync wait gives up after 8 s, so the autopilot went out while she was still getting up. By then the
// door had auto-closed; the door guard only caught it 0.2 m ahead (14:22:22), and she ran into it.
// Now one shared step for every walk starter (route / goto_place / wander legs, walk_path / walk_to, nav walks, the pilot used by roam, follow):
//   1. StandReadyBeforeWalk: leave the idle pose (AO ground sit, collar kneel) and stand off a seat, waiting for the exit to finish (no 8 s cap),
//      BEFORE any start-of-walk door is opened.
//   2. DoorsBeforeFirstStep: right before the first movement of a leg, the mapped doors just ahead are re-read; a closed one is touched again and
//      she waits (event-driven) until a leaf reads open. Also when our last touch is older than the door's observed open time (touch -> auto-close,
//      learned per door by the door watcher) the door is re-read before moving, so a stale "open" is not trusted.
namespace GalatayText;

public static partial class Program
{
    // ---- 1. stand before doors / walking ----------------------------------------------------------------
    /// <summary>Leave an idle pose (AO ground sit, collar kneel) and stand off a seat, waiting until the exit is done, before doors are opened or a step is taken.</summary>
    static async Task StandReadyBeforeWalk(string where, CancellationToken ct)
    {
        var s = idlePosed;
        if (s != null) Log("walk", $"{where}: standing up from the idle pose ({s.kind} {s.pose}) before opening doors or taking a step");
        await IdlePoseExitAsync("walk");   // IdlePose.cs: awaits the full exit incl. the AO read-back (the sync IdlePoseExitBeforeMove gives up after 8 s)
        await EnsureStandingForWalk(ct);
    }

    // sync movement senders that cannot await (AutoPilotTo, the manual 'walk N m'): the idle-pose exit runs in the background and no movement
    // goes out while it runs. Returns true when she may move now.
    static Task idleExitForMove;
    static readonly object idleExitForMoveLock = new();
    static bool IdleExitClearForMove(string why)
    {
        lock (idleExitForMoveLock)
        {
            if (idleExitForMove != null && !idleExitForMove.IsCompleted) return false;
            if (idlePosed == null) { idleExitForMove = null; return true; }
            Log("walk", $"{why}: not moving yet: leaving the idle pose ({idlePosed.kind} {idlePosed.pose}) first");
            idleExitForMove = Task.Run(() => IdlePoseExit("walk"));
            return false;
        }
    }

    // ---- 2. observed door open time (touch -> auto-close) ------------------------------------------------
    // per door: the shortest time from our touch until the leaf was seen closed again after having read open (seconds)
    static readonly System.Collections.Concurrent.ConcurrentDictionary<UUID, double> doorOpenSeenS = new();
    internal const int DoorCloseWatchMaxMs = 90000;

    internal static void DoorNoteOpenTime(UUID id, double openS)
    {
        if (openS <= 0 || double.IsNaN(openS)) return;
        doorOpenSeenS.AddOrUpdate(id, openS, (_, old) => Math.Min(old, openS));
    }
    internal static double? DoorObservedOpenS(UUID id) => doorOpenSeenS.TryGetValue(id, out var v) ? v : null;

    internal enum DoorStepAction { Go, Reread, Retouch }

    /// <summary>Pure (tested): what to do about a mapped door just ahead before the first step.
    /// closed -> touch it again and wait for it to read open. open, but our last touch is older than the door's observed open time (it may have
    /// auto-closed and the reading may be stale) -> read it again before moving. Never touch a door that reads open (toggle doors shut).</summary>
    internal static DoorStepAction DoorBeforeFirstStep(bool known, bool open, double sinceTouchS, double? observedOpenS)
    {
        if (!known) return DoorStepAction.Go;          // EnsureDoorsOpen already stops for a door that is not in view
        if (!open) return DoorStepAction.Retouch;
        if (observedOpenS is double o && sinceTouchS >= o) return DoorStepAction.Reread;
        return DoorStepAction.Go;
    }

    /// <summary>Right before the first movement of a leg: mapped doors within DoorPreOpenM ahead on the way to <paramref name="toward"/> are re-read;
    /// closed ones are touched and she waits until a leaf reads open (SimPace.Until, safety deadline DoorCloseWatch-like DoorSeenWait + lag).</summary>
    static async Task DoorsBeforeFirstStep(string label, Vector3 toward, CancellationToken ct)
    {
        List<NavDoor> doors;
        try
        {
            var me = client.Self.SimPosition;
            var ng = NavGridFor(client.Network.CurrentSim?.Name, me, toward);
            if (ng == null) return;
            doors = DoorsForCrossing(ng, V2(me), V2(toward)).Where(d => Vector2.Distance(V2(me), new Vector2(d.Center.X, d.Center.Y)) <= DoorPreOpenM).ToList();
        }
        catch (Exception ex) { Log("door", $"{label}: door check before the first step failed: {ex.Message}"); return; }
        await DoorsBeforeFirstStep(label, doors, ct);
    }

    /// <summary>Same, for doors already found along the path (route walks scan the path, so bends cannot hide a door).</summary>
    static async Task DoorsBeforeFirstStep(string label, IReadOnlyList<NavDoor> doors, CancellationToken ct)
    {
        if (doors == null || doors.Count == 0) return;
        try
        {
            var retouch = new List<NavDoor>();
            foreach (var d in doors)
            {
                var st = DoorState(d);
                double since = d.LastTouch.Year < 2000 ? double.MaxValue : (DateTime.Now - d.LastTouch).TotalSeconds;
                var act = DoorBeforeFirstStep(st.known, st.open, since, DoorObservedOpenS(d.Id));
                if (act == DoorStepAction.Reread)
                {
                    await SimPace.NextChange(ct);   // one fresh object update / tick, then read again
                    st = DoorState(d);
                    act = st.known && !st.open ? DoorStepAction.Retouch : DoorStepAction.Go;
                    Log("door", $"{label}: {d.Name} last touched {since:F1} s ago, past its observed open time {DoorObservedOpenS(d.Id):F1} s: re-read before the first step -> {st.how}");
                }
                if (act == DoorStepAction.Retouch) retouch.Add(d);
            }
            if (retouch.Count == 0) return;
            Log("door", $"{label}: {string.Join(", ", retouch.Select(d => d.Name))} closed before the first step: touching again and waiting until it reads open");
            await EnsureDoorsOpen(retouch, ct);
            await WaitDoorsReadOpen(retouch, label, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log("door", $"{label}: door check before the first step failed: {ex.Message}"); }
    }

    internal const int DoorReadOpenDeadlineMs = 6000;   // safety net only (stretched by the server speed); the wait ends when a leaf reads open
    /// <summary>Wait until one of the doors reads open (event-driven). Returns false at the stretched safety deadline.</summary>
    static async Task<bool> WaitDoorsReadOpen(IReadOnlyList<NavDoor> doors, string label, CancellationToken ct)
    {
        if (doors == null || doors.Count == 0) return true;
        var t0 = DateTime.Now;
        bool ok = await SimPace.Until(() => doors.Any(d => DoorState(d).open), DoorReadOpenDeadlineMs, ct);
        Log("door", $"{label}: {string.Join(", ", doors.Select(d => d.Name))} {(ok ? "read open" : "still not read open")} {(DateTime.Now - t0).TotalSeconds:F1} s after the check before the first step");
        return ok;
    }

    /// <summary>After a touched door read open: watch (event-driven, SimPace.NextChange) until it reads closed again, and record the time from our
    /// touch to that close as the door's observed open time (shortest seen). A newer touch of the same door ends this watch.</summary>
    static async Task WatchDoorCloses(NavDoor d, DateTime t0)
    {
        try
        {
            while ((DateTime.Now - t0).TotalMilliseconds < DoorCloseWatchMaxMs)
            {
                await SimPace.NextChange();
                if (d.LastTouch > t0) return;   // touched again
                var st = DoorState(d);
                if (st.known && !st.open)
                {
                    double openS = (DateTime.Now - t0).TotalSeconds;
                    DoorNoteOpenTime(d.Id, openS);
                    Log("door", $"{d.Name} closed again {openS:F1} s after the touch (observed open time now {DoorObservedOpenS(d.Id):F1} s)");
                    return;
                }
            }
        }
        catch { }
    }
}
