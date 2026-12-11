// LoginVeilRecover.cs (2026-11-30, David at the 16:03:31 login: "you are flashing us").
// Evidence (textclient.log 16:02:30-16:09:10 PT): the logout started 16:02:30; at 16:02:31 the caps rate limiter queue was full (roaming over four
// regions had kept it full on and off since 15:39). The EvoX ear/lash step attached its HUD, which took ~25 s to arrive, hit its own 25 s cap
// ("evox for logout: failed: A task was canceled") and detached the HUD 0.3 s after it rezzed: the sim answered "Cannot create requested inventory"
// (the HUD's save-back; both times this alert was ever logged, Nov 16 16:11:38 and Nov 30 16:02:56, it came in the same second as that HUD detach).
// The veil's COF link then waited 20 s on the same saturated inventory traffic and timed out (0/1 added, "Failed to fetch inventory descendants:
// A task was canceled" = our own 20 s deadline), and the logout went ahead with NO veil and no marker for the next login. At login the sim was just
// as slow: the Kay body pieces were not seen 30 s after login-cover sent them (only a manual outfit_wear 'Android' fixed it), the real head arrived
// at +174 s, and the hair and teeth stashed at logout were held for a veil-off that never came, then never re-sent (worn by hand at 16:08-16:09).
// Now: (1) the veil step is retried with backoff for a bounded time; if it still fails, the fallback writes run/veil-missed and puts the early-stashed
// hair and teeth back with the head; (2) a login that finds no veil (marker, or the Current Outfit has no veil link) puts the veil on first thing
// and holds it until the body pieces are attached; (3) login-cover re-sends missing body pieces at +30 s and re-wears the outfit at +50 s;
// (4) stashed items are restored after login with retries and verified; (5) the EvoX HUD is never detached in the second it rezzes.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;
namespace GalatayText;

internal static class VeilRecover
{
    // logout veil retries: 2 s, 4 s, 8 s, 8 s ... while the next wait still fits in the budget (counted from the first failure)
    internal const int LogoutRetryBudgetMs = 40000, LogoutRetryBaseMs = 2000, LogoutRetryMaxDelayMs = 8000;
    /// <summary>Pure (tested): the wait before veil try number failedTries+1 (exponential backoff, capped).</summary>
    internal static int RetryDelayMs(int failedTries, int baseMs = LogoutRetryBaseMs, int maxMs = LogoutRetryMaxDelayMs)
        => (int)Math.Min(maxMs, (long)Math.Max(0, baseMs) << Math.Clamp(failedTries - 1, 0, 16));
    /// <summary>Pure (tested): is another retry allowed? Its wait must end inside the budget.</summary>
    internal static bool RetryDue(long elapsedMs, int nextDelayMs, int budgetMs) => budgetMs > 0 && elapsedMs + nextDelayMs <= budgetMs;

    // 2026-12-11 (task 5, proposal 002): a refused COF link create is answered by the server with an AlertMessage ("Cannot create
    // requested inventory.") within ~1 s, but CreateLinkAsync never hears it (AIS3: the POST hangs; UDP: the creation callback
    // never fires), so each attempt sat out its 20 s cap — three times at the Dec 11 11:48 logout, and the same shape at 09:21
    // and on Dec 8 08:40. Attempts are now classified, and the retry policy follows the verdict: a refusal is a server answer,
    // not a slow server, so it is not retried like one.
    internal enum AttemptVerdict { Success, Refused, TimedOut, Failed }
    internal const string CreateRefusalText = "Cannot create requested inventory";
    /// <summary>Pure (tested): is this server alert the inventory service refusing a create?</summary>
    internal static bool IsCreateRefusal(string message) => message != null && message.Contains(CreateRefusalText, StringComparison.Ordinal);
    /// <summary>Pure (tested): an attempt's verdict. A verified link beats a stray alert (a detach save-back refusal can land in
    /// the same second as a good create); a refusal alert beats the deadline (the server answered — waiting was never going to help).</summary>
    internal static AttemptVerdict Classify(bool allLinked, bool refusalSeen, bool deadlineHit)
        => allLinked ? AttemptVerdict.Success : refusalSeen ? AttemptVerdict.Refused : deadlineHit ? AttemptVerdict.TimedOut : AttemptVerdict.Failed;

