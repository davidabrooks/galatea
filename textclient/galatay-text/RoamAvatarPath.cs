// RoamAvatarPath.cs (2026-11-30, David, 17:40:04 Xaara: he was following me with RLV follow while I roamed; leg 7 from
// <52.9,142.5> to <59.1,153.8> turned me around and walked me straight into him). Never walk into a person: everyone
// counts here, David and anyone following me included (the crowd rule leaves David out; this one must not).
// - Picking a leg: a leg whose straight line passes within RoamAvatarCorridorM of an avatar ahead of me is never picked.
// - Before a leg: if every leg goes through someone, wait (RoamAvatarWaitS at a time) and plan again.
// - While walking: an avatar within RoamAvatarAheadM ahead in the corridor stops me; I wait up to RoamAvatarWaitS for
//   them to move, then give up on that leg (PilotResult.Blocked) and pick another. Each reroute / wait is logged.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const float RoamAvatarCorridorM = 1.0f, RoamAvatarAheadM = 3f, RoamAvatarBehindM = 0.2f, RoamAvatarLevelM = 2.5f;
    internal const double RoamAvatarWaitS = 4;
    internal const int RoamAvatarWaitsMax = 4;
    // 2026-11-30 (David: no fixed timers; the waits react to the person actually moving, not a flat 4 s):
    // - while walking, I keep waiting as long as the person in my way is moving (they are getting out of the way), up to
    //   RoamAvatarWaitCapS; once they have stood still for RoamAvatarStillS I give the leg up at once and walk around them;
    // - before a leg (every leg blocked), I plan again the moment one of the people in the way moves or leaves, at the latest
    //   after RoamAvatarWaitS. Both deadlines stretch with the measured server speed (SimPace.cs: positions arrive late on a slow sim).
    internal const double RoamAvatarStillS = 2, RoamAvatarWaitCapS = 12;
    internal const float RoamAvatarMovedM = 0.5f;
    internal enum RoamWaitVerdict { Clear, Wait, GiveUp }

    internal readonly record struct RoamAvatarNear(double X, double Y, string Name);

    /// <summary>Pure (tested): one step of the wait for a person in my path while walking. Clear the moment the path is clear;
    /// give the leg up once they have stood still RoamAvatarStillS (x scale) or after RoamAvatarWaitCapS (x scale); else wait.
    /// <paramref name="stillS"/> / <paramref name="capS"/>: this wait's thresholds (the caller jitters them once per wait, Jitter.cs).</summary>
    internal static RoamWaitVerdict RoamAvatarWaitStep(bool clear, double waitedS, double sinceMovedS, double scale = 1,
        double stillS = RoamAvatarStillS, double capS = RoamAvatarWaitCapS)
    {
        if (clear) return RoamWaitVerdict.Clear;
        scale = double.IsNaN(scale) ? 1 : Math.Clamp(scale, 1, SimPace.MaxScale);
        return sinceMovedS >= stillS * scale || waitedS >= capS * scale ? RoamWaitVerdict.GiveUp : RoamWaitVerdict.Wait;
    }

    /// <summary>Pure (tested): has any of the people in my way (by name) moved at least <paramref name="minM"/> or left since
    /// <paramref name="before"/>?</summary>
    internal static bool RoamAvatarsMoved(IReadOnlyList<RoamAvatarNear> before, IReadOnlyList<RoamAvatarNear> now, float minM = RoamAvatarMovedM)
    {
        if (before == null || before.Count == 0) return false;
        foreach (var b in before)
        {
            var n = now?.FirstOrDefault(a => a.Name == b.Name);
            if (n == null || n.Value.Name == null) return true;   // left
            double dx = n.Value.X - b.X, dy = n.Value.Y - b.Y;
            if (dx * dx + dy * dy >= minM * minM) return true;
        }
        return false;
    }

    /// <summary>Pure (tested): the first avatar in my way on the straight walk from -> to: ahead of me (more than
    /// RoamAvatarBehindM along the walk, up to its end plus a body) and within <paramref name="corridor"/> of the line.
    /// <paramref name="aheadM"/> limits how far ahead to look (null = the whole leg). Returns how far ahead it is.</summary>
    internal static (RoamAvatarNear av, float ahead, float side)? RoamAvatarInWay((double x, double y) from, (double x, double y) to,
        IReadOnlyList<RoamAvatarNear> avatars, float corridor = RoamAvatarCorridorM, float? aheadM = null)
    {
        if (avatars == null || avatars.Count == 0) return null;
        double dx = to.x - from.x, dy = to.y - from.y, len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3) return null;
        double ux = dx / len, uy = dy / len;
        double limit = Math.Min(len + 0.5, aheadM ?? double.MaxValue);
        (RoamAvatarNear av, float ahead, float side)? best = null;
        foreach (var a in avatars)
        {
            double ax = a.X - from.x, ay = a.Y - from.y;
            double along = ax * ux + ay * uy, side = Math.Abs(-ax * uy + ay * ux);
            if (along <= RoamAvatarBehindM || along > limit || side >= corridor) continue;
            if (best is not { } b || along < b.ahead) best = (a, (float)along, (float)side);
        }
        return best;
    }

    /// <summary>Pure (tested): the avatars that count for my path (same level as me: within RoamAvatarLevelM up or down).
    /// Positions are global X/Y plus an absolute Z.</summary>
    internal static List<RoamAvatarNear> RoamAvatarsAtMyLevel(IEnumerable<(double x, double y, float z, string name)> all, float myZ) =>
        (all ?? Array.Empty<(double, double, float, string)>()).Where(a => MathF.Abs(a.z - myZ) <= RoamAvatarLevelM)
            .Select(a => new RoamAvatarNear(a.x, a.y, a.name ?? "?")).ToList();

    // live: everyone near me but me (David and followers included), in global metres, at my level
    static List<RoamAvatarNear> RoamAvatarsForPath()
    {
        try
        {
            var sim = client.Network.CurrentSim; if (sim == null) return new();
            var me = client.Self.SimPosition;
            return RoamAvatarsAtMyLevel(Avatars().Where(a => a.av != null && a.av.ID != client.Self.AgentID && a.dist >= 0 && a.dist <= 40f)
                .Select(a => { var g = RoamToGlobal(sim.Handle, a.pos.X, a.pos.Y); return (g.x, g.y, a.pos.Z, a.av.Name); }), me.Z);
        }
        catch { return new(); }
    }
}
