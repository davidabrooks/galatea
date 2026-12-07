// ClientPilot (2026-11-30, roam issues #8-#12; /workspace/secondlife/firestorm-slope-walking.md): the viewer's own
// autopilot, ported. LibreMetaverse's Self.AutoPilot sends the sim's legacy GenericMessage "autopilot", which no LL or
// Firestorm viewer sends: its stop distance, its slow zone and its handling of a blocked or uphill walk are invisible to
// us (walked slowly in 7 m pieces, walked in place on hills and against trees, drifted after every stop). The viewer
// instead steers every frame with its own controls (LLAgent::autoPilot, indra/newview/llagent.cpp L2293-2475 at
// FirestormViewer/phoenix-firestorm 4c731f5):
//   - beyond slow_distance = max(3, stop + 2) m and facing within PI/10: AT_POS | FAST_AT (what a held W key sends, moveAt);
//   - inside it: AT_POS only, and only while facing the target (at . dir > 0.9), else just turn;
//   - inside the stop distance: AGENT_CONTROL_STOP and done (stopAutoPilot, L2275 / L2468);
//   - no shrink of the 3-D distance for 1.5 s walking (AUTOPILOT_MAX_TIME_NO_PROGRESS_WALK, L133): stop, give up;
//   - the target z is the ground under it plus pelvis-to-foot (setAutoPilotTargetGlobal L2204-2218), not the floor.
// We run it at 10 Hz and send an AgentUpdate only when the controls or the heading change (the viewer sends on any
// flag change; LibreMetaverse's own 500 ms timer keeps re-sending the current state). Position updates from the sim
// arrive every 0.1-0.5 s, not every frame, so "no progress" is "the best distance so far has not improved by 0.1 m in
// 1.5 s" (the viewer counts frames with no shrink, which would fire between two updates here). Border crossings need
// nothing special: the same loop walks her over the line (no 8 m overshoot past the target, no separate push).
using LibreMetaverse;

namespace GalatayText;

internal enum PilotPhase { Walk, Arrived, NoProgress }

internal readonly record struct PilotCmd(PilotPhase Phase, float Yaw, bool AtPos, bool FastAt, float Dist3, float DistXY);

/// <summary>Pure (tested): one step of the viewer autopilot. Positions are global (x, y) plus z.</summary>
internal sealed class PilotCore
{
    internal const float NoProgressS = 1.5f;          // llagent.cpp L133 AUTOPILOT_MAX_TIME_NO_PROGRESS_WALK
    internal const float ProgressGainM = 0.1f;        // what counts as progress between sparse position updates
    internal const float FastYawRad = MathF.PI / 10f; // llagent.cpp L2420
    internal const float SlowFacingDot = 0.9f;        // llagent.cpp L2430
    internal const float ZSlackM = 1.5f;              // arrival on the level when the planned z is off (NavWalk WalkZSlackM)
    internal static float SlowDistance(float stop) => MathF.Max(3f, stop + 2f);   // llagent.cpp L2387 (walking)
    /// <summary>The stop distance for an arrival tolerance: half of it, 0.5-1.0 m (the viewer's minimum is 0.5 m; STOP
    /// halts her within a few tenths of a metre, so a stop well inside the tolerance still lands inside it).</summary>
    internal static float StopDistFor(float tol) => Math.Clamp(tol * 0.5f, 0.5f, 1.0f);

    readonly float stop;
    float best = float.MaxValue; double bestAt;
    internal float Stop => stop;

    internal PilotCore(float stopDist, double now) { stop = stopDist; bestAt = now; }

    /// <summary>Restart the no-progress clock (after a region hand-over, which holds her still on purpose).</summary>
    internal void Reset(double now) { best = float.MaxValue; bestAt = now; }

    internal static float Wrap(float a) { while (a > MathF.PI) a -= 2 * MathF.PI; while (a < -MathF.PI) a += 2 * MathF.PI; return a; }

