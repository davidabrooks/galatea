// Jitter.cs (2026-11-30, David: "if a fixed timer is truly unavoidable, build random variance (jitter) into it; never use an exact constant
// interval"). Every timer that must stay fixed (textclient/fixed-timers-allowlist.tsv) goes through Jitter.Of, and SimPace's measured waits
// get it too. The variance is upward only (0 .. +MaxFraction): a jittered wait is never shorter than the value it replaces, so a deadline,
// a poll tick, a protocol gap or a self-test window never gets tighter than before. The guard (scripts/fixed_timers.py) fails on an
// allow-listed literal timer that is not wrapped in Jitter.Of.
namespace GalatayText;

internal static class Jitter
{
    internal const double MaxFraction = 0.25;

    /// <summary>Pure (tested): <paramref name="ms"/> stretched by <paramref name="r"/> (0..1) x MaxFraction. Zero and negative values
    /// (Timeout.Infinite, "no wait") are returned unchanged.</summary>
    internal static int Of(int ms, double r) => ms <= 0 ? ms : (int)Math.Round(ms * (1 + MaxFraction * Math.Clamp(double.IsNaN(r) ? 0 : r, 0, 1)));

    internal static int Of(int ms) => Of(ms, Random.Shared.NextDouble());
    internal static double Of(double v) => v <= 0 ? v : v * (1 + MaxFraction * Random.Shared.NextDouble());
    internal static TimeSpan Of(TimeSpan t) => t <= TimeSpan.Zero || t == Timeout.InfiniteTimeSpan ? t : TimeSpan.FromTicks((long)(t.Ticks * (1 + MaxFraction * Random.Shared.NextDouble())));
}