    internal const int RefusedRetryBudgetMs = 15000, RefusedDelayFactor = 3;
    /// <summary>Pure (tested): the wait before the next try after a failure with this verdict. A refusal gets one longer wait
    /// (3x the base: the Nov 30 save-back collision was momentary); a timeout keeps the usual backoff.</summary>
    internal static int RetryDelayFor(AttemptVerdict verdict, int failedTries, int baseMs = LogoutRetryBaseMs)
        => RetryDelayMs(failedTries, verdict == AttemptVerdict.Refused ? baseMs * RefusedDelayFactor : baseMs);
    /// <summary>Pure (tested): may a failed attempt be retried? A refusal earns exactly one more try, and only while the veil step
    /// stays inside the refused budget (~15 s: a logout never hangs on a server that already said no); a timeout or a plain
    /// failure keeps the bounded backoff budget.</summary>
    internal static bool RetryAllowed(AttemptVerdict verdict, int failedTries, long elapsedMs, int nextDelayMs, int budgetMs = LogoutRetryBudgetMs)
        => verdict switch
        {
            AttemptVerdict.Refused => failedTries < 2 && RetryDue(elapsedMs, nextDelayMs, RefusedRetryBudgetMs),
            AttemptVerdict.TimedOut or AttemptVerdict.Failed => RetryDue(elapsedMs, nextDelayMs, budgetMs),
            _ => false,
        };
    /// <summary>Pure (tested): the one-line verdict every veil attempt ends with in the log.</summary>
    internal static string Describe(AttemptVerdict verdict, double seconds) => verdict switch
    {
        AttemptVerdict.Success => $"linked in {seconds:F1} s",
        AttemptVerdict.Refused => $"refused by server in {seconds:F1} s",
        AttemptVerdict.TimedOut => $"timed out after {seconds:F1} s",
        _ => $"failed after {seconds:F1} s",
    };

    internal const int LoginVeilOnTries = 3;
    /// <summary>Pure (tested): put the veil on at login? The last logout missed it (marker), or the Current Outfit was really read (it has object
    /// links: an empty first read means "not loaded yet") and holds no veil link. Once per login, and only while the veil is not worn.</summary>
    internal static bool PutVeilOnAtLogin(bool missedMarker, int? cofObjectLinks, bool veilLinkFound, bool veilWorn, bool started)
        => !started && !veilWorn && !veilLinkFound && (missedMarker || cofObjectLinks > 0);

    /// <summary>Pure (tested): the body pieces (cover set: mesh body, add-on, hands, feet, hips, skeleton, Kisser) of the Current Outfit that are not
    /// worn yet. Not the real head (HeadsNotAttached waits for it), not the Lelutka head parts (eyes, teeth: they go with the head), not held items.</summary>
    internal static List<string> BodyNotAttached(IEnumerable<(UUID Item, string Name)> cof, ISet<UUID> worn, Func<string, int> rank, Func<UUID, bool> held = null)
        => (cof ?? Enumerable.Empty<(UUID, string)>())
            .Where(x => x.Item != UUID.Zero && LoginCover.IsCover(x.Name, rank) && !LoginOrder.IsRealHead(x.Name)
                        && (x.Name ?? "").IndexOf("lel evox", StringComparison.OrdinalIgnoreCase) < 0
                        && !(held?.Invoke(x.Item) ?? false) && !(worn?.Contains(x.Item) ?? false))
            .Select(x => x.Name).Distinct().ToList();

    internal enum CoverStep { Wait, Reattach, WearOutfit, GiveUp }
    internal const double CoverReattachSec = 30, CoverWearOutfitSec = 50, CoverGiveUpSec = 150;
    /// <summary>Pure (tested): login-cover's next step while body pieces it sent are still not seen. At +30 s send them again; at +50 s wear the
    /// current outfit again (the 16:04:06 manual outfit_wear is what fixed it), unless the login veil is worn (an outfit wear swaps layers and
    /// could take the veil off over a missing body): then send them a second time instead. A manual outfit change during login counts as the
    /// re-wear; any running outfit change is waited for; past +150 s stop and say so.
    /// 2026-11-30 17:32 login (LoginPace.cs): every wait is stretched by the sim's measured attach pace (<paramref name="scale"/>, 1 = as before),
    /// <paramref name="recovered"/> (LoginPace.RecoveryResendDue: the sim answers again after a stall) re-sends at once, and a second re-send or
    /// the re-wear waits at least LoginPace.ResendGapSec x scale after our last send.</summary>
    internal static CoverStep CoverResendStep(double sinceLoginSec, int missing, int reattaches, bool reworn, bool outfitChangeBusy, bool manualOutfitDuringLogin, bool haveOutfitName, bool loginVeilWorn,
                                              double scale = 1, bool recovered = false, double sinceLastSendSec = double.PositiveInfinity)
    {
        scale = double.IsNaN(scale) ? 1 : Math.Clamp(scale, 1, LoginPace.MaxScale);
        if (missing <= 0) return CoverStep.Wait;
        if (sinceLoginSec >= CoverGiveUpSec * scale) return CoverStep.GiveUp;
        if (recovered) return CoverStep.Reattach;
        if (sinceLoginSec < CoverReattachSec * scale) return CoverStep.Wait;
        if (reattaches == 0) return CoverStep.Reattach;
        if (outfitChangeBusy || sinceLoginSec < CoverWearOutfitSec * scale || sinceLastSendSec < LoginPace.ResendGapSec * scale) return CoverStep.Wait;
        if (loginVeilWorn) return reattaches < 2 ? CoverStep.Reattach : CoverStep.Wait;
        if (!reworn && !manualOutfitDuringLogin && haveOutfitName) return CoverStep.WearOutfit;
        return CoverStep.Wait;
    }