    internal PilotCmd Step(double now, (double x, double y) me, float meZ, (double x, double y) target, float targetZ, float facingYaw)
    {
        float dx = (float)(target.x - me.x), dy = (float)(target.y - me.y), dz = targetZ - meZ;
        float xy = MathF.Sqrt(dx * dx + dy * dy), d3 = MathF.Sqrt(xy * xy + dz * dz);
        float yaw = xy > 1e-4f ? MathF.Atan2(dy, dx) : facingYaw;
        if (d3 <= stop || (xy <= stop && MathF.Abs(dz) <= ZSlackM)) return new(PilotPhase.Arrived, yaw, false, false, d3, xy);
        if (d3 < best - ProgressGainM) { best = d3; bestAt = now; }
        else if (now - bestAt >= NoProgressS) return new(PilotPhase.NoProgress, yaw, false, false, d3, xy);
        float err = MathF.Abs(Wrap(yaw - facingYaw));
        if (xy > SlowDistance(stop) && err < FastYawRad) return new(PilotPhase.Walk, yaw, true, true, d3, xy);
        bool facing = MathF.Cos(err) > SlowFacingDot;
        return new(PilotPhase.Walk, yaw, facing, false, d3, xy);
    }
}

public static partial class Program
{
    internal enum PilotResult { Arrived, Stalled, Timeout, RegionLost, AoLost, Refused, Blocked }
    internal const int PilotTickMs = 100;
    internal const float PilotYawResendRad = 0.035f;   // ~2 degrees: a heading change worth an AgentUpdate

    // 2026-11-30 17:01-17:05 live (roam #15): all three "no progress for 1.5 s" stops of the first legs came with her just PAST
    // a region border (Morris <16.6,256.4>, <-0.7,232.3>, Bonifacio <256.8,228.2>), each followed within a second by the
    // hand-over: the sending region holds her on the line until the next one takes her. Past the line the no-progress clock
    // is held (controls stay on) for up to PilotBorderHoldS; a real stall there still ends the leg after that.
    internal const double PilotBorderHoldS = 6;
    /// <summary>Pure (tested): is a region-local position over the region's edge (waiting for the hand-over)?</summary>
    internal static bool PilotPastBorder(Vector3 local, uint sx = 256, uint sy = 256) =>
        local.X < 0 || local.Y < 0 || local.X >= sx || local.Y >= sy;
    /// <summary>Pure (tested): hold the no-progress clock (past the border for less than PilotBorderHoldS)?</summary>
    internal static bool PilotHoldForBorder(bool pastBorder, double pastForS) => pastBorder && pastForS < PilotBorderHoldS;

    // roam #15 (David 17:07: "my own avatar is walking slowly too"): the region's own numbers go in every leg line, so a slow
    // leg shows whether the sim was slow (time dilation < 1 slows every avatar's walk by the same factor)
    internal const float PilotSlowMps = 1.5f;
    internal static string PilotSimStats(Simulator s)
    {
        if (s == null) return "no region";
        try { return $"{s.Name}: time dilation {s.Stats.Dilation:F2}, sim fps {s.Stats.FPS}, physics fps {s.Stats.PhysicsFPS:F0}"; }
        catch { return s.Name; }
    }
    /// <summary>Pure (tested): the average walking speed of a leg and whether it counts as slow.</summary>
    internal static (float mps, bool slow) PilotSpeed(float movedM, double seconds) =>
        seconds < 0.5 ? (0f, false) : ((float)(movedM / seconds), seconds >= 3 && movedM / seconds < PilotSlowMps);

    /// <summary>Pure (tested): the walk time allowed for a leg (a slow 0.8 m/s plus 10 s, at least 20 s).</summary>
    internal static double PilotTimeoutS(float distM) => Math.Max(20, distM / 0.8 + 10);

    /// <summary>Pure (tested): the z to aim at for a spot on support surface <paramref name="supportZ"/>: her measured
    /// height above the support she stands on (the viewer's pelvis-to-foot), when that measure is plausible.</summary>
    internal static float PilotTargetZ(float supportZ, float measuredStandOff, float fallback) =>
        supportZ + (measuredStandOff is >= 0.4f and <= 1.6f ? measuredStandOff : fallback);
    // used only until a stand-off has been measured this session: 0.94 m was the export's agent_off (look-work
    // mesh.json 16:19) and 0.9-1.0 m in the roam logs (planned support 39.4 vs her 40.3, 41.2 vs 42.3)
    internal const float PilotStandOffDefaultM = 0.94f;
    static float pilotStandOff = float.NaN;

