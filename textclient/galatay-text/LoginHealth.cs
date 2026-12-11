// LoginHealth.cs (2026-10-31 13:52-13:58 PT): two failures in one afternoon.
// 1. The embedded auto-relogin (RegionRestart.cs) fired 30 s after a NetworkTimeout while a deliberate logout + manual login
//    was in progress: it ignored run/deliberate-stop and overlapped the manual login, leaving a tangled session
//    (region '', pos 0,0,0, no caps, every worn name '?'). Now every pending auto-relogin carries a generation number;
//    a manual login or any logout bumps it (cancelling the pending one), deliberate-stop is honoured before each try,
//    and only one login runs at a time (loginGate).
// 2. A login can come back "OK" with no seed caps (seed request 404): empty region, 0 objects, no FetchInventory2 /
//    UploadBakedTexture. The veil/collar/EvoX steps then ran blind for minutes. Now a health check at +15 s marks such a
//    login FAILED (LoginFailedReason), the collar and EvoX steps stop with a clear message, and (only when deliberate-stop
//    is absent and no manual login/logout happened meanwhile) one automatic full disconnect + fresh login is tried.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    static long reloginGen;                                   // bumped by a manual login and by every logout
    static readonly SemaphoreSlim loginGate = new(1, 1);      // one login at a time (manual or automatic)
    internal static string LoginFailedReason;                 // set by the +15 s health check; null = healthy or unknown
    static int loginRecoveryUsed;                             // one automatic recovery per process
    internal const int LoginHealthDelaySec = 15;

    /// <summary>A manual login or any logout: cancel every pending auto-relogin.</summary>
    internal static long CancelPendingRelogin(string why)
    {
        var g = Interlocked.Increment(ref reloginGen);
        Log("disconnect", $"pending auto-relogin cancelled ({why})");
        return g;
    }

    /// <summary>Pure (tested): may a scheduled auto-relogin try go now? "go", "wait: reason" (check again shortly, the try is not
    /// used up) or "skip: reason" (give up for good). 2026-11-20: "another login is running" was a skip, so a login that then
    /// failed left nothing retrying; it is a wait now.</summary>
    internal static string EmbeddedReloginDecision(bool deliberateStop, bool loggedIn, long scheduledGen, long currentGen, bool loginRunning)
    {
        if (deliberateStop) return "skip: deliberate-stop marker present";
        if (scheduledGen != currentGen) return "skip: a manual login or logout happened since the disconnect";
        if (loggedIn) return "skip: already logged in again";
        if (loginRunning) return "wait: another login is running";
        return "go";
    }
    internal const int EmbeddedReloginWaitStepSec = 5, EmbeddedReloginWaitMaxSec = 120;

    /// <summary>Pure (tested): after a manual login, start a fresh auto-relogin? Only in the MCP connector (embedded relogin),
    /// only for a real login failure (not BUSY / REFUSED / OK, not a missing password: retrying cannot fix that), only when
    /// still logged out and with no deliberate-stop marker.</summary>
    internal static bool ManualLoginRearm(string result, bool loggedIn, bool deliberateStop, bool embedded)
    {
        if (!embedded || loggedIn || deliberateStop || result == null) return false;
        if (!result.StartsWith("FAILED", StringComparison.Ordinal)) return false;
        return !(result.Contains("secrets file", StringComparison.OrdinalIgnoreCase) || result.Contains("password empty", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Pure (tested): schedule a new auto-relogin loop? Not when one is already running for the same generation
    /// (a duplicate); yes when none runs, or the running one belongs to an older generation (it skips and ends on its own).</summary>
    internal static bool EmbeddedReloginScheduleNeeded(bool loopRunning, long runningGen, long currentGen)
        => !loopRunning || runningGen != currentGen;

    /// <summary>Pure (tested): null when the login looks healthy at +15 s, else why it failed.</summary>
    internal static string LoginHealthProblem(string region, int objectsKnown, bool hasFetchInventory2, bool hasUploadBakedTexture)
    {
        var p = new List<string>();
        if (string.IsNullOrWhiteSpace(region)) p.Add("region name unknown");
        if (objectsKnown <= 0) p.Add("0 objects");
        if (!hasFetchInventory2) p.Add("no FetchInventory2 cap");
        // 14:12 relog (David watching): a healthy login was marked FAILED for "no UploadBakedTexture cap" and the collar and
        // EvoX steps were skipped. That cap is legacy (server-side baking never uses it; regions stopped granting it), so it is
        // only informational now. The parameter stays so the call site and logs keep showing it.
        _ = hasUploadBakedTexture;
        // the region name alone can arrive without caps (13:57 seed 404): no FetchInventory2 = failed even with a region
        bool failed = p.Contains("region name unknown") || !hasFetchInventory2;
        return failed ? string.Join(", ", p) : null;
    }

    /// <summary>Pure (tested): the dead-session signature — the health check failed AND the sim never really served the
    /// session (the seed capability went unanswered: no FetchInventory2 cap and 0 objects). Such a circuit never recovers
    /// in place, so the recovery drops it at once instead of asking it to log out politely. 2026-12-11 14:43 (010): the
    /// graceful recovery logout waited on the dead circuit until its own NetworkTimeout (+24 s) before the 60 s recovery
    /// clock even started.</summary>
    internal static bool LoginHealthDeadSession(string region, int objectsKnown, bool hasFetchInventory2)
        => LoginHealthProblem(region, objectsKnown, hasFetchInventory2, false) != null && !hasFetchInventory2 && objectsKnown <= 0;

    /// <summary>Pure (tested): after a failed login, try the one automatic full disconnect + fresh login?</summary>
    internal static bool LoginRecoveryAllowed(bool deliberateStop, bool alreadyUsed, long genAtLogin, long currentGen)
        => !deliberateStop && !alreadyUsed && genAtLogin == currentGen;

    /// <summary>Pure (tested): a touch/list result in which no worn attachment name has resolved ("worn: ?, ?" or "worn: ").</summary>
    internal static bool WornNamesUnresolved(string touchResult)
    {
        var s = touchResult ?? "";
        int i = s.IndexOf("worn:", StringComparison.Ordinal);
        if (i < 0) return false;
        var names = s[(i + 5)..].TrimEnd(')', ' ').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names.Length == 0 || names.All(n => n == "?");
    }

    /// <summary>The steps that need a working session (collar, EvoX) call this first: non-null = stop with this message.</summary>
    internal static string LoginBrokenStop(string step)
        => LoginFailedReason == null ? null : $"{step} skipped: the login FAILED ({LoginFailedReason}); a fresh login is needed";

    static async Task LoginHealthCheck(long genAtLogin)
    {
        try
        {
            // 2026-11-30 (David: no fixed timers): healthy is reported the moment the region, its objects and caps are there; only a login
            // that is still broken waits the whole LoginHealthDelaySec, stretched by the measured server speed (a slow sim gets longer).
            string Problem() { var sim = client.Network.CurrentSim; return LoginHealthProblem(sim?.Name, sim?.ObjectsPrimitives.Count ?? 0,
                sim?.Caps?.CapabilityURI("FetchInventory2") != null, sim?.Caps?.CapabilityURI("UploadBakedTexture") != null); }
            bool DeadSession() { var sim = client.Network.CurrentSim; return LoginHealthDeadSession(sim?.Name, sim?.ObjectsPrimitives.Count ?? 0,
                sim?.Caps?.CapabilityURI("FetchInventory2") != null); }
            var t0 = DateTime.Now;
            await SimPace.Until(() => !LoggedIn || Interlocked.Read(ref reloginGen) != genAtLogin || Problem() == null, LoginHealthDelaySec * 1000);
            if (!LoggedIn || Interlocked.Read(ref reloginGen) != genAtLogin) return;
            var problem = Problem(); var at = (DateTime.Now - t0).TotalSeconds;
            if (problem == null) { LoginFailedReason = null; Log("login", $"health at +{at:F1} s: ok"); return; }
            LoginFailedReason = problem;
            Log("login", $"FAILED (health at +{at:F0} s, {SimPace.Now():F1}x server pace): {problem}; veil/collar/EvoX steps stop");
            bool used = Interlocked.CompareExchange(ref loginRecoveryUsed, 1, 0) == 1;
            if (!LoginRecoveryAllowed(DeliberateStopRequested(), used, genAtLogin, Interlocked.Read(ref reloginGen)))
            { Log("login", "no automatic recovery (deliberate-stop, already tried, or a manual login/logout happened): a fresh login is needed"); return; }
            Log("login", "recovery: one full disconnect, 60 s wait, one fresh login");
            shuttingDown = true;   // our own logout: the Disconnected handler must not schedule an auto-relogin
            if (DeadSession())
            {
                // 2026-12-11 (010, Option C): the dead-session signature — a graceful Logout() waits for a reply the dead sim
                // never sends, so the recovery clock only started at the circuit's own NetworkTimeout. Drop the circuit now
                // (the same call the keepalive paths use on a dead circuit) and start the 60 s wait immediately.
                Log("login", "dead-session signature: dropping the circuit now instead of waiting for its NetworkTimeout");
                try { await client.Network.ShutdownAsync(NetworkManager.DisconnectType.NetworkTimeout, "login health: dead session (seed cap unanswered, 0 objects)"); }
                catch (Exception ex) { Log("login", "recovery shutdown: " + ex.GetBaseException().Message); }
            }
            else
            {
                try { client.Network.Logout(); } catch (Exception ex) { Log("login", "recovery logout: " + ex.GetBaseException().Message); }
            }
            await Task.Delay(Jitter.Of(60000));
            if (!LoginRecoveryAllowed(DeliberateStopRequested(), false, genAtLogin, Interlocked.Read(ref reloginGen)) || LoggedIn)
            { Log("login", "recovery: cancelled before the fresh login"); return; }
            Log("login", "recovery login: " + await LoginAsync());
        }
        catch (Exception ex) { Log("login", "health check error: " + ex.GetBaseException().Message); }
    }
}
