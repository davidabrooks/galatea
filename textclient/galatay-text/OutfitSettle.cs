// OutfitSettle.cs (2026-12-07, David: "you didn't wait for your feet to get changed after dressing after an adult pose").
// 10:58:35 stood up off the sofa -> the tick put 'PCP Beth Tube Top shorts' back on (an outfit job of ~13 s), but wander rejoined the path at
// once and walked 43 m while the clothes, the boots and the foot pose were still changing; the feet loop even pressed f1 (a press left over from
// the Naked outfit) while the boots were going on, and f3 only at 10:58:51. Now, before wander / roam walks off:
//   1. wait while an outfit change is running or due (an outfit job, the redress after an adult pose, a zone / beach change),
//   2. then, for a change seen, wait until the feet code has VERIFIED the foot pose for the footwear actually worn (`feet fit verified`).
// Both are states that pulse (SimPace.Until wakes on every sim change and every 250 ms), no fixed timer; the one upper bound is a logged fallback
// (OutfitSettleCapMs, stretched by the server speed) so wander can never hang. FeetAuto holds its press while an outfit change runs (OutfitChanging).
namespace GalatayText;

public static partial class Program
{
    internal const int OutfitSettleCapMs = 90000;

    /// <summary>Pure (tested): why an outfit change counts as active, or null. The job's post-steps (ears, collar) are cosmetic and do not hold a walk.</summary>
    internal static string OutfitChangeActiveWhy(string jobState, string jobName, bool redressRunning, bool redressDue, bool zoneChangeBusy)
        => jobState is "starting" or "walking" or "swapping" ? $"outfit job '{jobName}' is {jobState}"
         : redressRunning ? "the re-dress after an adult pose is running"
         : redressDue ? "the re-dress after an adult pose is due"
         : zoneChangeBusy ? "a zone / beach outfit change is running"
         : null;

    /// <summary>Pure (tested): what a walk waits for now. outfitWhy = an outfit change is active; armed = one was seen during this wait; feetWhy = the feet are not settled.
    /// null = go. With nothing changing and nothing seen, a walk never waits for the feet (they may be unverified for other reasons).</summary>
    internal static string OutfitWalkWait(string outfitWhy, bool armed, string feetWhy)
        => outfitWhy ?? (armed ? feetWhy : null);

    static string OutfitChangeActiveNow()
    {
        try
        {
            var j = outfitJob;
            bool due = nakedRedressOutfit != null && DateTime.Now >= nakedRetryAt
                && NakedRedressDue(nakedRedressOutfit, nakedFlowBusy, client.Self.SittingOn != 0, SexualPoseRunningNow(), (DateTime.Now - nakedAt).TotalSeconds, false, QuickRelogSet(QuickRelogPath)).due;
            return OutfitChangeActiveWhy(j?.State, j?.Name, Volatile.Read(ref nakedRedressBusy) == 1, due, beachOutfitBusy);
        }
        catch { return null; }
    }

    /// <summary>Called where wander / roam would walk off (after a stand-up, before each leg): holds while an outfit change runs, then until the feet fit is verified.</summary>
    static async Task OutfitSettledBeforeWalk(string where, CancellationToken ct)
    {
        if (!LoggedIn || OutfitChangeActiveNow() == null) return;
        bool armed = false; string last = null; var t0 = DateTime.Now;
        string Wait()
        {
            if (!LoggedIn || wanderPause != null) return null;   // a pause / logout ends the wait (the loop handles it)
            var ow = OutfitChangeActiveNow(); armed |= ow != null;
            var fw = armed && ow == null ? feetSvc.SettledNow().why : null;
            var w = OutfitWalkWait(ow, armed, fw);
            if (w != last) { last = w; if (w != null) Log("walk", $"{where}: waiting before walking: {w}"); }
            return w;
        }
        bool ok = await SimPace.Until(() => Wait() == null, OutfitSettleCapMs, ct);
        var secs = (DateTime.Now - t0).TotalSeconds;
        if (ok) Log("walk", $"{where}: outfit and feet settled after {secs:F1} s; walking on");
        else Log("walk", $"{where}: FALLBACK after {secs:F0} s: still waiting for '{last}'; walking on anyway");
    }
}