    /// <summary>Measure her height above the support under her while she stands still (call between legs).</summary>
    internal static float PilotNoteStandOff(float meZ, float supportZ)
    {
        float off = meZ - supportZ;
        if (off is >= 0.4f and <= 1.6f) pilotStandOff = float.IsNaN(pilotStandOff) ? off : pilotStandOff * 0.7f + off * 0.3f;
        return float.IsNaN(pilotStandOff) ? PilotStandOffDefaultM : pilotStandOff;
    }
    internal static float PilotStandOff => float.IsNaN(pilotStandOff) ? PilotStandOffDefaultM : pilotStandOff;

    static (double x, double y) PilotMeGlobal(Simulator sim, Vector3 p)
    {
        var o = SimGeo.Origin(sim.Handle);
        return (o.x + (double)p.X, o.y + (double)p.Y);
    }

    static float YawOf(Quaternion q)
    {
        var f = Vector3.UnitX * q;
        return MathF.Atan2(f.Y, f.X);
    }

    /// <summary>Pure (tested): when someone is close behind, do not slam the stop. Release forward and coast until
    /// speed has settled; turning in place is unchanged. No new timer: the caller waits on measured speed.</summary>
    internal static PilotCmd PilotEaseForFollower(PilotCmd cmd, bool someoneBehind, float speedMps, float stopDist)
    {
        if (!someoneBehind) return cmd;
        bool close = cmd.Phase == PilotPhase.Arrived || cmd.DistXY <= PilotCore.SlowDistance(stopDist);
        if (!close) return cmd;
        if (cmd.Phase == PilotPhase.Arrived && speedMps <= WalkSettledSpeedMps) return cmd;
        return new PilotCmd(PilotPhase.Walk, cmd.Yaw, false, false, cmd.Dist3, cmd.DistXY);
    }