    internal const double StashRestoreRetrySec = 12, StashRestoreMaxSec = 300; internal const int StashRestoreMaxTries = 6;
    /// <summary>Pure (tested): may the stash restore (after the login veil step ends) attach the missing stashed items now? Not while the veil is
    /// still worn (they would float on an invisible body), not before the real head is on when a head part is missing (hair and teeth go with
    /// the head), not during an outfit change (it may put them on itself; it is re-checked after); at most one try per StashRestoreRetrySec.</summary>
    internal static (bool attach, string wait) StashRestoreStep(int missing, bool headPartMissing, bool headWorn, bool veilWorn, bool outfitChangeBusy, int tries, double sinceLastTrySec, double scale = 1)
    {   // scale: LoginPace (a slow sim gets longer between tries, not more tries into a queue it has not worked through)
        if (missing <= 0) return (false, "done");
        if (tries >= StashRestoreMaxTries) return (false, "GIVE UP");
        if (veilWorn) return (false, "the veil is still on");
        if (headPartMissing && !headWorn) return (false, "waiting for the real head (hair and teeth go with it)");
        if (outfitChangeBusy) return (false, "an outfit change is running");
        if (tries > 0 && sinceLastTrySec < StashRestoreRetrySec * (double.IsNaN(scale) ? 1 : Math.Clamp(scale, 1, LoginPace.MaxScale))) return (false, "waiting for the last attach");
        return (true, null);
    }

    internal const int EvoxHudSettleMs = 2000, EvoxHudSeenWaitMs = 3000;
    /// <summary>Pure (tested): how long to wait before detaching the EvoX HUD we attached. Seen: until it has been worn EvoxHudSettleMs (the sim saves
    /// it back on detach; detaching it in the second it rezzed gave "Cannot create requested inventory"). Not seen yet: poll up to EvoxHudSeenWaitMs.</summary>
    internal static int EvoxDetachWaitMs(double? msSinceSeen, double msWaitedForSeen)
        => msSinceSeen is double s ? (int)Math.Max(0, EvoxHudSettleMs - s) : (msWaitedForSeen < EvoxHudSeenWaitMs ? 100 : 0);
}

