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
    internal enum PilotResult { Arrived, Stalled, Timeout, RegionLost, AoLost, Refused }
    internal const int PilotTickMs = 100;
    internal const float PilotYawResendRad = 0.035f;   // ~2 degrees: a heading change worth an AgentUpdate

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

    /// <summary>Walk to a global (x, y) at height z with the ported viewer autopilot. Ends with AGENT_CONTROL_STOP on every
    /// exit (arrived, stalled, timeout, cancelled).</summary>
    internal static async Task<PilotResult> PilotWalkTo((double x, double y) target, float targetZ, float tol, string label, CancellationToken ct)
    {
        await EnsureStandingForWalk(ct);
        var aoRefuse = await AoGuardBeforeWalk("pilot", ct);
        if (aoRefuse != null) { Log("walk", "REFUSED - " + aoRefuse); walkState = "refused: " + aoRefuse; return PilotResult.Refused; }
        IdlePoseExitBeforeMove("walk");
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
        int sends = 0;
        Log("walk", $"pilot {label}: {V(client.Self.SimPosition)} in {sim.Name} -> global ({target.x:F1},{target.y:F1}) z {targetZ:F2}, " +
                    $"{dist0:F1} m, stop {core.Stop:F1} m, slow inside {PilotCore.SlowDistance(core.Stop):F1} m");
        void Release()
        {
            if (released) return;
            mv.AtPos = false; mv.FastAt = false; mv.SendUpdate(true); sends++;
            sentAt = sentFast = false; released = true;
        }
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                walkState = $"pilot {label}";
                if (Now() > timeout) { Log("walk", $"pilot {label}: timeout after {timeout:F0} s at {V(client.Self.SimPosition)} (crossing {crossing.State})"); return PilotResult.Timeout; }
                // a region hand-over: let go at the border and wait until the new region has placed her (Crossing.cs)
                if (crossing.State == CrossingWatch.Phase.Crossing) { Release(); await Task.Delay(PilotTickMs, ct); core.Reset(Now()); continue; }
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
                    await Task.Delay(1000, ct);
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
                var cmd = core.Step(Now(), me, p.Z, target, targetZ, sentYaw);
                if (cmd.Phase == PilotPhase.Arrived)
                {
                    Log("walk", $"pilot {label}: arrived at {V(p)} in {sim.Name}, {cmd.DistXY:F1} m from the spot (dz {targetZ - p.Z:+0.0;-0.0}) in {Now():F0} s, {sends} updates");
                    return PilotResult.Arrived;
                }
                if (cmd.Phase == PilotPhase.NoProgress)
                {
                    Log("walk", $"pilot {label}: no progress for {PilotCore.NoProgressS:F1} s at {V(p)} in {sim.Name}, {cmd.DistXY:F1} m from the spot (slope or obstacle): stopping");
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
                await Task.Delay(PilotTickMs, ct);
            }
        }
        finally
        {
            await WalkStopHard($"pilot {label}");
        }
    }
}
