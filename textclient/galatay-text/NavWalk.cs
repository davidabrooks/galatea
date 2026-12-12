// NavWalk (added 2026-09-25): walking navigation for Galatay.
// - walk_path x,y,z;x,y,z;...  walk waypoint legs (autopilot, walking, never teleport)
// - goto_avatar <name>          walk to ~1.5 m from an avatar (straight legs of <= 32 m with stuck recovery)
// - sit_near <avatar>           goto_avatar if needed, then sit on the nearest UNOCCUPIED pillow/cushion/seat within 3 m of them
// - walk_status | walk_stop     progress / cancel;  map [radius] [x y] | terrain <x> <y>   planning data
// Position is checked every 0.5 s; < 0.25 m progress in 3 s = stuck -> (door/gate within 3 m: the door sequence, Doors.cs,
// once per leg) back off 1.5 m, then side offsets +-2 m / +-4 m;
// a short logged fly hop only as a last resort, and only with 'nofly off' or '--fly' for that walk (2026-10-04, David: no
// flying on the walking test; NavPlan.cs). Every leg is logged as [walk] with local (PT) timestamps.
using System.Globalization;
using System.Text;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    static CancellationTokenSource walkCts;
    static int trackTick;
    static Task walkTask;
    static string walkState = "idle";

    static string V(Vector3 v) => string.Format(CultureInfo.InvariantCulture, "<{0:F1},{1:F1},{2:F1}>", v.X, v.Y, v.Z);
    static float HDist(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Y - b.Y).Length();

    // pure (selftest): how far from a leg end a stalled walk still counts as arrived (the sim autopilot's ~1 m stop distance)
    internal static float AutopilotStopSlack(float tol) => MathF.Max(tol, 1.3f);

    // 2026-11-11 David: a walk_to whose z was 0.75 m above the surface "walked in place" ~1 m short.
    // Arrival is judged horizontally; z is never required to match (loose ~1.5 m slack). Within ~1.5 m
    // horizontally and not moving for ~2 s counts as arrived (then cancel autopilot).
    internal const float WalkArrivedHorizM = 1.5f;
    internal const float WalkArrivedStillS = 2f;
    internal const float WalkStillMoveM = 0.3f;
    internal const float WalkZSlackM = 1.5f;
    internal static bool WalkCloseEnough(float horizDist, float absDz, float horizTol = WalkArrivedHorizM, float zSlack = WalkZSlackM) =>
        horizDist <= horizTol; // z never blocks; zSlack is documented so callers do not wait on exact z
    internal static bool WalkArrivedStill(float horizDist, float stillS, float movedHoriz,
        float horizTol = WalkArrivedHorizM, float needS = WalkArrivedStillS, float moveMax = WalkStillMoveM) =>
        horizDist <= horizTol && stillS >= needS && movedHoriz <= moveMax;
    internal static bool WalkHorizStuck(float movedHoriz, float lookbackS, float moveMax = WalkStillMoveM, float needS = 3f) =>
        lookbackS >= needS && movedHoriz <= moveMax;

    // pure (tested, 2026-11-30 Ahern -> Morris): no PROGRESS toward the goal for a few seconds is stuck even while she moves.
    // Grinding against a hill or sliding sideways moves her more than WalkStillMoveM, so WalkHorizStuck alone never fired.
    // #7 (15:52 Morris hill, "walking in place"): a crawl counts too: under WalkCrawlMps toward the goal over the look-back
    // (her walk is 2-3 m/s; 3.0 m took 4 s and 6.4 m took 7 s on the hill while the walk animation ran).
    internal const float WalkNoProgressS = 4f, WalkNoProgressGainM = 0.3f, WalkCrawlMps = 0.6f;
    internal static bool WalkNoProgress(float distAgo, float distNow, float lookbackS, float needS = WalkNoProgressS, float minGain = WalkNoProgressGainM) =>
        lookbackS >= needS && distAgo - distNow < MathF.Max(minGain, WalkCrawlMps * lookbackS);

    // pure (tested, 2026-11-30): the next sub-leg point of a long leg split into <= WalkSubLegMaxM pieces. What is left is re-split evenly
    // from where she actually stands before every piece (a sub-leg counts as arrived up to ~1 m short). The old `from + (to - from) * (k / n)` used the ORIGINAL k/n fraction of the REMAINING
    // distance, so a 42 m walk went 7.0, 11.9, 11.9, 8.1, 3.3, 0.8 m: over-long middle legs and stop-start stutter steps at
    // the end (live 15:38:10-12 on the Morris hill: three autopilot stops in 4 s).
    // §3 (2026-12-11, live 11:40 come-here): the cap was 8 m, which chopped a straight 31 m walk into five pieces
    // with a re-aim — a visible route adjustment — at every boundary. At 32 m that walk is one piece and the
    // longest come-here walk (64 m) is two; a piece at crawl speed (~0.6 m/s ≈ 53 s) still fits the 90 s leg
    // timeout. Stuck/no-progress detection is per-leg and time-based (WalkLeg), independent of piece length;
    // roam (PilotWalkTo, ClientPilot.cs) and follow do not use this split. The cap stays as the bound on
    // autopilot drift between re-aims.
    internal const float WalkSubLegMaxM = 32f;
    internal static int SubLegPiecesLeft(float remainingM) => Math.Max(1, (int)Math.Ceiling(remainingM / WalkSubLegMaxM));

    // pure (tested, 2026-12-10 task 1 border turn-back): a piece-end must not land in the thin strip just past a
    // region border. The even split put the logged Dec 7 walk's first piece at y = 256.1, 0.1 m past the N border;
    // after the crossing WalkLeg re-aimed her at that point (<46.1,0.1> in the new frame), which she had already
    // carried past, so she turned back to the border line. A piece-end across a border and less than
    // BorderSubLegPastM past it is moved along the walk line to BorderSubLegPastM past the border (or to the
    // final target when that is nearer, so a target just inside the neighbour is never overshot).
    internal const float BorderSubLegPastM = 3f;
    internal static Vector3 NextSubLegPoint(Vector3 from, Vector3 to, int piecesLeft)
    {
        var sub = from + (to - from) * (1f / Math.Max(1, piecesLeft));
        var side = SimGeo.ExitBorder(from, sub);
        // ExitBorder misses a piece-end exactly ON the border line: its crossing parameter is t = 1 there,
        // which its t < 1 test excludes — yet 0 m past the border is the deepest point of the strip below.
        // Name the side from the line the point sits on when the walk continues past it (§3, 2026-12-11:
        // the 32 m cap's even split of a 36 m northward walk lands its first piece exactly on y = 256).
        if (side == null)
        {
            if (sub.Y == SimGeo.Grid && to.Y > sub.Y) side = "N";
            else if (sub.Y == 0f && to.Y < sub.Y) side = "S";
            else if (sub.X == SimGeo.Grid && to.X > sub.X) side = "E";
            else if (sub.X == 0f && to.X < sub.X) side = "W";
        }
        if (side == null) return sub;
        float past = side switch { "N" => sub.Y - SimGeo.Grid, "S" => -sub.Y, "E" => sub.X - SimGeo.Grid, _ => -sub.X };
        if (past < 0f || past >= BorderSubLegPastM) return sub;
        float axisFrom = side is "N" or "S" ? from.Y : from.X, axisTo = side is "N" or "S" ? to.Y : to.X;
        float axisGoal = side is "N" or "E" ? SimGeo.Grid + BorderSubLegPastM : -BorderSubLegPastM;
        float d = axisTo - axisFrom;
        if (MathF.Abs(d) < 1e-6f) return sub;
        float t = (axisGoal - axisFrom) / d;
        return t >= 1f ? to : t <= 0f ? sub : from + (to - from) * t;
    }

    // pure (tested, task 1): after a border crossing the frame shift moves the goal into the new region; the
    // travel direction is -shift (a north crossing shifts targets by -256 in y while she keeps walking north).
    // True when the goal is already behind her along that direction, so re-issuing the autopilot to it would
    // turn her back the way she came.
    internal static bool TargetPassedAfterCrossing(Vector3 pos, Vector3 goal, Vector3 shift) =>
        (goal.X - pos.X) * -shift.X + (goal.Y - pos.Y) * -shift.Y < 0f;

    // pure (tested, task 2): WalkLeg waits out a hand-over only while she is still in the region the leg's
    // target/goal are framed in. If CurrentSim has already changed, waiting on the watch is wrong even when
    // it still says Crossing (a stale watch left in Crossing by a late duplicate CrossedRegion notice,
    // live 2026-12-10 11:50: the leg waited ~30 s and never reached the frame-change branch below, which
    // is the branch that re-aims in the new region).
    internal static bool WaitForCrossing(CrossingWatch.Phase state, ulong curHandle, ulong frame) =>
        state == CrossingWatch.Phase.Crossing && curHandle == frame;

    // 2026-11-30 roam issue #5: LibreMetaverse's AutoPilotCancel() presses and releases the forward key (AtPos), which is a
    // real step forward on a slope. WalkPath chains its pieces (the next autopilot target simply replaces the current one).
    // Roam issue #8 (PR 503 live 16:10: walking in place, then a drift after the "soft" re-aim stop): every stop of the walker
    // is now the viewer's own stop, AGENT_CONTROL_STOP (LLAgent::stopAutoPilot, llagent.cpp L2275 / L2468): all movement keys
    // cleared and STOP set in a reliable AgentUpdate, then STOP cleared WalkStopHoldMs later. The legacy sim autopilot
    // (GenericMessage "autopilot", still used by WalkLeg/WalkPath callers) is first re-aimed at where she stands so it has
    // nothing left to do; the forward-key cancel is only a logged last resort when she is still moving after that.
    internal enum WalkStop { Cancel, Chain, Soft }
    // pure (tested): how a WalkPath piece ends: inner pieces chain, the last one stops and is checked
    internal static WalkStop WalkPieceStop(bool lastPiece) => lastPiece ? WalkStop.Soft : WalkStop.Chain;

    internal const int WalkStopHoldMs = 150;
    const uint WalkMoveMask =
        (uint)(AgentManager.ControlFlags.AGENT_CONTROL_AT_POS | AgentManager.ControlFlags.AGENT_CONTROL_AT_NEG |
               AgentManager.ControlFlags.AGENT_CONTROL_LEFT_POS | AgentManager.ControlFlags.AGENT_CONTROL_LEFT_NEG |
               AgentManager.ControlFlags.AGENT_CONTROL_UP_POS | AgentManager.ControlFlags.AGENT_CONTROL_UP_NEG |
               AgentManager.ControlFlags.AGENT_CONTROL_FAST_AT | AgentManager.ControlFlags.AGENT_CONTROL_FAST_LEFT |
               AgentManager.ControlFlags.AGENT_CONTROL_FAST_UP |
               AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_AT_POS | AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_AT_NEG |
               AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_LEFT_POS | AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_LEFT_NEG |
               AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_UP_POS | AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_UP_NEG);
    const uint WalkStopBit = (uint)AgentManager.ControlFlags.AGENT_CONTROL_STOP;

    /// <summary>Pure (tested): the control flags of the two stop updates: <paramref name="hold"/> = the first (every movement
    /// key off, STOP on), else the release one (STOP off too). Other flags (fly, mouselook, away...) are kept.</summary>
    internal static uint WalkStopFlags(uint controls, bool hold) => hold ? (controls & ~WalkMoveMask) | WalkStopBit : controls & ~WalkMoveMask & ~WalkStopBit;

    static volatile bool serverPilotOn;   // a legacy sim autopilot target is set (AutoPilotTo)
    static int walkStopGen;

    static void WalkApplyFlags(uint f)
    {
        var m = client.Self.Movement;
        bool On(AgentManager.ControlFlags c) => (f & (uint)c) != 0;
        m.AtPos = On(AgentManager.ControlFlags.AGENT_CONTROL_AT_POS); m.AtNeg = On(AgentManager.ControlFlags.AGENT_CONTROL_AT_NEG);
        m.LeftPos = On(AgentManager.ControlFlags.AGENT_CONTROL_LEFT_POS); m.LeftNeg = On(AgentManager.ControlFlags.AGENT_CONTROL_LEFT_NEG);
        m.UpPos = On(AgentManager.ControlFlags.AGENT_CONTROL_UP_POS); m.UpNeg = On(AgentManager.ControlFlags.AGENT_CONTROL_UP_NEG);
        m.FastAt = On(AgentManager.ControlFlags.AGENT_CONTROL_FAST_AT); m.FastLeft = On(AgentManager.ControlFlags.AGENT_CONTROL_FAST_LEFT);
        m.FastUp = On(AgentManager.ControlFlags.AGENT_CONTROL_FAST_UP);
        m.NudgeAtPos = On(AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_AT_POS); m.NudgeAtNeg = On(AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_AT_NEG);
        m.NudgeLeftPos = On(AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_LEFT_POS); m.NudgeLeftNeg = On(AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_LEFT_NEG);
        m.NudgeUpPos = On(AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_UP_POS); m.NudgeUpNeg = On(AgentManager.ControlFlags.AGENT_CONTROL_NUDGE_UP_NEG);
        m.Stop = On(AgentManager.ControlFlags.AGENT_CONTROL_STOP);
    }

    /// <summary>The walker's stop (never blocks): legacy sim autopilot re-aimed at her spot if one is set, then STOP held for
    /// WalkStopHoldMs and released (a newer stop takes over the release).</summary>
    static void WalkStopNow(string why)
    {
        NoteOwnWalk();   // the momentum after my own stop is not a collar pull (LeashPull.cs)
        try
        {
            if (serverPilotOn)
            {
                serverPilotOn = false;
                var sim = client.Network.CurrentSim; var here = StopReaimPoint(client.Self.SimPosition, client.Self.Velocity, SelfPosLagS(Volatile.Read(ref selfPosStampMs), Environment.TickCount64));
                if (sim != null) { Utils.LongToUInts(sim.Handle, out var rx, out var ry); client.Self.AutoPilot(here.X + (double)rx, here.Y + (double)ry, here.Z); }
            }
            var m = client.Self.Movement;
            WalkApplyFlags(WalkStopFlags(m.AgentControls, hold: true)); m.SendUpdate(true);
            int gen = Interlocked.Increment(ref walkStopGen);
            _ = Task.Run(async () =>
            {
                await Task.Delay(Jitter.Of(WalkStopHoldMs));
                if (gen != Volatile.Read(ref walkStopGen)) return;
                var mm = client.Self.Movement;
                WalkApplyFlags(WalkStopFlags(mm.AgentControls, hold: false)); mm.SendUpdate(true);
            });
            walkLastStop = $"{DateTime.Now:HH:mm:ss} {why}";
        }
        catch (Exception ex) { Log("walk", $"stop ({why}) failed: {ex.GetBaseException().Message}"); }
    }
    static string walkLastStop = "none";

    /// <summary>WalkStopNow and wait until STOP has been released (the next movement must not be swallowed by it).</summary>
    static async Task WalkStopHard(string why)
    {
        WalkStopNow(why);
        await Task.Delay(Jitter.Of(WalkStopHoldMs + 30));
    }

    internal const float WalkCoastPerMps = 0.7f, WalkCoastMaxM = 2.5f;
    // pure (tested, §3 2026-12-11): where a FINAL leg's stop must fire so the coast after it lands her at the
    // caller's tolerance instead of through it. The walker's stop (autopilot re-aimed at her spot +
    // AGENT_CONTROL_STOP) does not brake instantly: live she coasted ~1.2 m at ~2.2 m/s walk (2026-12-11
    // 11:40 — the stop fired 1.4 m short of David and she bumped him) and ~2.3 m at ~3.1 m/s (10:38) —
    // about 0.7 s of travel at her current speed, capped at WalkCoastMaxM.
    internal static float FinalStopTriggerM(float tol, float speedMps) =>
        tol + Math.Clamp(WalkCoastPerMps * MathF.Max(0f, speedMps), 0f, WalkCoastMaxM);

    internal const float StopReaimLagS = 0.5f;
    static long selfPosStampMs;   // TickCount64 when the current SimPosition sample arrived (0 = none seen yet); Volatile.Read/Write only

    /// <summary>Stamp the arrival of her own position samples (the same TerseObjectUpdate/AvatarUpdate stream
    /// Crossing.cs timelines): the age of the sample WalkStopNow reads is what its re-aim may project by.</summary>
    static void HookWalkStop()
    {
        client.Objects.TerseObjectUpdate += (s, e) =>
        {
            try { if (e.Update.Avatar && e.Prim != null && e.Prim.ID == client.Self.AgentID && e.Simulator == client.Network.CurrentSim) Volatile.Write(ref selfPosStampMs, Environment.TickCount64); } catch { }
        };
        client.Objects.AvatarUpdate += (s, e) =>
        {
            try { if (e.Avatar != null && e.Avatar.ID == client.Self.AgentID && e.Simulator == client.Network.CurrentSim) Volatile.Write(ref selfPosStampMs, Environment.TickCount64); } catch { }
        };
    }

    // pure (tested): the age of the current SimPosition sample, from its receipt stamp. No stamp (or a
    // skewed clock) reads as 0 — while she walks, updates stream at the 0.1-0.5 s cadence, so a moving
    // stop always has a fresh stamp; a stamp-less stop is a standing one, whose re-aim is her exact
    // spot at any age (velocity ~0 in StopReaimPoint).
    internal static float SelfPosLagS(long stampMs, long nowMs) => stampMs <= 0 || nowMs < stampMs ? 0f : (nowMs - stampMs) / 1000f;

    // pure (tested, 021 + 024 2026-12-11): where WalkStopNow re-aims the legacy sim autopilot. The client's
    // SimPosition lags the sim's own position by the object-update cadence (0.1-0.5 s, ClientPilot.cs),
    // so at walk/run speed her spot as the client knows it is already BEHIND the avatar the sim is
    // steering: re-aiming there turns her back toward it in the window before the STOP update cancels
    // the autopilot (live 2026-12-11 14:52, 021: a brief turn-around at the come-here stop, and the hard
    // brake scattered the stop out to 2.91 m). PR #553 projected by the WORST-CASE lag (0.5 s) every
    // time; live 2026-12-11 15:44 (024) that handed the still-live autopilot a drive target up to ~1 m
    // ahead of her true spot and she drove to 0.90 m from David and bumped him. So project by the
    // sample's MEASURED age instead (SelfPosLagS): pos + vel * age is her best-estimate true spot —
    // never meaningfully behind it, never a drive target ahead of it. The age clamps at the documented
    // cadence ceiling, so a stalled update stream can never project further than #553 did; the coast
    // cap still applies. The one unmeasurable residue is the sim->client transit inside the sample's
    // age (tens of ms — centimetres at walk speed, vs the ~1.35 m errors of both earlier versions).
    // A standing avatar's re-aim is her exact spot, as before.
    internal static Vector3 StopReaimPoint(Vector3 pos, Vector3 vel, float lagS)
    {
        var v = new Vector2(vel.X, vel.Y); float sp = v.Length();
        if (sp < 0.01f) return pos;
        var d = v / sp * MathF.Min(Math.Clamp(lagS, 0f, StopReaimLagS) * sp, WalkCoastMaxM);
        return new Vector3(pos.X + d.X, pos.Y + d.Y, pos.Z);
    }

    // pure (tested, §3 2026-12-11): when a stop's drift check escalates to the forward-key autopilot cancel.
    // The last resort for ordinary stops (the second failed check) — but on a final (Soft) arrival it fires
    // at the FIRST still-moving check: in both live bumps the coast was already over before the old ladder
    // reached the cancel, and at 10:38 the cancel was the only thing that halted her at 3.2 m/s.
    internal static bool StopEscalatesToCancel(WalkStop mode, int attempt) =>
        attempt >= 2 || (mode == WalkStop.Soft && attempt >= 1);

    static async Task WalkArriveStop(WalkStop mode, string label, CancellationToken ct)
    {
        if (mode == WalkStop.Chain) return;
        WalkStopNow($"leg {label} end");
        if (mode == WalkStop.Cancel) return;
        // checked: still drifting after the STOP -> once more, then (last resort, logged) the forward-key cancel + STOP.
        // A final (Soft) arrival escalates at the first failed check (StopEscalatesToCancel): the coast
        // that bumped David was over before the old two-check ladder reached the cancel.
        var here = client.Self.SimPosition;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            await Task.Delay(Jitter.Of(700), ct);
            var now = client.Self.SimPosition; var vel = client.Self.Velocity;
            if (WalkSettled(HDist(here, now), new Vector2(vel.X, vel.Y).Length())) return;
            bool cancel = StopEscalatesToCancel(mode, attempt);
            Log("walk", $"leg {label}: still moving after the stop ({HDist(here, now):F1} m, {new Vector2(vel.X, vel.Y).Length():F1} m/s), stop {attempt + 1}{(cancel ? " with the forward-key autopilot cancel" : "")}");
            here = now;
            if (cancel) { try { client.Self.AutoPilotCancel(); } catch { } }
            WalkStopNow($"leg {label} end, again");
        }
    }

    internal const float WalkSettledMoveM = 0.3f, WalkSettledSpeedMps = 0.25f;
    // pure (tested): stopped = barely moved since the stop and (almost) no horizontal velocity
    internal static bool WalkSettled(float movedM, float horizSpeedMps) => movedM <= WalkSettledMoveM && horizSpeedMps <= WalkSettledSpeedMps;

    // pure (tested): a precise leg that stalled short of its tolerance must finish the last metre instead of calling it arrived
    internal static bool ShortLegNeedsFinish(bool precise, float dist, float tol) => precise && dist > tol;

    // pure (tested): has the final approach reached the spot? within tol, or just past it along the approach (the stop overshot a little)
    internal static bool FinalApproachReached(Vector3 from, Vector3 to, Vector3 now, float tol)
    {
        if (HDist(now, to) <= tol) return true;
        float dx = to.X - from.X, dy = to.Y - from.Y, l2 = dx * dx + dy * dy;
        if (l2 < 1e-4f) return false;
        float t = ((now.X - from.X) * dx + (now.Y - from.Y) * dy) / l2;
        return t >= 1f && HDist(now, to) <= tol + 0.15f;
    }

    // the last metre of a precise leg: aim the autopilot THROUGH the spot (StandStepOff.cs StandOffAim: up to 1.2 m past it, only where
    // the floor is clear of walls on the nav grid and of furniture) so its stop distance lands on the spot; cancel on arrival; then short
    // pulses of her own forward walk control. Never a teleport.
    static async Task<bool> FinishShortLeg(Vector3 target, float tol, string label, CancellationToken ct)
    {
        var g = NavGridHere();
        Func<float, float, bool> blocked = g == null ? null : (x, y) => { if (!g.Contains(x, y)) return false; var (i, j) = g.IJ(x, y); return g.At(i, j) != 0; };
        var boxes = InPeronaut ? HomeFootprints() : new List<FurnitureBox>();
        Func<Vector3, bool> clearAt = q => InFurnitureMargin(q, boxes, ClearBodyMargin) == null && !(blocked?.Invoke(q.X, q.Y) ?? false);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var from = client.Self.SimPosition;
            if (HDist(from, target) <= tol) break;
            var aim = StandOffAim(from, target, clearAt);
            AutoPilotTo(aim);
            var t0 = DateTime.Now; var now = from;
            while ((DateTime.Now - t0).TotalSeconds < 6)
            {
                await Task.Delay(Jitter.Of(100), ct);
                now = client.Self.SimPosition;
                if (FinalApproachReached(from, target, now, tol)) break;
            }
            WalkStopNow($"leg {label} final approach");
            await SimPace.Settle(300, ct); now = client.Self.SimPosition;
            Log("walk", $"leg {label}: final approach {attempt} aimed {V(aim)}: {V(from)} -> {V(now)}, {HDist(now, target):F2} m from the spot");
            if (HDist(now, target) <= tol + 0.15f) return true;
        }
        var m = client.Self.Movement;
        for (int i = 0; i < 6 && HDist(client.Self.SimPosition, target) > tol; i++)
        {
            try { m.TurnToward(new Vector3(target.X, target.Y, client.Self.SimPosition.Z)); } catch { }
            m.AtPos = true; m.SendUpdate(true); await Task.Delay(Jitter.Of(250), ct);
            m.AtPos = false; m.SendUpdate(true); await Task.Delay(Jitter.Of(200), ct);
        }
        var end = client.Self.SimPosition; bool ok = HDist(end, target) <= tol + 0.15f;
        Log("walk", $"leg {label}: after nudging at {V(end)}, {HDist(end, target):F2} m from the spot: {(ok ? "arrived" : "NOT reached")}");
        return ok;
    }

    static bool AutoPilotTo(Vector3 p)
    {
        // WalkStandDoors.cs (14:22 Dec 7): the old sync IdlePoseExitBeforeMove gave up after 8 s while the AO ground-sit exit took ~13 s, so the
        // autopilot went out while she was still getting up. Now the exit runs in the background and no autopilot is sent until it is done;
        // the async walk starters have already awaited it (StandReadyBeforeWalk), so this only catches the sync senders (follow).
        if (!IdleExitClearForMove("autopilot")) return false;
        Utils.LongToUInts(client.Network.CurrentSim.Handle, out var rx, out var ry);
        client.Self.AutoPilot(p.X + (double)rx, p.Y + (double)ry, p.Z);
        serverPilotOn = true; NoteOwnWalk();
        if (xline.Active && client.Network.CurrentSim?.Name == xline.To) XMark("autopilot_reissued");   // Crossing.cs timeline
        return true;
    }

    static float? Ground(float x, float y)
    {
        var sim = client.Network.CurrentSim;
        if (sim != null && x >= 0 && y >= 0 && x < 256 && y < 256 && sim.TerrainHeightAtPoint((int)x, (int)y, out var h)) return h;
        return null;
    }

    internal const float WalkRecoveryDropMaxM = 3f;
    // pure (tested, §3 addendum 2026-12-11): may a stuck recovery take a side-offset detour to a point whose
    // ground (terrain) is known? Only when it is not a big drop below her. The check is terrain-only on
    // purpose: under a prim deck (a bridge, a walkway) the terrain IS the riverbed far below, so on a
    // structure every lateral detour reads as a drop and is refused — she backs off and re-aims at the
    // target along the structure instead of sidestepping off it (live 2026-12-11 11:53, Galatea's 016:
    // the +2 m offset aimed her off the Xaara bridge into the water). On open terrain the detour point's
    // height is real, so ordinary slope detours (the Morris hill recoveries) pass as before. Unknown
    // ground (off-region, unloaded) allows the detour, as today.
    internal static bool RecoveryDetourOk(float? groundAtDetour, float herZ) =>
        groundAtDetour is not float g || g >= herZ - WalkRecoveryDropMaxM;

    static async Task EnsureStandingForWalk(CancellationToken ct)
    {
        if (client.Self.SittingOn != 0)
        {
            Interlocked.Increment(ref sitGen);
            StandFaceFirst();
            Log("walk", "standing up to walk (AO is re-worn by the seat-off rule)");
            await UntilStood(3000, ct);
            await SimPace.Settle(1500, ct);
        }
        if (client.Self.Movement.AlwaysRun) client.Self.Movement.AlwaysRun = false;
        if (client.Self.Movement.Fly) { client.Self.Movement.Fly = false; client.Self.Movement.SendUpdate(true); }
    }

    // one leg with stuck recovery; true = arrived within tol (horizontal)
    // navMode (NavPlan.cs): give up after 2 recoveries so the planner re-plans instead of side-stepping into walls
    // precise (2026-11-09): the caller needs her ON the spot (change spot, stand-out clear spot, corridor centre line). A stall
    // inside the autopilot's ~1 m stop distance is then not "arrived": FinishShortLeg aims through the spot and nudges.
    static async Task<bool> WalkLeg(Vector3 target, float tol, string label, CancellationToken ct, bool navMode = false, bool precise = false, WalkStop stop = WalkStop.Cancel)
    {
        var start = client.Self.SimPosition;
        Log("walk", $"leg {label}: {V(start)} -> {V(target)} ({HDist(start, target):F1} m)");
        int recoveries = 0; bool flew = false, doorTried = false, unfrozeTried = false; Vector3? firstStuckAt = null;
        var legStart = DateTime.Now; var legT0 = DateTime.Now; var lastPush = DateTime.MinValue;
        Vector3 goal = target;
        await StandReadyBeforeWalk($"leg {label}", ct);            // WalkStandDoors.cs
        await DoorsBeforeFirstStep($"leg {label}", target, ct);    // WalkStandDoors.cs: a closed door just ahead is re-opened before the first step
        // face the goal before the first step (task 2, live 2026-12-10 11:50: she started the walk back north
        // without turning around first). Follow.cs / RouteNav.cs keep BodyRotation in step with the autopilot
        // the same way; the leg start never did.
        var p0 = client.Self.SimPosition;
        if (HDist(p0, goal) > 0.5f) { try { client.Self.Movement.TurnToward(new Vector3(goal.X, goal.Y, p0.Z)); } catch { } }
        AutoPilotTo(goal);
        var hist = new Queue<(DateTime t, Vector3 p)>();
        ulong frame = client.Network.CurrentSim?.Handle ?? 0;   // target/goal are local to this region (Neighbors.cs)
        if (!SimGeo.InRegion(target)) Log("walk", $"leg {label}: target is across the {SimGeo.ExitBorder(start, target) ?? SimGeo.Dir(frame, SimGeo.HandleAt(frame, target))} border ({V(target)} in {client.Network.CurrentSim?.Name}'s frame)");
        while (true)
        {
            // Crossing.cs (fast): wake on a region change, and don't wait at all when it already happened (a border push
            // returns right after the new region took her: live 10:04:43, the autopilot came 0.5 s late)
            if (!FastCrossing) await SimPace.Settle(500, ct);
            else if ((client.Network.CurrentSim?.Handle ?? 0) == frame) await Task.WhenAny(Task.Delay(Jitter.Of(500), ct), RegionChangedSignal);
            ct.ThrowIfCancellationRequested();
            // border crossing (Neighbors.cs): wait while the region hands her over, then re-express target/goal in the new
            // region's frame and re-issue the autopilot (the sim-side autopilot does not survive the hand-over)
            var curH = client.Network.CurrentSim?.Handle ?? 0;
            if (WaitForCrossing(crossing.State, curH, frame)) { hist.Clear(); legStart = legStart.AddSeconds(0.5); walkState = $"leg {label}: crossing a region border"; continue; }
            if (curH != 0 && frame != 0 && curH != frame)
            {
                if (!SimGeo.Adjacent(frame, curH)) { WalkStopNow("walk"); Log("walk", $"leg {label}: region changed to non-adjacent {client.Network.CurrentSim?.Name} (teleport?): stopped"); return false; }
                var shift = SimGeo.Offset(curH, frame);
                target += shift; goal += shift; frame = curH; hist.Clear(); legStart = DateTime.Now.AddSeconds(-10);
                Log("walk", $"leg {label}: crossed into {client.Network.CurrentSim?.Name} at {V(client.Self.SimPosition)}; target now {V(target)}");
                await WaitHandedOver(ct);   // Crossing.cs: fast = until the new region has her (was a fixed 1 s)
                var hereC = client.Self.SimPosition;
                // task 1 (2026-12-10): an inner piece whose target she has already carried past counts as done;
                // re-aiming at it turned her back to the border line (live Dec 7, 17:20-17:22)
                if (stop == WalkStop.Chain && TargetPassedAfterCrossing(hereC, goal, shift))
                {
                    Log("walk", $"leg {label}: piece target {V(goal)} is already behind her at {V(hereC)} after the crossing: piece done, not re-aiming back at it");
                    return true;
                }
                // already within arrival reach: no re-issue (the loop's arrival check below finishes the leg)
                if (!WalkCloseEnough(HDist(hereC, goal), MathF.Abs(hereC.Z - goal.Z), tol)) AutoPilotTo(goal);
                continue;
            }
            var p = client.Self.SimPosition;
            if (SimGeo.NeedsPush(p, target) && crossing.State == CrossingWatch.Phase.Idle && (DateTime.Now - lastPush).TotalSeconds > 8)
            {   // the sim's autopilot stops at the border: cross it with her own controls (Neighbors.cs)
                lastPush = DateTime.Now; hist.Clear();
                await PushAcrossBorder(target, $"leg {label}", ct);
                continue;   // the frame shift above re-aims the autopilot in the new region
            }
            KeepGrounded();
            if (navTrack && (++trackTick % 3) == 0) Log("navpos", V(p));
            walkState = $"leg {label}: at {V(p)}, {HDist(p, target):F1} m to go";
            if (!AoStateNow().active) { await Task.Delay(Jitter.Of(1000), ct); if (!AoStateNow().active) { WalkStopNow("walk"); AoLog($"walk leg {label}: AO DROPPED mid-walk at {V(p)} ({AoStateNow().why}): stopped"); if (!await AoRestore("dropped mid-walk (walk_path)", ct)) { Log("walk", $"leg {label}: stopped, AO not active; staying put"); return false; } AutoPilotTo(goal); hist.Clear(); legStart = legStart.AddSeconds(30); continue; } }
            // §3: a final leg's stop fires early by the expected coast at her current speed (FinalStopTriggerM),
            // so the coast lands her AT the tolerance — the come-here standoff — not through it into David
            float arriveTol = stop == WalkStop.Soft && !flew
                ? FinalStopTriggerM(tol, new Vector2(client.Self.Velocity.X, client.Self.Velocity.Y).Length())
                : tol;
            if (WalkCloseEnough(HDist(p, target), MathF.Abs(p.Z - target.Z), arriveTol))
            {
                await WalkArriveStop(flew ? WalkStop.Cancel : stop, label, ct);
                if (flew) { client.Self.Movement.Fly = false; client.Self.Movement.SendUpdate(true); Log("walk", "fly off (landed)"); }
                Log("walk", $"leg {label}: arrived at {V(p)} in {(DateTime.Now - legT0).TotalSeconds:F0} s{(recoveries > 0 ? $" after {recoveries} recoveries" : "")}");
                return true;
            }
            if (goal != target && HDist(p, goal) <= 0.8f) { goal = target; AutoPilotTo(goal); hist.Clear(); continue; } // detour point reached -> resume
            var nowH = DateTime.Now;
            hist.Enqueue((nowH, p));
            while (hist.Count > 0 && (nowH - hist.Peek().t).TotalSeconds > WalkNoProgressS + 0.5) hist.Dequeue();
            (DateTime t, Vector3 pos)? oldestAt(float sec)
            {
                (DateTime t, Vector3 pos)? hit = null;
                foreach (var h in hist) { if ((nowH - h.t).TotalSeconds >= sec) hit = h; else break; }
                return hit;
            }
            var still2 = oldestAt(WalkArrivedStillS);
            float moved2 = still2 is { } s2 ? HDist(s2.pos, p) : float.MaxValue;
            float stillS = still2 is { } s2b ? (float)(nowH - s2b.t).TotalSeconds : 0;
            // within ~1.5 m horizontally and not moving for ~2 s: arrived (z is ignored). Precise legs still finish the last metre.
            if (still2 != null && WalkArrivedStill(HDist(p, target), stillS, moved2))
            {
                if (ShortLegNeedsFinish(precise, HDist(p, target), tol))
                {
                    await WalkStopHard($"leg {label} short");
                    Log("walk", $"leg {label}: still at {V(p)} {HDist(p, target):F1} m short for {stillS:F1} s; finishing the last metre");
                    return await FinishShortLeg(target, tol, label, ct);
                }
                await WalkArriveStop(flew ? WalkStop.Cancel : stop, label, ct);
                if (flew) { client.Self.Movement.Fly = false; client.Self.Movement.SendUpdate(true); Log("walk", "fly off (landed)"); }
                Log("walk", $"leg {label}: arrived at {V(p)} ({HDist(p, target):F1} m horizontally, still {stillS:F1} s; z is not required) in {(DateTime.Now - legT0).TotalSeconds:F0} s");
                return true;
            }
            var still3 = oldestAt(3f);
            bool stuck = still3 != null && WalkHorizStuck(HDist(still3.Value.pos, p), (float)(nowH - still3.Value.t).TotalSeconds);
            var still4 = oldestAt(WalkNoProgressS);
            bool noProgress = !stuck && still4 != null && WalkNoProgress(HDist(still4.Value.pos, goal), HDist(p, goal), (float)(nowH - still4.Value.t).TotalSeconds);
            if (noProgress) Log("walk", $"leg {label}: no progress at {V(p)}: {HDist(still4.Value.pos, goal):F1} -> {HDist(p, goal):F1} m to the goal in {(nowH - still4.Value.t).TotalSeconds:F1} s (moving but not getting closer: slope or obstacle)");
            stuck |= noProgress;
            if ((DateTime.Now - legStart).TotalSeconds > 90) { WalkStopNow("walk"); Log("walk", $"leg {label}: timeout at {V(p)}"); return false; }
            if (!stuck) continue;
            hist.Clear();
            // the sim's autopilot stops about 1 m short of its goal when it starts slow and close (live 12:27: twice exactly
            // 1.0 m from a leg end just past a border, read as STUCK -> 3-6 s of recovery): that is arrived
            if (goal == target && HDist(p, target) <= AutopilotStopSlack(tol))
            {
                bool finish = ShortLegNeedsFinish(precise, HDist(p, target), tol);
                if (finish || flew) await WalkStopHard($"leg {label} end"); else await WalkArriveStop(stop, label, ct);
                if (finish)
                {   // 2026-11-09 14:46 tub: 3 legs each "arrived" 1.0 m short, the change spot check (0.8 m) failed, seat skipped 30 min
                    Log("walk", $"leg {label}: stalled at {V(p)} {HDist(p, target):F1} m short (the autopilot's stop distance); finishing the last metre");
                    return await FinishShortLeg(target, tol, label, ct);
                }
                Log("walk", $"leg {label}: arrived at {V(p)} ({HDist(p, target):F1} m short: the autopilot's stop distance) in {(DateTime.Now - legT0).TotalSeconds:F0} s");
                return true;
            }
            if (!doorTried && !flew)
            {   // 2026-10-05: stuck near a door/gate -> the door sequence first (Doors.cs DoorUnstick), once per leg
                doorTried = true; await WalkStopHard($"leg {label} door");
                var dr = await DoorUnstick(null, target, 3f, $"walk {label}", ct);
                if (dr != null)
                {
                    Log("walk", $"leg {label}: stuck at a door -> {dr}");
                    legStart = DateTime.Now; goal = target; AutoPilotTo(goal); hist.Clear();
                    if (!dr.Contains("FAILED")) continue;
                }
            }
            // frozen by the region right after a crossing (live 10:11:25 and 10:25:13 at Ahern <12.2,2.2>: no move at all,
            // in any direction, until a teleport or relog): an in-place hop gets the region to take her properly
            if (!unfrozeTried && LooksFrozenAfterCrossing((DateTime.Now - lastCrossingAt).TotalSeconds, firstStuckAt is Vector3 f0 ? Vector3.Distance(f0, p) : float.MaxValue, recoveries))
            {
                unfrozeTried = true; await WalkStopHard($"leg {label} unfreeze");
                Log("walk", $"leg {label}: frozen at {V(p)} since the crossing {(DateTime.Now - lastCrossingAt).TotalSeconds:F0} s ago -> in-place teleport to unfreeze");
                var un = await UnfreezeHop(p);
                Log("walk", $"leg {label}: unfreeze hop: {un}; now at {V(client.Self.SimPosition)}");
                AutoPilotTo(goal); hist.Clear(); legStart = DateTime.Now; continue;
            }
            firstStuckAt ??= p;
            recoveries++;
            var dir = new Vector3(target.X - p.X, target.Y - p.Y, 0); if (dir.Length() < 0.01f) dir = Vector3.UnitX; dir = Vector3.Normalize(dir);
            var side = new Vector3(-dir.Y, dir.X, 0);
            if (navMode && recoveries > 2) { WalkStopNow("walk"); Log("walk", $"leg {label}: STUCK at {V(p)} after 2 recoveries (nav: re-plan)"); return false; }
            if (recoveries <= 4)
            {
                float off = (recoveries <= 2 ? 2f : 4f) * (recoveries % 2 == 1 ? 1 : -1);
                var back = p - dir * 1.5f;
                Log("walk", $"leg {label}: STUCK at {V(p)} (no progress 3 s) -> back off to {V(back)}, then side offset {off:+0;-0} m");
                await WalkStopHard($"leg {label} back off"); AutoPilotTo(back);
                await SimPace.Until(() => Vector3.Distance(client.Self.SimPosition, back) <= 0.6f, 3000, ct);   // ends when she is back
                var gp = client.Self.SimPosition + side * off + dir * 2f;
                // §3 addendum (016): the detour point was never checked against the ground — on the Xaara
                // bridge (live 2026-12-11 11:53) it was over the river, she walked off the deck into the
                // water, and every later recovery started from a worse spot. Refuse a detour over a big
                // drop (RecoveryDetourOk): back off (done above) and re-aim at the target instead.
                if (RecoveryDetourOk(Ground(gp.X, gp.Y), p.Z))
                {
                    goal = new Vector3(gp.X, gp.Y, target.Z);
                }
                else
                {
                    Log("walk", $"leg {label}: side offset {off:+0;-0} m refused — no ground near her height under {V(gp)} (structure edge?); re-aiming at the target");
                    goal = target;
                }
                AutoPilotTo(goal);
                continue;
            }
            if (recoveries == 5 && !flew && !FlyAllowed) { WalkStopNow("walk"); Log("walk", $"leg {label}: giving up at {V(p)} after {recoveries - 1} recoveries (nofly on: no fly hop)"); return false; }
            if (recoveries == 5 && !flew)
            {
                flew = true;
                Log("walk", $"leg {label}: still stuck at {V(p)} -> brief FLY hop over the obstacle (logged exception to walk-only)");
                client.Self.Movement.Fly = true; client.Self.Movement.SendUpdate(true);
                goal = new Vector3(p.X + dir.X * 3f, p.Y + dir.Y * 3f, Math.Max(p.Z, target.Z) + 2.5f);
                AutoPilotTo(goal);
                await Task.Delay(Jitter.Of(3000), ct);
                client.Self.Movement.Fly = false; client.Self.Movement.SendUpdate(true);
                Log("walk", $"fly off at {V(client.Self.SimPosition)}");
                goal = target; AutoPilotTo(goal);
                continue;
            }
            WalkStopNow("walk");
            Log("walk", $"leg {label}: giving up at {V(p)} after {recoveries} recoveries");
            return false;
        }
    }

    static async Task<bool> WalkPath(List<Vector3> pts, CancellationToken ct, float lastTol = 1.0f, bool giveUpOnStall = false)
    {
        await StandReadyBeforeWalk("walk_path", ct);   // WalkStandDoors.cs: before any door is opened
        var aoRefuse = await AoGuardBeforeWalk("walk_path", ct);
        if (aoRefuse != null) { Log("walk", "REFUSED - " + aoRefuse); walkState = "refused: " + aoRefuse; return false; }
        pts = pts.ToList();   // waypoints are local to the region she starts in; re-expressed after a border crossing
        ulong pf = client.Network.CurrentSim?.Handle ?? 0;
        for (int i = 0; i < pts.Count; i++)
        {
            // split long legs into <= WalkSubLegMaxM pieces so the autopilot can't wander far off a bad line
            var from = client.Self.SimPosition; var to = pts[i];
            int n = SubLegPiecesLeft(HDist(from, to));
            for (int k = 1; ; k++)
            {
                var ch = client.Network.CurrentSim?.Handle ?? 0;
                if (ch != 0 && pf != 0 && ch != pf && SimGeo.Adjacent(pf, ch))
                {   // Neighbors.cs: a leg crossed a border: move every remaining point into the new region's frame
                    var sh = SimGeo.Offset(ch, pf);
                    for (int j = 0; j < pts.Count; j++) pts[j] += sh;
                    from = client.Self.SimPosition; to += sh; pf = ch;
                }
                int left = SubLegPiecesLeft(HDist(from, to));
                bool lastPiece = left == 1 || k >= n + 3;   // the cap only guards against a leg that keeps ending short
                var sub = lastPiece ? to : NextSubLegPoint(from, to, left);
                bool last = i == pts.Count - 1 && lastPiece;
                // Proactive door open on nav grids (same as route walk / nav): touch closed leaves, go through fast
                var ng = NavGridFor(client.Network.CurrentSim?.Name, from, sub);
                if (ng != null)
                {
                    var doors = DoorsForCrossing(ng, V2(from), V2(sub));
                    if (doors.Count > 0)
                    {   // a door within DoorPreOpenM of where she stands is opened before the first step of the leg (wait for a leaf)
                        float near = doors.Min(dd => Vector2.Distance(V2(from), new Vector2(dd.Center.X, dd.Center.Y)));
                        await EnsureDoorsOpen(doors, ct, near <= DoorPreOpenM ? DoorPreOpenWaitFor(near) : 0);
                    }
                }
                if (!await WalkLeg(sub, last ? lastTol : 1.0f, $"{i + 1}/{pts.Count}{(n > 1 ? $".{k}" : "")}", ct, navMode: giveUpOnStall, stop: WalkPieceStop(last))) return false;
                from = client.Self.SimPosition;
                if (lastPiece) break;
            }
        }
        return true;
    }

    static Avatar FindAvatar(string who)
    {
        var sim = client.Network.CurrentSim; who = who.Trim().Trim('"');
        UUID.TryParse(who, out var id);
        return sim?.ObjectsAvatars.Values.FirstOrDefault(a => a != null && (a.ID == id || string.Equals(a.Name, who, StringComparison.OrdinalIgnoreCase)
            || (a.Name ?? "").StartsWith(who + " ", StringComparison.OrdinalIgnoreCase)));
    }

    // an avatar by name/uuid in her region or (Neighbors.cs) a connected neighbor: position in the current region's frame
    static (Avatar av, Vector3 pos)? FindAvatarPos(string who)
    {
        var sim = client.Network.CurrentSim; var a = FindAvatar(who);
        if (a != null && sim != null && (a.ParentID == 0 || sim.ObjectsPrimitives.ContainsKey(a.ParentID))) return (a, PositionHelper.GetAvatarPosition(sim, a));
        who = who.Trim().Trim('"'); UUID.TryParse(who, out var id);
        foreach (var (s, off) in ViewSims().Skip(1))
        {
            var b = s.ObjectsAvatars.Values.FirstOrDefault(x => x != null && (x.ID == id || string.Equals(x.Name, who, StringComparison.OrdinalIgnoreCase) || (x.Name ?? "").StartsWith(who + " ", StringComparison.OrdinalIgnoreCase)));
            if (b != null && (b.ParentID == 0 || s.ObjectsPrimitives.ContainsKey(b.ParentID))) return (b, PositionHelper.GetAvatarPosition(s, b) + off);
        }
        return a != null && sim != null ? (a, PositionHelper.GetAvatarPosition(sim, a)) : null;
    }

    static string StartWalk(string what, Func<CancellationToken, Task<string>> job, bool? fly = null)
    {
        var refused = MoverClaim(MoverKind.Walk, what);   // Movers.cs: one mover at a time (stops a running walk too)
        if (refused != null) return refused;
        if (walkTask != null && !walkTask.IsCompleted) return "a walk is already running (walk_stop first)";
        walkCts = new CancellationTokenSource(Jitter.Of(TimeSpan.FromMinutes(10)));
        var ct = walkCts.Token;
        walkState = what + ": starting";
        walkTask = Task.Run(async () =>
        {
            moverSelf.Value = MoverKind.Walk;
            walkFlyOverride = fly;
            try { var r = await job(ct); walkState = $"done: {r}"; Log("walk", $"{what} finished: {r}"); }
            catch (OperationCanceledException) { WalkStopNow("walk"); walkState = "cancelled"; Log("walk", $"{what} cancelled"); }
            catch (Exception ex) { WalkStopNow("walk"); walkState = "error: " + ex.GetBaseException().Message; Log("walk", $"{what} error: {ex.GetBaseException().Message}"); }
            finally { walkFlyOverride = null; }
        });
        return $"{what} started (watch [walk] lines; 'walk_status' / 'walk_stop')";
    }

    static readonly string[] SeatWords = { "pillow", "cushion", "zafu", "zabuton", "seat", "mat", "bench", "chair", "stool", "pouf" };

    static async Task<(Primitive p, float d)?> FindFreeSeatNear(Vector3 at, float radius, ICollection<UUID> exclude = null)
    {
        var sim = Sim; var sit = Sitters(sim);
        var cands = sim.ObjectsPrimitives.Values.Where(p => p != null && p.ParentID == 0 && p.PrimData.PCode == PCode.Prim && HDist(p.Position, at) <= radius && Math.Abs(p.Position.Z - at.Z) < 2.5f).ToList();
        await EnsureProperties(sim, cands);
        var free = cands.Where(p => !sit.ContainsKey(p.LocalID) && (exclude == null || !exclude.Contains(p.ID)) && IsRealSeatName(p.Properties?.Name))   // SitFixes.cs: no parasol / table parts
            .Select(p => (p, d: HDist(p.Position, at))).OrderBy(t => t.d).ToList();
        return free.Count > 0 ? free[0] : null;
    }

    static async Task<string> NavCmds(string cmd, string rest, string[] a)
    {
        bool? flyFlag = null;
        if (cmd is "walk_path" or "goto_avatar" or "sit_near" or "walk_to") { rest = TakeFlyFlag(rest, out flyFlag); a = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries); }
        switch (cmd)
        {
            case "walk_status": return walkState;
            case "walk_stop": if (WanderOn) StopWander("walk_stop"); walkCts?.Cancel(); WalkStopNow("walk"); return "stop sent";
            case "terrain":
                if (a.Length == 2 && F(a[0], out var tx) && F(a[1], out var ty)) { var g = Ground(tx, ty); return g.HasValue ? $"ground at {tx},{ty}: {g.Value:F2}" : "no terrain data for that point"; }
                return "usage: terrain <x> <y>";
            case "map":
            {
                float r = 12; var me = client.Self.SimPosition; var c = me;
                if (a.Length >= 1 && F(a[0], out var rr)) r = rr;
                if (a.Length >= 3 && F(a[1], out var cx) && F(a[2], out var cy)) c = new Vector3(cx, cy, me.Z);
                var sim = Sim;
                var ps = sim.ObjectsPrimitives.Values.Where(p => p != null && p.ParentID == 0 && p.PrimData.PCode == PCode.Prim && HDist(p.Position, c) <= r).OrderBy(p => HDist(p.Position, c)).Take(250).ToList();
                await EnsureProperties(sim, ps);
                var sb = new StringBuilder($"root objects within {r} m of {V(c)} (ground there {Ground(c.X, c.Y)?.ToString("F1") ?? "?"}):\n");
                foreach (var p in ps)
                {
                    p.Rotation.GetEulerAngles(out var rx, out var ry, out var rz);
                    sb.AppendLine($"  {V(p.Position)} size {p.Scale.X:F1}x{p.Scale.Y:F1}x{p.Scale.Z:F1} rotZ {rz * 180 / MathF.PI:F0} {(((p.Flags & PrimFlags.Phantom) != 0) ? "PHANTOM " : "")}'{p.Properties?.Name}' {p.ID}");
                }
                return sb.ToString();
            }
            case "walk_to":
            {   // walk_to [<region>] <x> <y> [z]: teleport-free walk, also into a neighbor region (Neighbors.cs)
                var (tgt, err) = ParseWalkTo(a);
                if (err != null) return err;
                var t = tgt.Value; var me0 = client.Self.SimPosition;
                return StartWalk($"walk_to {V(t)}{(SimGeo.InRegion(t) ? "" : $" (across the {SimGeo.ExitBorder(me0, t)} border)")} {HDist(me0, t):F0} m",
                    async ct => await WalkPath(new() { t }, ct) ? $"arrived at {V(client.Self.SimPosition)} in {client.Network.CurrentSim?.Name}" : $"stopped at {V(client.Self.SimPosition)} in {client.Network.CurrentSim?.Name}", flyFlag);
            }
            case "walk_path":
            {
                var pts = new List<Vector3>();
                foreach (var seg in rest.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var f = seg.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length < 2 || !F(f[0], out var x) || !F(f[1], out var y)) return $"bad waypoint '{seg}' (use x,y,z;x,y,z)";
                    float z = f.Length > 2 && F(f[2], out var zz) ? zz : (GroundAny(x, y) ?? client.Self.SimPosition.Z);   // x/y may be across a border (Neighbors.cs)
                    pts.Add(new Vector3(x, y, z));
                }
                if (pts.Count == 0) return "usage: walk_path x,y,z;x,y,z;...";
                return StartWalk($"walk_path ({pts.Count} waypoints)", async ct => await WalkPath(pts, ct) ? $"arrived at {V(client.Self.SimPosition)}" : $"stopped at {V(client.Self.SimPosition)}", flyFlag);
            }
            case "goto_avatar":
            case "sit_near":
            {
                if (rest.Length == 0) return $"usage: {cmd} <avatar name|uuid>";
                var av0 = FindAvatarPos(rest); if (av0 == null) return $"avatar '{rest}' not in view";
                return StartWalk($"{cmd} {av0.Value.av.Name}", async ct =>
                {
                    // the avatar may be across a border (Neighbors.cs): position in this region's frame; the walk crosses over
                    var hit = FindAvatarPos(rest); if (hit == null) return $"avatar '{rest}' no longer in view";
                    var (av, apos) = hit.Value; var sim = Sim;
                    Vector3 dest = apos;
                    (Primitive p, float d)? seat = null;
                    if (cmd == "sit_near")
                    {
                        seat = await FindFreeSeatNear(apos, 3f);
                        if (seat == null) return $"no unoccupied pillow/cushion/seat within 3 m of {av.Name}";
                        dest = seat.Value.p.Position;
                        Log("walk", $"sit_near: target seat '{seat.Value.p.Properties?.Name}' {seat.Value.p.ID} at {V(dest)}, {seat.Value.d:F1} m from {av.Name}");
                    }
                    if (InPeronaut && (HDist(client.Self.SimPosition, dest) > 2.0f || Math.Abs(client.Self.SimPosition.Z - dest.Z) > 1.5f))
                    {   // home (21:18): over the path graph at the target's real level, never a straight line / the upper grid from below
                        var hr = await HomeGraphWalkTo(dest, cmd == "sit_near" ? 1.2f : 1.5f, $"{cmd} {av.Name}", ct);
                        if (hr != null) return $"could not walk to {av.Name} at home: {hr} (at {V(client.Self.SimPosition)})";
                    }
                    else if (HDist(client.Self.SimPosition, dest) > 2.0f)
                    {
                        var me = client.Self.SimPosition;
                        var dir = new Vector3(dest.X - me.X, dest.Y - me.Y, 0); dir = dir.Length() > 0.01f ? Vector3.Normalize(dir) : Vector3.UnitX;
                        var sp0 = dest - dir * 1.2f; var stop = new Vector3(sp0.X, sp0.Y, dest.Z);
                        var ng = NavGridFor(sim.Name, me, dest);   // NavPlan.cs: around walls / through doors when a grid covers both
                        if (ng != null && !await NavWalkTo(ng, V2(dest), 1.4f, ct)) return $"could not walk to {av.Name} on nav grid '{ng.Name}' (stopped at {V(client.Self.SimPosition)})";
                        if (ng == null && !await WalkPath(new() { stop }, ct, 1.2f)) return $"could not walk to {av.Name} (stopped at {V(client.Self.SimPosition)})";
                    }
                    if (cmd == "goto_avatar") return $"next to {av.Name}: {HDist(client.Self.SimPosition, FindAvatarPos(rest)?.pos ?? apos):F1} m{(client.Network.CurrentSim != sim ? $" (now in {client.Network.CurrentSim?.Name})" : "")}";
                    var sit = Sitters(sim);
                    if (sit.ContainsKey(seat.Value.p.LocalID)) { seat = await FindFreeSeatNear(apos, 3f); if (seat == null) return "seat got taken and no other free seat within 3 m"; }
                    var (sok, r, sp) = await SitNearWithFallback(apos, av.Name, seat, ct);   // SitFixes.cs: next seat on 'No room' / no response
                    if (!sok) return $"could not sit near {av.Name}: {r}";
                    seat = (sp, HDist(sp.Position, apos));
                    await SimPace.Settle(1500);
                    var aoWorn = SeatOffItems().Keys.Any(k => WornByItem().ContainsKey(k));
                    return $"{r}; seat {seat.Value.p.ID}; distance to {av.Name} {Vector3.Distance(client.Self.SimPosition, FindAvatarPos(rest)?.pos ?? apos):F1} m; seat-off AO worn now: {(aoWorn ? "yes (loop will detach)" : "no")}";
                }, flyFlag);
            }
        }
        return "?";
    }
}
