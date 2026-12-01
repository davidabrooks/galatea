// RoamAvatarPath.cs (2026-11-30, David, 17:40:04 Xaara: he was following me with RLV follow while I roamed; leg 7 from
// <52.9,142.5> to <59.1,153.8> turned me around and walked me straight into him). Never walk into a person: everyone
// counts here, David and anyone following me included (the crowd rule leaves David out; this one must not).
// - Picking a leg: a leg whose straight line passes within RoamAvatarCorridorM of an avatar ahead of me is never picked.
// - Before a leg: if every leg goes through someone, wait (RoamAvatarWaitS at a time) and plan again.
// - While walking: an avatar within RoamAvatarAheadM ahead in the corridor stops me; I wait up to RoamAvatarWaitS for
//   them to move, then give up on that leg (PilotResult.Blocked) and pick another. Each reroute / wait is logged.
// 2026-12-01 (David following, bumped when I stopped and turned): ease to a stop when someone is within ~2 m behind;
// never step or nudge into them. Turning in place is fine.
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const float RoamAvatarCorridorM = 1.0f, RoamAvatarAheadM = 3f, RoamAvatarBehindM = 0.2f, RoamAvatarLevelM = 2.5f;
    // 2026-12-01: someone within this behind me (a follower) is why I ease to a stop and never step back into them.
    internal const float RoamFollowerBehindM = 2f;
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

    /// <summary>Pure (tested): is <paramref name="av"/> within <paramref name="maxM"/> behind me, given the arrival
    /// heading cameFrom -> me (or, if cameFrom is null, anyone that close counts)?</summary>
    internal static bool RoamIsBehind((double x, double y) me, (double x, double y)? cameFrom, (double x, double y) av, float maxM = RoamFollowerBehindM)
    {
        float d = D2(me, av);
        if (d > maxM || d < 1e-4f) return false;
        if (cameFrom is not { } f) return true;
        double fx = me.x - f.x, fy = me.y - f.y, len = Math.Sqrt(fx * fx + fy * fy);
        if (len < 0.2) return true;
        fx /= len; fy /= len;
        double along = (av.x - me.x) * fx + (av.y - me.y) * fy;
        return along < -0.05;   // strictly behind; someone beside me is not a follower
    }

    /// <summary>Pure (tested): they moved with me (similar heading) between two samples. I must have actually moved.</summary>
    internal static bool RoamMovingWith((double x, double y) me0, (double x, double y) me1, (double x, double y) av0, (double x, double y) av1, float minMeM = 0.4f)
    {
        double mx = me1.x - me0.x, my = me1.y - me0.y, ax = av1.x - av0.x, ay = av1.y - av0.y;
        double ml = Math.Sqrt(mx * mx + my * my), al = Math.Sqrt(ax * ax + ay * ay);
        if (ml < minMeM || al < 0.15) return false;
        return (mx * ax + my * ay) / (ml * al) >= 0.5;
    }

    /// <summary>Pure (tested): a follower is someone close behind me who has been moving with me. With only one sample,
    /// anyone within RoamFollowerBehindM behind still counts (better to ease the stop than to bump them).</summary>
    internal static bool RoamIsFollower((double x, double y) me, (double x, double y)? cameFrom, (double x, double y) av,
        (double x, double y)? mePrev = null, (double x, double y)? avPrev = null, float maxM = RoamFollowerBehindM)
    {
        if (!RoamIsBehind(me, cameFrom, av, maxM)) return false;
        if (mePrev is { } m0 && avPrev is { } a0) return RoamMovingWith(m0, me, a0, av);
        return true;
    }

    /// <summary>Pure (tested): anyone of <paramref name="avatars"/> within RoamFollowerBehindM behind me.</summary>
    internal static bool RoamSomeoneBehind((double x, double y) me, (double x, double y)? cameFrom, IReadOnlyList<RoamAvatarNear> avatars, float maxM = RoamFollowerBehindM) =>
        avatars != null && avatars.Any(a => RoamIsBehind(me, cameFrom, (a.X, a.Y), maxM));

    /// <summary>Pure (tested): a recovery step back would move into or through someone (in the corridor, within 1 m of
    /// the back spot, or within RoamFollowerBehindM behind me toward that spot). Turning in place is fine; translating is not.</summary>
    internal static bool RoamStepBackBlocked((double x, double y) me, (double x, double y) back, IReadOnlyList<RoamAvatarNear> avatars)
    {
        if (avatars == null || avatars.Count == 0) return false;
        if (RoamAvatarInWay(me, back, avatars) != null) return true;
        foreach (var a in avatars)
        {
            if (D2((a.X, a.Y), back) < 1f) return true;
            if (RoamIsBehind(me, back, (a.X, a.Y), RoamFollowerBehindM)) return true;
        }
        return false;
    }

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
