using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GalatayText;
using LibreMetaverse;
using Xunit;
// 2026-11-30 16:02:30 logout / 16:03:31 login (David: "you are flashing us"): the veil's COF link timed out under a full caps queue and the
// logout went ahead with no veil; at login the Kay body pieces were not seen for 30+ s and the hair and teeth stashed at logout never came back.
public class LoginVeilRecoverTests
{
    static string Root() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(Path.Combine(d.FullName, "textclient/galatay-text"))) d = d.Parent; return d!.FullName; }
    static string Src(string f) => File.ReadAllText(Path.Combine(Root(), "textclient/galatay-text", f));

    [Fact] public async Task Logout_AFailedVeilIsRetriedWithBackoff_ThenTheStashRuns()
    {
        var steps = new List<string>(); int calls = 0; var waits = new List<int>(); string failed = null;
        var ok = await LoginVeil.LogoutCore(null, 0, () => { steps.Add("veil"); return Task.FromResult(++calls >= 3); }, () => { steps.Add("stash"); return Task.CompletedTask; },
            veilFailed: w => { failed = w; return Task.CompletedTask; }, veilRetryBudgetMs: 5000, veilRetryBaseMs: 20, veilRetry: (n, d) => waits.Add(d));
        Assert.True(ok); Assert.Equal(new[] { "veil", "veil", "veil", "stash" }, steps); Assert.Null(failed);
        Assert.Equal(new[] { 20, 40 }, waits);   // backoff doubles
    }

    [Fact] public async Task Logout_AVeilThatNeverGoesOn_StopsInsideTheBudget_RunsTheFallback_AndTakesNothingOff()
    {
        var steps = new List<string>(); string failed = null; var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = await LoginVeil.LogoutCore(null, 0, () => { steps.Add("veil"); return Task.FromResult(false); }, () => { steps.Add("stash"); return Task.CompletedTask; },
            veilFailed: w => { failed = w; return Task.CompletedTask; }, veilRetryBudgetMs: 300, veilRetryBaseMs: 20);
        Assert.False(ok); Assert.DoesNotContain("stash", steps); Assert.True(steps.Count >= 3, string.Join(",", steps));
        Assert.NotNull(failed); Assert.Contains("veil not on after", failed);
        Assert.InRange(sw.ElapsedMilliseconds, 0, 2000);
    }

    [Fact] public async Task Logout_ADisconnectDuringTheRetries_IsReportedAsMissed_NotRetriedForever()
    {
        bool up = true; string missed = null, failed = null; int calls = 0;
        var ok = await LoginVeil.LogoutCore(null, 0, () => { if (++calls == 2) up = false; return Task.FromResult(false); }, () => Task.CompletedTask,
            connected: () => up, veilMissed: s => missed = s, veilFailed: w => { failed = w; return Task.CompletedTask; }, veilRetryBudgetMs: 5000, veilRetryBaseMs: 10);
        Assert.False(ok); Assert.Equal(2, calls); Assert.NotNull(missed); Assert.Null(failed);
    }

    [Fact] public void Backoff_DoublesAndCaps_AndTheBudgetIsBounded()
    {
        Assert.Equal(new[] { 2000, 4000, 8000, 8000 }, new[] { 1, 2, 3, 4 }.Select(n => VeilRecover.RetryDelayMs(n)).ToArray());
        Assert.True(VeilRecover.RetryDue(30000, 8000, VeilRecover.LogoutRetryBudgetMs));
        Assert.False(VeilRecover.RetryDue(35000, 8000, VeilRecover.LogoutRetryBudgetMs));
        Assert.False(VeilRecover.RetryDue(0, 0, 0));
        Assert.InRange(VeilRecover.LogoutRetryBudgetMs, 10000, 60000);
    }

    [Fact] public void Logout_IsWiredToTheFallback_AndTheFallbackWritesTheMarkerAndRestoresTheHeadParts()
    {
        var v = Src("LoginVeil.cs"); var r = Src("LoginVeilRecover.cs");
        Assert.Contains("veilFailed: LoginVeilNotOnFallback", v);
        Assert.Contains("File.WriteAllText(LoginVeilMissedPath", r);
        Assert.Contains("LoginVeilAttachDirect(early", r);
    }

    [Fact] public void Login_NoVeilLinkOrAMissedMarker_PutsTheVeilOnOnce()
    {
        Assert.True(VeilRecover.PutVeilOnAtLogin(false, 12, false, false, false));    // the 16:03:31 login: COF read, no veil link
        Assert.True(VeilRecover.PutVeilOnAtLogin(true, null, false, false, false));   // marker from the logout fallback
        Assert.False(VeilRecover.PutVeilOnAtLogin(false, 0, false, false, false));    // an empty first read: COF not loaded yet
        Assert.False(VeilRecover.PutVeilOnAtLogin(false, null, false, false, false));
        Assert.False(VeilRecover.PutVeilOnAtLogin(false, 12, true, false, false));    // veil link there: the normal path
        Assert.False(VeilRecover.PutVeilOnAtLogin(true, 12, false, true, false));     // already worn
        Assert.False(VeilRecover.PutVeilOnAtLogin(true, 12, false, false, true));     // once per login
        Assert.Contains("VeilRecover.PutVeilOnAtLogin(", Src("LoginVeil.cs"));
    }

    static readonly UUID BodyId = UUID.Random(), HandId = UUID.Random(), HeadId = UUID.Random(), TeethId = UUID.Random(), ShirtId = UUID.Random(), KisserId = UUID.Random();
    static List<(UUID, string)> KayCof() => new() { (BodyId, "MISAKI -Kay Body V-Tech"), (HandId, "MISAKI -Kay HandR"), (HeadId, "/ HEAD / lel evox / AVALON 4.0"),
        (TeethId, "/ GUMS / TEETH / lel evox 4.0"), (ShirtId, "TETRA - Chill T-Shirt"), (KisserId, "-Pretty Liars- Real Kisser V7.0 [FEMALE HEAD]") };

    [Fact] public void Login_TheBodyPiecesNotWorn_AreNamed_ButNotTheHeadPartsOrClothes()
    {
        var miss = VeilRecover.BodyNotAttached(KayCof(), new HashSet<UUID> { HandId }, Program.OutfitSendRank);
        Assert.Contains("MISAKI -Kay Body V-Tech", miss); Assert.Contains("-Pretty Liars- Real Kisser V7.0 [FEMALE HEAD]", miss);
        Assert.DoesNotContain("MISAKI -Kay HandR", miss); Assert.DoesNotContain("/ HEAD / lel evox / AVALON 4.0", miss);
        Assert.DoesNotContain("/ GUMS / TEETH / lel evox 4.0", miss); Assert.DoesNotContain("TETRA - Chill T-Shirt", miss);
        Assert.Empty(VeilRecover.BodyNotAttached(KayCof(), new HashSet<UUID> { BodyId, HandId, KisserId }, Program.OutfitSendRank));
        Assert.DoesNotContain("MISAKI -Kay Body V-Tech", VeilRecover.BodyNotAttached(KayCof(), new HashSet<UUID>(), Program.OutfitSendRank, id => id == BodyId));
    }

    [Fact] public void Login_TheVeilWaitsForTheBodyPieces_AndPastTheHoldStaysOn()
    {
        var none = new List<LoginVeil.Garment>(); var body = new[] { "MISAKI -Kay Body V-Tech" };
        var (rel, why) = LoginVeil.ReleaseWithHead(none, 10, false, null, null, body);
        Assert.False(rel); Assert.Contains("waiting for the body pieces", why);
        (rel, why) = LoginVeil.ReleaseWithHead(none, LoginVeil.MaxHoldStashedSec + 1, false, null, null, body);
        Assert.False(rel); Assert.StartsWith("KEEP", why);   // never the base body
        (rel, _) = LoginVeil.ReleaseWithHead(none, 10, false, null, null, Array.Empty<string>());
        Assert.True(rel);
        (rel, why) = LoginVeil.ReleaseWithHead(none, 10, false, new[] { "/ HEAD / lel evox / AVALON 4.0" }, null, body);
        Assert.False(rel); Assert.Contains("real head", why);
    }

    [Fact] public void Login_AKeptVeilIsStillWatched_NotAbandoned()
    {
        var v = Src("LoginVeil.cs");
        Assert.DoesNotContain("if (w.StartsWith(\"KEEP\")) { off = false; break; }", v);
        Assert.Contains("still watching until", v);
    }

    [Fact] public void LoginCover_MissingBodyPieces_AreResent_ThenTheOutfitIsWornAgain()
    {
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(20, 12, 0, false, false, false, true, false));
        Assert.Equal(VeilRecover.CoverStep.Reattach, VeilRecover.CoverResendStep(30.1, 12, 0, false, false, false, true, false));
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(40, 12, 1, false, false, false, true, false));
        Assert.Equal(VeilRecover.CoverStep.WearOutfit, VeilRecover.CoverResendStep(50, 12, 1, false, false, false, true, false));
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(60, 12, 1, true, false, false, true, false));      // once
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(60, 12, 1, false, true, false, true, false));      // an outfit change runs
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(60, 12, 1, false, false, true, true, false));      // manual outfit_wear did it
        Assert.Equal(VeilRecover.CoverStep.Reattach, VeilRecover.CoverResendStep(60, 12, 1, false, false, false, true, true));  // veil on: no layer swap
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(70, 12, 2, false, false, false, true, true));
        Assert.Equal(VeilRecover.CoverStep.GiveUp, VeilRecover.CoverResendStep(151, 12, 2, true, false, false, true, false));
        Assert.Equal(VeilRecover.CoverStep.Wait, VeilRecover.CoverResendStep(100, 0, 0, false, false, false, true, false));
        var c = Src("LoginCover.cs");
        Assert.Contains("VeilRecover.CoverResendStep(", c); Assert.Contains("WearOutfitWithHuds(outfit, keepColor: true)", c);
    }

    [Fact] public void StashRestore_HairAndTeethWaitForTheHeadAndTheVeil_ThenRetryUntilWorn()
    {
        Assert.Equal((false, "done"), VeilRecover.StashRestoreStep(0, true, false, false, false, 0, 0));
        Assert.False(VeilRecover.StashRestoreStep(2, true, true, true, false, 0, 99).attach);     // veil still on: they would float
        Assert.False(VeilRecover.StashRestoreStep(2, true, false, false, false, 0, 99).attach);   // hair and teeth go with the head
        Assert.True(VeilRecover.StashRestoreStep(2, false, false, false, false, 0, 99).attach);   // not head parts: no head wait
        Assert.False(VeilRecover.StashRestoreStep(2, true, true, false, true, 0, 99).attach);     // an outfit change runs
        Assert.True(VeilRecover.StashRestoreStep(2, true, true, false, false, 0, 0).attach);      // the first try at once
        Assert.False(VeilRecover.StashRestoreStep(1, true, true, false, false, 1, 3).attach);     // the 16:08 hair: give the attach time
        Assert.True(VeilRecover.StashRestoreStep(1, true, true, false, false, 1, VeilRecover.StashRestoreRetrySec).attach);   // then retry
        Assert.Equal("GIVE UP", VeilRecover.StashRestoreStep(1, true, true, false, false, VeilRecover.StashRestoreMaxTries, 99).wait);
        var v = Src("LoginVeil.cs");
        Assert.Contains("LoginVeilStashRestore(stash, t0)", v); Assert.DoesNotContain("LoginVeilStashDone", v);
        Assert.Contains("if (Current()) { try { File.Delete(LoginVeilStashFile)", Src("LoginVeilRecover.cs"));   // a newer logout's stash file is never deleted
    }

    [Fact] public void RefusalAlert_IsRecognised_AndAttemptsAreClassified()
    {
        // the server's answer to a refused COF link create (Dec 11 11:48 / 09:21, Dec 8 08:40 logouts: ~1 s after each attempt)
        Assert.True(VeilRecover.IsCreateRefusal("Cannot create requested inventory."));
        Assert.True(VeilRecover.IsCreateRefusal("pre: Cannot create requested inventory. post"));
        Assert.False(VeilRecover.IsCreateRefusal("Home position set."));
        Assert.False(VeilRecover.IsCreateRefusal(null));
        Assert.False(VeilRecover.IsCreateRefusal(""));
        Assert.Equal(VeilRecover.AttemptVerdict.Success, VeilRecover.Classify(true, true, true));     // a verified link beats a stray alert
        Assert.Equal(VeilRecover.AttemptVerdict.Refused, VeilRecover.Classify(false, true, true));    // the server answered: refused
        Assert.Equal(VeilRecover.AttemptVerdict.Refused, VeilRecover.Classify(false, true, false));
        Assert.Equal(VeilRecover.AttemptVerdict.TimedOut, VeilRecover.Classify(false, false, true));
        Assert.Equal(VeilRecover.AttemptVerdict.Failed, VeilRecover.Classify(false, false, false));
    }

    [Fact] public void RetryPolicy_ARefusalGetsOneLongerWaitInsideAShortBudget_ATimeoutKeepsTheBackoff()
    {
        // refused: a longer wait than the timeout backoff's first step (the Nov 30 save-back collision was momentary)
        Assert.Equal(6000, VeilRecover.RetryDelayFor(VeilRecover.AttemptVerdict.Refused, 1));
        Assert.True(VeilRecover.RetryDelayFor(VeilRecover.AttemptVerdict.Refused, 1) > VeilRecover.RetryDelayFor(VeilRecover.AttemptVerdict.TimedOut, 1));
        Assert.Equal(60, VeilRecover.RetryDelayFor(VeilRecover.AttemptVerdict.Refused, 1, 20));   // scales with the caller's base, like the backoff
        // refused: exactly one more try, and only while the whole veil step stays inside the refused budget (~15 s)
        Assert.True(VeilRecover.RetryAllowed(VeilRecover.AttemptVerdict.Refused, 1, 1000, 6000));
        Assert.False(VeilRecover.RetryAllowed(VeilRecover.AttemptVerdict.Refused, 2, 1000, 6000));
        Assert.False(VeilRecover.RetryAllowed(VeilRecover.AttemptVerdict.Refused, 1, 12000, 6000));
        Assert.InRange(VeilRecover.RefusedRetryBudgetMs, 10000, 20000);
        // timeout: today's behaviour (2 s / 4 s / 8 s inside the 40 s budget), and success is never retried
        Assert.Equal(2000, VeilRecover.RetryDelayFor(VeilRecover.AttemptVerdict.TimedOut, 1));
        Assert.Equal(4000, VeilRecover.RetryDelayFor(VeilRecover.AttemptVerdict.TimedOut, 2));
        Assert.True(VeilRecover.RetryAllowed(VeilRecover.AttemptVerdict.TimedOut, 3, 30000, 8000));
        Assert.False(VeilRecover.RetryAllowed(VeilRecover.AttemptVerdict.TimedOut, 3, 35000, 8000));
        Assert.False(VeilRecover.RetryAllowed(VeilRecover.AttemptVerdict.Success, 1, 0, 2000));
        // the log line names the verdict
        Assert.Contains("refused by server", VeilRecover.Describe(VeilRecover.AttemptVerdict.Refused, 1.2));
        Assert.Contains("timed out", VeilRecover.Describe(VeilRecover.AttemptVerdict.TimedOut, 8));
        Assert.Contains("linked", VeilRecover.Describe(VeilRecover.AttemptVerdict.Success, 3.4));
    }

    [Fact] public async Task Logout_ARefusedVeil_GetsExactlyOneRetry_ThenTheFallback()
    {
        var steps = new List<string>(); string failed = null;
        var ok = await LoginVeil.LogoutCore(null, 0, () => { steps.Add("veil"); return Task.FromResult(false); }, () => { steps.Add("stash"); return Task.CompletedTask; },
            veilFailed: w => { failed = w; return Task.CompletedTask; }, veilRetryBaseMs: 20,
            verdictOf: () => VeilRecover.AttemptVerdict.Refused);
        Assert.False(ok); Assert.Equal(new[] { "veil", "veil" }, steps); Assert.NotNull(failed);   // initial try + one retry, nothing taken off
    }

    [Fact] public void VeilAttempts_FailFastOnTheRefusalAlert_AndTheVeilCallersUseTheShortWaits()
    {
        var f = Src("FastLayers.cs");
        Assert.Contains("failFastOnRefusal", f);
        Assert.Contains("VeilRecover.IsCreateRefusal(e.Message)", f);
        Assert.Contains("client.Self.AlertMessage += onAlert", f);
        Assert.Contains("client.Self.AlertMessage -= onAlert", f);
        Assert.Contains("createTimeoutMs: 8000", Src("LoginVeil.cs"));
        Assert.Contains("createTimeoutMs: 8000", Src("LoginVeilRecover.cs"));
        Assert.Contains("verdictOf:", Src("LoginVeil.cs"));
        Assert.Contains("VeilLinkBackgroundCheck", Src("LoginVeilRecover.cs"));   // the folder read confirms in the background, never gates the bake
    }

    [Fact] public void EvoxHud_IsNotDetachedInTheSecondItRezzed()
    {
        Assert.Equal(VeilRecover.EvoxHudSettleMs, VeilRecover.EvoxDetachWaitMs(0, 0));
        Assert.Equal(1500, VeilRecover.EvoxDetachWaitMs(500, 0));
        Assert.Equal(0, VeilRecover.EvoxDetachWaitMs(5000, 0));
        Assert.Equal(0, VeilRecover.EvoxDetachWaitMs((DateTime.Now - DateTime.MinValue).TotalMilliseconds, 0));   // worn before the step
        Assert.True(VeilRecover.EvoxDetachWaitMs(null, 0) > 0);                                  // not seen yet: poll for it
        Assert.Equal(0, VeilRecover.EvoxDetachWaitMs(null, VeilRecover.EvoxHudSeenWaitMs));     // ... capped
        Assert.Contains("await EvoxHudSettleBeforeDetach(hudSeenAt)", Src("LoginVeilEvox.cs"));
    }
}