public static partial class Program
{
    /// <summary>Logout fallback when the veil still is not on after the retries: run/veil-missed for the next login (veil on first thing, body
    /// held covered), and the hair / teeth taken off early go back on with the head (it stays on), so they are not left off.</summary>
    static async Task LoginVeilNotOnFallback(string why)
    {
        using var capsPriority = LibreMetaverse.CapsRateLimiter.PriorityScope();   // caps priority lane (libremetaverse-caps-lanes.patch): never behind bulk traffic
        Log("login-veil", $"veil NOT on for logout: {why}; fallback: run/veil-missed written, the next login puts the veil on first thing and keeps the body covered until the body pieces are on");
        try { File.WriteAllText(LoginVeilMissedPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} veil not on: {why}\n"); } catch (Exception ex) { Log("warn", "veil-missed marker write failed: " + ex.Message); }
        var early = loginVeilEarlyStash ?? new(); if (early.Count == 0 || !LoggedIn) return;
        try
        {
            foreach (var x in early) loginVeilHeld.TryRemove(x.Item, out _);
            LoginVeilAttachDirect(early, "logout fallback: no veil, so hair and teeth stay with the head");
            for (int i = 0; i < 80 && LoggedIn; i++) { var w = WornPrims().Select(AttachItemId).ToHashSet(); if (early.All(x => w.Contains(x.Item))) break; await Task.Delay(Jitter.Of(100)); }
            var worn = WornPrims().Select(AttachItemId).ToHashSet(); var miss = early.Where(x => !worn.Contains(x.Item)).ToList();
            if (miss.Count == 0) { try { File.Delete(LoginVeilStashFile); } catch { } Log("login-veil", $"logout fallback: {early.Count} head part(s) back on, stash file removed"); }
            else Log("login-veil", $"logout fallback: not back on before the logout: {string.Join("; ", miss.Select(x => x.Name))} (stash file kept: the next login restores them)");
        }
        catch (Exception ex) { Log("login-veil", "logout fallback re-attach failed: " + ex.GetBaseException().Message); }
    }

    /// <summary>Login: the veil was not on at logout (or is not in the Current Outfit): put it on now, so the first bake hides the base body.</summary>
    static async Task<bool> LoginVeilOnAtLogin(UUID id, Task<InventoryItem> itemTask, DateTime t0, CancellationToken ct)
    {
        using var capsPriority = LibreMetaverse.CapsRateLimiter.PriorityScope();   // caps priority lane (libremetaverse-caps-lanes.patch): never behind bulk traffic
        for (int t = 1; t <= VeilRecover.LoginVeilOnTries && LoggedIn; t++)
        {
            try
            {
                InventoryItem it = null; try { it = itemTask != null ? await itemTask : null; } catch { }
                it ??= await FetchItemRO(id, ct);
                if (it == null) { Log("login-veil", $"veil on at login, try {t}: veil item {id} not returned by the inventory fetch"); }
                else
                {
                    if (!LoginVeilWorn(id)) client.Appearance.AddToOutfit(new List<InventoryItem> { it }, false);
                    var outcome = await CofLinksOnBatchTimed(new List<InventoryItem> { it }, null, "login veil on at login", ct, readTimeoutMs: 6000, createTimeoutMs: 8000, failFastOnRefusal: true);
                    var add = outcome.Text;
                    Log("login-veil", $"veil link attempt at login: {VeilRecover.Describe(outcome.Verdict, outcome.Seconds)}{(outcome.Verdict == VeilRecover.AttemptVerdict.Success ? "" : $"; AIS3 {(outcome.AisAvailable ? "available" : "not available")}")}");
                    // 2026-12-11 (task 5): the worn state (appearance-side, no folder read) is enough to bake on. The folder verify
                    // read used to gate this and took up to 6 s of the Dec 11 login's 20.6 s veil landing; it still runs, as a
                    // background confirmation (VeilLinkBackgroundCheck). If the veil is not worn yet, the try counts as failed
                    // and the loop retries, as before.
                    if (LoginVeilWorn(id))
                    {
                        await RebakeNow("login veil on at login");
                        Log("login-veil", $"veil put ON at login at +{(DateTime.Now - t0).TotalSeconds:F1} s (try {t}; {add}): the body stays covered until the body pieces and garments are on");
                        VeilLinkBackgroundCheck(id, ct);
                        return true;
                    }
                    Log("login-veil", $"veil on at login, try {t}: not linked yet ({add})");
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Log("login-veil", $"veil on at login, try {t} failed: " + ex.GetBaseException().Message); }
            try { await Task.Delay(Jitter.Of(VeilRecover.RetryDelayMs(t)), ct); } catch { break; }
        }
        Log("login-veil", $"veil NOT on at login after {VeilRecover.LoginVeilOnTries} tries: the body pieces are re-sent by login-cover");
        return false;
    }

    /// <summary>After a login veil-on confirmed by the worn state: confirm the COF link from the folder, in the background. It used to
    /// gate the bake (up to 6 s of the Dec 11 login's 20.6 s veil landing); now it only reports.</summary>
    static void VeilLinkBackgroundCheck(UUID id, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var cof = await CofFolder(ct); if (cof == null) return;
                var (kids, ok) = await ReadFolderTimed(cof.UUID, ct, 6000);
                bool linked = ok && kids.OfType<InventoryItem>().Any(l => l.IsLink() && l.AssetUUID == id);
                Log("login-veil", linked ? "veil link at login confirmed in the Current Outfit (background check)"
                                         : "veil link at login NOT seen in the Current Outfit (background check): the veil is worn; the link may land late");
            }
            catch { }
        });
    }

    /// <summary>After the login veil step (any outcome): put the stashed items back that are still missing, with retries, and verify. Items whose
    /// COF link is gone (an outfit change took them out) are dropped. The stash file is removed once all are back or the restore gives up.</summary>
    static async Task LoginVeilStashRestore(List<LoginVeil.Stashed> stash, DateTime t0)
    {
        using var capsPriority = LibreMetaverse.CapsRateLimiter.PriorityScope();   // caps priority lane (libremetaverse-caps-lanes.patch): never behind bulk traffic
        if (stash == null || stash.Count == 0) return;
        int gen = Volatile.Read(ref loginVeilGen); bool Current() => LoggedIn && !shuttingDown && gen == Volatile.Read(ref loginVeilGen);
        var veil = LoginVeilItem(); int tries = 0; DateTime lastTry = DateTime.MinValue, start = DateTime.Now; string lastWait = null;
        var todo = stash.GroupBy(x => x.Item).Select(g => g.First()).ToList();
        while (Current() && (DateTime.Now - start).TotalSeconds < VeilRecover.StashRestoreMaxSec)
        {
            var worn = WornPrims().Select(AttachItemId).ToHashSet();
            var miss = todo.Where(x => !worn.Contains(x.Item)).ToList();
            bool headWorn = true;
            if (miss.Count > 0)
            {   // the Current Outfit says what is still ours to put back (an outfit change may have dropped an item) and which real head to wait for
                try
                {
                    using var cts = new CancellationTokenSource(Jitter.Of(6000)); var cof = await CofFolder(cts.Token);
                    if (cof != null)
                    {
                        var (kids, ok) = await ReadFolderTimed(cof.UUID, cts.Token, 5000);
                        var links = kids.OfType<InventoryItem>().Where(l => l.IsLink()).ToList();
                        if (ok && links.Count > 0)
                        {
                            var linked = links.Select(l => l.AssetUUID).ToHashSet();
                            var gone = miss.Where(x => !linked.Contains(x.Item)).ToList();
                            if (gone.Count > 0) { Log("login-veil", $"stash restore: no longer in the outfit, not put back: {string.Join("; ", gone.Select(x => x.Name))}"); todo = todo.Except(gone).ToList(); miss = miss.Except(gone).ToList(); }
                            headWorn = LoginVeil.HeadsNotAttached(links.Select(l => (l.AssetUUID, l.Name)), worn).Count == 0;
                        }
                    }
                }
                catch { }
            }
            bool headPart = miss.Any(x => LoginVeil.IsLooseHeadPart(x.Name));
            var (attach, wait) = VeilRecover.StashRestoreStep(miss.Count, headPart, headWorn, veil != UUID.Zero && LoginVeilWorn(veil), OutfitChangeActive || outfitJob is { Running: true }, tries, (DateTime.Now - lastTry).TotalSeconds, loginPaceScale);
            if (wait == "done") { Log("login-veil", tries == 0 ? $"stash: all {todo.Count} back on by +{(DateTime.Now - t0).TotalSeconds:F1} s" : $"stash restore: all {todo.Count} back on at +{(DateTime.Now - t0).TotalSeconds:F1} s after {tries} attach tr{(tries == 1 ? "y" : "ies")} (verified worn)"); break; }
            if (wait == "GIVE UP") { Log("warn", $"stash restore: NOT back on after {tries} tries: {string.Join("; ", miss.Select(x => x.Name))}"); break; }
            if (attach)
            {
                tries++; lastTry = DateTime.Now; lastWait = null;
                Log("login-veil", $"stash restore try {tries} at +{(DateTime.Now - t0).TotalSeconds:F1} s: attaching {string.Join("; ", miss.Select(x => x.Name))}");
                try { using var cts = new CancellationTokenSource(SimPace.Ms(20000)); await LoginVeilAttach(miss, $"stash restore try {tries}", cts.Token); } catch (Exception ex) { Log("login-veil", "stash restore attach failed: " + ex.GetBaseException().Message); }
            }
            else if (wait != lastWait && wait != "waiting for the last attach") { lastWait = wait; Log("login-veil", $"stash restore waits at +{(DateTime.Now - t0).TotalSeconds:F1} s: {wait} ({miss.Count} missing)"); }
            await SimPace.Settle(2000);   // each pass may read the Current Outfit: paced, stretched by server speed
        }
        // a logout meanwhile writes a new stash file: never delete that one
        if (Current()) { try { File.Delete(LoginVeilStashFile); } catch { } }
    }
}