    /// <summary>Walk to a global (x, y) at height z with the ported viewer autopilot. Ends with AGENT_CONTROL_STOP on every
    /// exit (arrived, stalled, timeout, cancelled).</summary>
    internal static async Task<PilotResult> PilotWalkTo((double x, double y) target, float targetZ, float tol, string label, CancellationToken ct,
        bool avoidAvatars = false)
    {
        await StandReadyBeforeWalk("pilot", ct);   // WalkStandDoors.cs: idle pose exit awaited in full (was the 8 s sync wait), seat stand-up
        var aoRefuse = await AoGuardBeforeWalk("pilot", ct);
        if (aoRefuse != null) { Log("walk", "REFUSED - " + aoRefuse); walkState = "refused: " + aoRefuse; return PilotResult.Refused; }
        var sim = client.Network.CurrentSim;
        if (sim == null) return PilotResult.RegionLost;
        var t0 = DateTime.Now; double Now() => (DateTime.Now - t0).TotalSeconds;
        var core = new PilotCore(PilotCore.StopDistFor(tol), 0);
        var mv = client.Self.Movement;
        var startG = PilotMeGlobal(sim, client.Self.SimPosition);
        float dist0 = D2(startG, target);
        double timeout = PilotTimeoutS(dist0);
        ulong frame = sim.Handle;
        float sentYaw = YawOf(mv.BodyRotation); bool sentAt = false, sentFast = false, released = true;
        int sends = 0, ticks = 0;
        DateTime? pastSince = null;
        float minDil = 9f;
        Log("walk", $"pilot {label}: {V(client.Self.SimPosition)} in {sim.Name} -> global ({target.x:F1},{target.y:F1}) z {targetZ:F2}, " +
                    $"{dist0:F1} m, stop {core.Stop:F1} m, slow inside {PilotCore.SlowDistance(core.Stop):F1} m; {PilotSimStats(sim)}");
        string Speed(Simulator s, (double x, double y) me)
        {
            var (mps, slow) = PilotSpeed(D2(startG, me), Now());
            return $"{D2(startG, me):F1} m at {mps:F1} m/s{(slow ? " (SLOW)" : "")}; lowest time dilation {(minDil > 8 ? "?" : minDil.ToString("F2"))}; {PilotSimStats(s)}";
        }
        void Release()
        {
            if (released) return;
            mv.AtPos = false; mv.FastAt = false; mv.SendUpdate(true); sends++;
            sentAt = sentFast = false; released = true;
        }
        try
        {
            if (sim != null) await DoorsBeforeFirstStep($"pilot {label}", RoamFromGlobal(sim.Handle, target.x, target.y, client.Self.SimPosition.Z), ct);   // WalkStandDoors.cs
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                walkState = $"pilot {label}";
                if (Now() > timeout) { Log("walk", $"pilot {label}: timeout after {timeout:F0} s at {V(client.Self.SimPosition)} (crossing {crossing.State})"); return PilotResult.Timeout; }
                // a region hand-over: let go at the border and wait until the new region has placed her (Crossing.cs)
                if (crossing.State == CrossingWatch.Phase.Crossing) { Release(); await Task.Delay(Jitter.Of(PilotTickMs), ct); core.Reset(Now()); continue; }
                sim = client.Network.CurrentSim;
                if (sim == null) return PilotResult.RegionLost;
                if (sim.Handle != frame)
                {
                    if (!SimGeo.Adjacent(frame, sim.Handle)) { Log("walk", $"pilot {label}: region changed to non-adjacent {sim.Name} (teleport?): stopped"); return PilotResult.RegionLost; }
                    Release();
                    frame = sim.Handle;
                    Log("walk", $"pilot {label}: crossed into {sim.Name} at {V(client.Self.SimPosition)}");
                    await WaitHandedOver(ct);
                    core.Reset(Now());
                    continue;
                }
                KeepGrounded();
                if (!AoStateNow().active)
                {
                    Release();
                    await SimPace.Until(() => AoStateNow().active, 1000, ct);   // ends when the AO's animations play again (AvatarAnimation wakes it)
                    if (!AoStateNow().active)
                    {
                        AoLog($"pilot {label}: AO DROPPED mid-walk at {V(client.Self.SimPosition)} ({AoStateNow().why}): stopped");
                        if (!await AoRestore("dropped mid-walk (pilot)", ct)) return PilotResult.AoLost;
                    }
                    core.Reset(Now());
                    continue;
                }
                var p = client.Self.SimPosition;
                var me = PilotMeGlobal(sim, p);
                try { if (sim.Stats.Dilation > 0) minDil = MathF.Min(minDil, sim.Stats.Dilation); } catch { }
                uint rsx = sim.SizeX == 0 ? 256u : (uint)sim.SizeX, rsy = sim.SizeY == 0 ? 256u : (uint)sim.SizeY;
                bool past = PilotPastBorder(p, rsx, rsy);
                if (past) pastSince ??= DateTime.Now; else pastSince = null;
                if (PilotHoldForBorder(past, pastSince is DateTime ps ? (DateTime.Now - ps).TotalSeconds : 0)) core.Reset(Now());
                // RoamAvatarPath.cs: someone (David or a follower too) in the corridor just ahead: stop, wait for them to move,
                // else give this leg up (Blocked) so roam picks one that does not go through them
                if (avoidAvatars && ticks++ % 3 == 0 && D2(me, target) > tol + 0.5f && RoamAvatarInWay(me, target, RoamAvatarsForPath(), aheadM: RoamAvatarAheadM) is { } hit)
                {
                    Release();
                    Log("walk", $"pilot {label}: '{hit.av.Name}' {hit.ahead:F1} m ahead in my path ({hit.side:F1} m off the line) at {V(p)}: stopped, waiting while they move (give up once still {RoamAvatarStillS:F0} s)");
                    var w0 = DateTime.Now; bool clear = false; var anchor = hit.av; var movedAt = DateTime.Now;
                    double stillJ = Jitter.Of(RoamAvatarStillS), capJ = Jitter.Of(RoamAvatarWaitCapS);   // Jitter.cs: never the exact same thresholds
                    while (true)
                    {
                        await SimPace.NextChange(ct);
                        var simW = client.Network.CurrentSim; if (simW == null) return PilotResult.RegionLost;
                        var avs = RoamAvatarsForPath();
                        var them = avs.FirstOrDefault(a => a.Name == anchor.Name);
                        if (them.Name == null || RoamAvatarsMoved(new[] { anchor }, new[] { them })) { movedAt = DateTime.Now; if (them.Name != null) anchor = them; }
                        clear = RoamAvatarInWay(PilotMeGlobal(simW, client.Self.SimPosition), target, avs, aheadM: RoamAvatarAheadM) == null;
                        var v = RoamAvatarWaitStep(clear, (DateTime.Now - w0).TotalSeconds, (DateTime.Now - movedAt).TotalSeconds, SimPace.Now(), stillJ, capJ);
                        if (v != RoamWaitVerdict.Wait) break;
                    }
                    if (!clear) { Log("walk", $"pilot {label}: '{hit.av.Name}' still in my path after {(DateTime.Now - w0).TotalSeconds:F1} s (still for {(DateTime.Now - movedAt).TotalSeconds:F1} s): giving up this leg"); return PilotResult.Blocked; }
                    Log("walk", $"pilot {label}: path clear after {(DateTime.Now - w0).TotalSeconds:F1} s; going on");
                    t0 = t0.AddSeconds((DateTime.Now - w0).TotalSeconds);   // the wait does not count against the walk timeout
                    core.Reset(Now());
                    continue;
                }
                var cmd = core.Step(Now(), me, p.Z, target, targetZ, sentYaw);
                var raw = cmd;
                float spd = new Vector2(client.Self.Velocity.X, client.Self.Velocity.Y).Length();
                (double x, double y)? came = D2(startG, me) > 0.5f ? startG : null;
                bool behind = RoamSomeoneBehind(me, came, RoamAvatarsForPath());
                cmd = PilotEaseForFollower(cmd, behind, spd, core.Stop);
                if (cmd.Phase == PilotPhase.Arrived)
                {
                    Log("walk", $"pilot {label}: arrived at {V(p)} in {sim.Name}, {cmd.DistXY:F1} m from the spot (dz {targetZ - p.Z:+0.0;-0.0}) in {Now():F0} s, {sends} updates; {Speed(sim, me)}");
                    return PilotResult.Arrived;
                }
                if (raw.Phase == PilotPhase.Arrived && cmd.Phase == PilotPhase.Walk)
                {
                    // someone close behind: let go of forward and coast until speed settles, then Arrived (no slam-stop)
                    Release();
                    if (behind && ticks % 15 == 1)
                        Log("walk", $"pilot {label}: easing to a stop, someone close behind ({spd:F1} m/s) at {V(p)}");
                    await Task.Delay(Jitter.Of(PilotTickMs), ct);
                    continue;
                }
                if (cmd.Phase == PilotPhase.NoProgress)
                {
                    Log("walk", $"pilot {label}: no progress for {PilotCore.NoProgressS:F1} s at {V(p)} in {sim.Name}, {cmd.DistXY:F1} m from the spot ({(past ? $"past the border {PilotBorderHoldS:F0} s with no hand-over" : "slope or obstacle")}): stopping; {Speed(sim, me)}");
                    return PilotResult.Stalled;
                }
                bool turn = MathF.Abs(PilotCore.Wrap(cmd.Yaw - sentYaw)) > PilotYawResendRad;
                if (turn || cmd.AtPos != sentAt || cmd.FastAt != sentFast)
                {
                    var local = new Vector3((float)(target.x - SimGeo.Origin(sim.Handle).x), (float)(target.y - SimGeo.Origin(sim.Handle).y), p.Z);
                    if (turn) { try { mv.TurnToward(local, sendUpdate: false); } catch { } sentYaw = cmd.Yaw; }
                    mv.AtPos = cmd.AtPos; mv.FastAt = cmd.FastAt;
                    mv.SendUpdate(true); sends++;
                    sentAt = cmd.AtPos; sentFast = cmd.FastAt; released = !cmd.AtPos;
                }
                await Task.Delay(Jitter.Of(PilotTickMs), ct);
            }
        }
        finally
        {
            await WalkStopHard($"pilot {label}");
        }
    }
}
