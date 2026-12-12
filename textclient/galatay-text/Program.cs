// galatay-text: headless Second Life text client built on LibreMetaverse.
// - Reads the password in-process from a JSON secrets file (never argv, never logged).
// - Logs chat/IM/events to a log file (local time).
// - Accepts one-line commands on a Unix domain socket (mode 600); see "help".
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LibreMetaverse;
using LibreMetaverse.Packets;
using LibreMetaverse.StructuredData;

namespace GalatayText;

public static partial class Program
{
    internal static string Env(string k, string d) => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k)) ? d : Environment.GetEnvironmentVariable(k)!;

    static readonly string First = Env("GT_FIRST", "Galatay");
    static readonly string Last = Env("GT_LAST", "Resident");
    internal static readonly string Start = Env("GT_START", "home");   // 2026-10-21: default "home" (was "last"): the MCP connector launcher never set GT_START, so long gaps logged in at the last spot (the bed)
    static readonly string LoginUri = Env("GT_LOGIN_URI", Settings.AgniLoginServer);
    static readonly string LogPath = Env("GT_LOG", "/workspace/secondlife/textclient.log");
    static readonly string SockPath = Env("GT_SOCK", "/home/box/viewers/textclient/run/galatay.sock");
    static readonly string SecretsPath = Env("GT_SECRETS", "/home/box/agent-data/box-secrets.json");
    static readonly string SecretKey = Env("GT_SECRET_KEY", "card.SECONDLIFE_PASSWORD");
    static readonly string[] LureAllow = Env("GT_LURE_ALLOW", "David Nightingale,SophieJeanneLaDouce Resident,d695b17a-6504-4697-a945-0b71c53e4771").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    const string Channel = "GalatayText";
    const string Version = "0.1.0.0";

    static GridClient client;
    static readonly object logLock = new();
    static readonly DateTime started = DateTime.Now;
    static readonly Dictionary<string, UUID> nameToId = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<UUID, string> idToName = new();
    static bool autoLure = Env("GT_AUTO_LURE", "1") != "0";
    static (UUID from, string name, UUID session, string msg)? pendingLure;
    static ScriptDialogEventArgs lastDialog;
    static UUID followId = UUID.Zero; static string followName = "";
    static volatile bool shuttingDown;
    static readonly CancellationTokenSource cts = new();

    public static bool StderrLog;          // MCP mode: stdout is reserved for the protocol
    public static bool ExitOnLogout = true; // daemon mode: process ends after logout
    public record EventItem(string time, string kind, string text);
    public static readonly ConcurrentQueue<EventItem> Events = new();
    static readonly HashSet<string> NonEvents = new() { "greet-reply", "cmd", "ready", "webhook", "profile", "height", "muted-drop", "mute", "voice-sc", "net-stats", "addressee" };
    // Incoming avatar chat/IM notification (MCP webhook wake-up). Invoked AFTER the event is queued for poll_events.
    public record IncomingChat(string type, string from, string from_id, string text, string time, double? distance, string region, long? msg_id = null, string parcel = null, string context = null, string channel = null, string trigger = null, string line = null, string addressee = null);
    public static Action<IncomingChat> OnIncoming;
    static void Notify(string type, string from, UUID fromId, string text, double? dist, long? msgId = null, string parcel = null, string context = null, string channel = null, string trigger = null, string line = null, string addressee = null)
    {
        var h = OnIncoming; if (h == null) return;
        // 2026-09-30 token saving (David): while nearby-quiet.txt exists, local chat only wakes the webhook if it is from David or names Galatea
        if (type == "local_chat" && System.IO.File.Exists("/home/box/viewers/textclient/nearby-quiet.txt") && fromId.ToString() != "44ce5a36-c1c7-4a68-ac9a-635ddfff6233" && (text ?? "").IndexOf("galat", StringComparison.OrdinalIgnoreCase) < 0) return;
        try { h(new IncomingChat(type, from, fromId.ToString(), text, DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture), dist, client?.Network?.CurrentSim?.Name, msgId, parcel, context, channel, trigger, line, addressee)); }
        catch (Exception ex) { Log("webhook", "notify error: " + ex.GetType().Name); }
    }
    public static string RegionName => client?.Network?.CurrentSim?.Name;

    // my last outgoing IM per avatar (webhook dedupe hint). Seeded once from the [me-im] lines in the last 4 MB of the log,
    // so it survives a restart; then updated by the 'im' command.
    static readonly ConcurrentDictionary<string, DateTimeOffset> myImTo = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, DateTimeOffset> imFrom = new(StringComparer.OrdinalIgnoreCase); // their latest IM to me
    static readonly Regex InImRx = new(@"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) \[im\] .*?\(([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\)( \[offline[^\]]*\])?: ", RegexOptions.Compiled);
    public static void NoteImFrom(string id, DateTimeOffset t) => imFrom.AddOrUpdate(id, t, (_, old) => t > old ? t : old);
    public static void ForgetImFrom(string id) => imFrom.TryRemove(id, out _);
    public static DateTimeOffset? LastImFrom(string id)
    {
        if (Interlocked.Exchange(ref myImSeeded, 1) == 0) SeedMyIms();
        return imFrom.TryGetValue(id, out var t) ? t : null;
    }
    static int myImSeeded;
    static readonly Regex MeImRx = new(@"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) \[me-im\] to .*?\(([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\):", RegexOptions.Compiled);
    public static void NoteMyIm(string id, DateTimeOffset t) => myImTo.AddOrUpdate(id, t, (_, old) => t > old ? t : old);
    public static void ForgetMyIm(string id) => myImTo.TryRemove(id, out _);
    public static DateTimeOffset? LastMyImTo(string id)
    {
        if (Interlocked.Exchange(ref myImSeeded, 1) == 0) SeedMyIms();
        return myImTo.TryGetValue(id, out var t) ? t : null;
    }
    static void SeedMyIms()
    {
        try
        {
            if (!File.Exists(LogPath)) return;
            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length > 4_000_000) fs.Seek(-4_000_000, SeekOrigin.End);
            using var sr = new StreamReader(fs);
            string line; int n = 0;
            // log times have 1 s resolution: keep the line order inside a second (+1 ms per line) so "my IM, then theirs, same second" stays ordered
            DateTime lastSec = DateTime.MinValue; int k = 0;
            DateTimeOffset Ord(DateTime t) { if (t != lastSec) { lastSec = t; k = 0; } else k++; return new DateTimeOffset(t.AddMilliseconds(Math.Min(k, 999))); }
            while ((line = sr.ReadLine()) != null)
            {
                if (line.Contains(" [im] "))
                {
                    var mi = InImRx.Match(line);
                    if (mi.Success && DateTime.TryParseExact(mi.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var ti)) NoteImFrom(mi.Groups[2].Value, Ord(ti));
                    continue;
                }
                SeedHeadsupLine(line, Ord); // im --headsup (ImGuard.cs)
                if (!line.Contains("[me-im] to ")) continue;
                var m = MeImRx.Match(line);
                if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t)) { NoteMyIm(m.Groups[2].Value, Ord(t)); n++; }
            }
            Log("webhook", $"dedupe hint / im guard: seeded my last IM time for {myImTo.Count} avatar(s) from {n} [me-im] log line(s), their latest IM for {imFrom.Count}");
        }
        catch (Exception ex) { Log("webhook", "dedupe hint seed failed: " + ex.GetType().Name); }
    }
    static readonly Regex BridgeAuth = new("<bridgeAuth>[^<]*</bridgeAuth>", RegexOptions.Compiled);
    static readonly string LockPath = Path.Combine(Path.GetDirectoryName(SockPath)!, "sl-session.pid");

    public static void Log(string kind, string msg)
    {
        msg = BridgeAuth.Replace(msg, "<bridgeAuth>***</bridgeAuth>");
        var now = DateTime.Now;
        var line = $"{now:yyyy-MM-dd HH:mm:ss} [{kind}] {msg}";
        lock (logLock)
        {
            try { File.AppendAllText(LogPath, line + "\n"); } catch { }
            (StderrLog ? Console.Error : Console.Out).WriteLine(line);
        }
        if (!NonEvents.Contains(kind))
        {
            Events.Enqueue(new EventItem(now.ToString("yyyy-MM-dd HH:mm:ss"), kind, msg));
            while (Events.Count > 2000) Events.TryDequeue(out _);
        }
        FastNote(kind, msg);   // FastChat.cs: per-conversation history for the fast reply path
    }

    // ---- session guard (never kick Firestorm or another galatay client) ----
    static bool ProcAlive(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/comm").Trim().StartsWith("galatay") && ProcStatAlive(File.ReadAllText($"/proc/{pid}/stat")); } catch { return false; }   // a zombie (died, not yet reaped) is not a live session
    }
    public static string SessionGuard()
    {
        try
        {
            var psi = new ProcessStartInfo("pgrep") { RedirectStandardOutput = true, UseShellExecute = false };
            psi.ArgumentList.Add("-x"); psi.ArgumentList.Add("do-not-directly");
            using var pr = Process.Start(psi)!; pr.WaitForExit(5000);
            if (pr.ExitCode == 0) return "Firestorm is running (same account would be kicked); refusing to log in";
        }
        catch { }
        try
        {
            if (File.Exists(LockPath) && int.TryParse(File.ReadAllText(LockPath).Trim(), out var pid) && pid != Environment.ProcessId && ProcAlive(pid))
                return $"another galatay client (pid {pid}) is logged in; log it out first";
        }
        catch { }
        return null;
    }
    public static bool LoggedIn => client?.Network?.Connected == true;

    // ---- send-rate guard (keep speech deliberate; SL cap is 5000 msgs/day) ----
    static readonly Queue<DateTime> sentTimes = new(); static int sentToday; static DateTime sentDay = DateTime.Today;
    static string RateGuard()
    {
        lock (sentTimes)
        {
            if (DateTime.Today != sentDay) { sentDay = DateTime.Today; sentToday = 0; }
            while (sentTimes.Count > 0 && (DateTime.Now - sentTimes.Peek()).TotalSeconds > 60) sentTimes.Dequeue();
            if (sentTimes.Count >= 8) return "rate limit: max 8 messages per minute";
            if (sentToday >= 500) return "rate limit: max 500 messages per day (self-imposed)";
            sentTimes.Enqueue(DateTime.Now); sentToday++;
            return null;
        }
    }

    // ---- secrets -------------------------------------------------------
    static string ReadPassword()
    {
        // Env (launcher) or cached value from an earlier login in this process, then the secrets file
        // with retries. See LoginSecrets.cs (16:36 auto-relogin UnauthorizedAccessException).
        var r = LoadLoginPassword(
            () => Environment.GetEnvironmentVariable("SECONDLIFE_PASSWORD"),
            () => Environment.SetEnvironmentVariable("SECONDLIFE_PASSWORD", null),
            () => File.ReadAllText(SecretsPath),
            SecretKey,
            loginPasswordCache,
            fileRetries: LoginSecretsFileBackoffMs.Length,
            LoginSecretsFileBackoffMs,
            ms => { try { System.Threading.Thread.Sleep(Jitter.Of(ms)); } catch { } });
        if (r.Ok)
        {
            if (r.Source == "cache")
                Log("login", $"secrets file unreadable ({r.ErrorType}); using credentials cached from the earlier login");
            return r.Value;
        }
        if (r.ErrorType == nameof(UnauthorizedAccessException)) throw new UnauthorizedAccessException();
        if (r.ErrorType == nameof(IOException)) throw new IOException();
        throw new InvalidOperationException("cannot read secrets file");
    }

    // ---- main ----------------------------------------------------------
    public static async Task<int> Main(string[] args)
    {
        Settings.LogLevel = Microsoft.Extensions.Logging.LogLevel.Warning;
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(SockPath)!);
        InstallCrashHandlers(); GhostSessionAtStart();   // CrashGuard.cs

        if (args.Length > 0 && args[0] == "--fastchat-test")   // FastChat.cs: offline dry run (no login, nothing sent)
        {
            Console.WriteLine(await FastTest(LoadFastCfg(), args.Skip(1).ToArray(), null));
            return 0;
        }
        if (args.Contains("--check"))
        {
            string pw = "";
            try { pw = ReadPassword(); } catch (Exception ex) { Console.WriteLine("secrets read FAILED: " + ex.GetType().Name); return 1; }
            Console.WriteLine($"account: {First} {Last}; start: {Start}; login uri: {LoginUri}");
            Console.WriteLine($"channel/version: {Channel} {Version}; LibreMetaverse: {typeof(GridClient).Assembly.GetName().Version}");
            Console.WriteLine($"log: {LogPath}; socket: {SockPath}; lure allow: {string.Join(", ", LureAllow)}");
            Console.WriteLine($"password read OK: length {pw.Length} (value not shown)");
            try { Console.WriteLine("selftest: platform " + NetworkManager.GetPlatformVersion() + ", md5 len " + Utils.MD5("x").Length); } catch (Exception ex) { var b = ex.GetBaseException(); Console.WriteLine($"selftest FAILED: {b.GetType().Name}: {b.Message}\n{b.StackTrace}"); }
            pw = null;
            return pw == null ? 0 : 1;
        }
        if (args.Contains("--worn-selftest")) { var r = WornSelfTest(); Console.WriteLine(r); return r.Contains("FAIL") ? 1 : 0; } // offline, no login
        if (args.Contains("--pose-selftest")) { var r = PoseSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+fail\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; } // offline: solo vs couples seat occupancy (2026-10-05)
        if (args.Contains("--chat-guard-selftest")) { var r = ChatGuardSelfTest().GetAwaiter().GetResult(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--imguard-selftest")) { var r = ImGuardSelfTest().GetAwaiter().GetResult(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--attach-move-selftest")) { var r = AttachMoveSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+fail\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--detach-cof-selftest")) { var r = DetachCofSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+fail\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--pose-keeper-selftest")) { var r = PoseKeeperSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+fail\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--voice-wake-selftest")) { var r = VoiceWakeSelfTest(); Console.WriteLine(r); return r.Contains("FAIL ") || !r.Contains(": 0 FAIL") ? 1 : 0; } // offline: name filter, own-speech, debounce/rate-limit (Voice.cs)
        if (args.Contains("--voice-selftest")) { var r = await VoiceSelfTest(); Console.WriteLine(r); return r.Contains("FAIL ") || !r.Contains(": 0 FAIL") ? 1 : 0; } // offline: voice broker + sidecar vs fake_voice_server.py (Voice.cs)
        if (args.Contains("--exp-selftest")) { var r = ExpSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--front-selftest")) { var r = FrontSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--bikini-selftest")) { var r = BikiniSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; } // offline: HUD texture pick among D/W/T (BikiniOutfit.cs)
        if (args.Contains("--clothing-huds-selftest")) { var r = ClothingHudsSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; } // offline: clothing -> HUD specs, swatch grids, no-repeat random pick (ClothingHuds.cs)
        if (args.Contains("--outfit-safe-selftest")) { var r = OutfitSafeSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--im-target-selftest")) { var r = ImTargetSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--inv-trash-selftest")) { var r = InvTrashSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--neighbor-selftest")) { var r = NeighborSelfTest(); Console.WriteLine(r); return r.Contains(" 0 FAIL") ? 0 : 1; } // offline: region grid math, crossing state machine, neighbor cap (Neighbors.cs)
        if (args.Contains("--crowd-selftest")) { var r = CrowdSelfTest(); Console.WriteLine(r); return r.Contains(" 0 FAIL") ? 0 : 1; }
        if (args.Contains("--friendwatch-selftest")) { var r = FriendWatchCmd(new[] { "selftest" }); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--home-seats-selftest")) { var r = HomeSeatsSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--outfit-zones-selftest")) { var r = OutfitZonesSelfTest(); Console.WriteLine(r); return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b") ? 1 : 0; }
        if (args.Contains("--follow-door-selftest")) // offline: follow standoff + door sequence + seat linger (2026-10-05)
        {
            var r = FollowSelfTest() + "\n" + DoorSelfTest() + "\n" + SeatLingerSelfTest() + "\n" + NavSelfTest() + "\n" + FrontSelfTest(); Console.WriteLine(r);
            return System.Text.RegularExpressions.Regex.IsMatch(r, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b|FAILED") ? 1 : 0;
        }
        if (args.Contains("--bugfix-selftest")) // offline: autofollow + greet + webhook + pose + pose-keeper + attach move + detach COF (2026-10-05)
        {
            var a = AutoFollowSelfTest(); Console.WriteLine(a);
            var g = GreetSelfTest(); Console.WriteLine(g);
            var c = GalatayMcp.Webhook.CapCmd(new[] { "selftest" }); Console.WriteLine(c);
            var r = await GalatayMcp.Webhook.RetrySelfTest(); Console.WriteLine(r);
            var p = PoseSelfTest(); Console.WriteLine(p);
            var pk = PoseKeeperSelfTest(); Console.WriteLine(pk);
            var m = AttachMoveSelfTest(); Console.WriteLine(m);
            var d = DetachCofSelfTest(); Console.WriteLine(d);
            var all = a + g + c + r + p + pk + m + d;
            // summaries say "0 FAIL" / "0 fail"; only a FAIL line or a non-zero count is a failure
            return System.Text.RegularExpressions.Regex.IsMatch(all, @"(?m)^FAIL\b|[1-9]\d*\s+FAIL\b|[1-9]\d*\s+fail\b") ? 1 : 0;
        }
        if (args.Length > 0) { Console.Error.WriteLine("usage: galatay-text [--check|--worn-selftest|--pose-selftest|--pose-keeper-selftest|--attach-move-selftest|--detach-cof-selftest|--bugfix-selftest|--follow-door-selftest|--exp-selftest|--voice-selftest|--voice-wake-selftest|--chat-guard-selftest|--imguard-selftest]  (config via GT_* env vars; no secrets on the command line)"); return 2; }

        if (Interlocked.Exchange(ref myImSeeded, 1) == 0) SeedMyIms(); // im guard + webhook hint: my last IM / their latest IM per avatar, from the log
        EnsureRmemMaxAtStart(); // HostTuning.cs: net.core.rmem_max back to 16 MB after a box reboot (warning only on failure; LoginCoreAsync re-checks)
        LoadOfferStore(); // pending group invites / offers from before the restart (OfferStore.cs), before login so re-deliveries match
        LoadLocalMutes(); // muted avatars are dropped from the first packet on (MuteGuard.cs)
        GalatayMcp.Webhook.Init(); // chat/IM wake-up push (silent no-op until URL + key exist)
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; _ = Task.Run(() => Shutdown("SIGTERM")); });
        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; _ = Task.Run(() => Shutdown("SIGINT")); });
        var res = await LoginAsync();
        if (!res.StartsWith("OK")) { Log("exit", $"login failed ({res}); exit {ExitRelaunch} (supervisor retries with backoff)"); return ExitRelaunch; }
        EnsureWatchdog(); // Watchdog.cs (idempotent; LoginCoreAsync starts it too, for the MCP connector)
        _ = Task.Run(() => WanderAutoResume()); // resumes if wander-state.json is on, unless stale after a deliberate stop (Wander.cs WanderResumeDecision)
        _ = Task.Run(QuietLoop); // session detector / quiet mode every 10 s (Quiet.cs)

        var server = Task.Run(SocketServer);
        try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (TaskCanceledException) { }
        try { File.Delete(SockPath); } catch { }
        Log("exit", $"process exiting (code {ExitCode})");
        return ExitCode;
    }


    // manual = the login command / tool. 2026-11-20 10:17:14: a manual login refused as BUSY still cancelled the pending
    // auto-relogin, and nothing retried after the running login failed. Now a manual login cancels pending auto-relogins
    // only once it holds loginGate (LoginHealth.cs).
    public static async Task<string> LoginAsync(bool manual = false)
    {
        if (!await loginGate.WaitAsync(0)) { Log("login", "refused: another login is running"); return "BUSY: another login is running"; }
        try
        {
            if (manual) CancelPendingRelogin("manual login");
            return await LoginCoreAsync();
        }
        finally { loginGate.Release(); }
    }
    static async Task<string> LoginCoreAsync()
    {
        if (LoggedIn) return "OK already logged in";
        LoginFailedReason = null;
        var healthGen = Interlocked.Read(ref reloginGen);
        var lmvGuard = LmvPatchGuard();   // CrashGuard.cs: an unpatched LibreMetaverse crashes the process right after login
        if (lmvGuard != null) { Log("login", "refused: " + lmvGuard); return "REFUSED: " + lmvGuard; }
        var guard = SessionGuard();
        if (guard != null) { Log("login", "refused: " + guard); return "REFUSED: " + guard; }
        shuttingDown = false;
        client = new GridClient();
        client.SetCapsConnectCallback(SlConnectAsync);   // SlDns.cs: SL hosts the box DNS proxies -> DoH + real IP (routes/_net.json); upstream #215 (LMV 3.4.0)
        // on-disk object cache (LibreMetaverse.Caching.ObjectDiskCache via ObjectManager.CacheProvider):
        // a region entered again loads from disk and the sim answers with cache probes, so the object stream
        // is left to what changed (avatars and attachments). GT_OBJECT_CACHE=off leaves the provider null.
        try { LiveObjectCache?.Dispose(); } catch { }
        LiveObjectCache = null;
        var objCache = Env("GT_OBJECT_CACHE", ObjectCacheDefaultDir);
        LiveObjectCache = ConfigureObjectCache(client, objCache, ObjectCacheMaxEntriesPerRegion);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GT_HANDSHAKE_FLAGS")))
            Log("net", "GT_HANDSHAKE_FLAGS is ignored: LibreMetaverse now sets RegionHandshakeReply to 0x7 itself and clears 0x2 when the object cache has entries for the region");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GT_OBJECT_CACHE_DEFER_MS")))
            Log("net", "GT_OBJECT_CACHE_DEFER_MS is ignored: miss deferral is not in upstream ObjectDiskCache");
        Log("net", LiveObjectCache == null
            ? "object cache off"
            : $"object cache {LiveObjectCache.Directory}, cap {LiveObjectCache.MaxEntriesPerRegion}");
        client.Settings.World.StoreLandPatches = true; // terrain heights for walking (NavWalk.cs)
        client.Settings.Connection.MfaEnabled = true;
        // (2026-09-26 12:58, David) login outfit re-send: off (default) = leave the sim's attachments exactly as they are;
        // dedupe = re-send each COF object once, never detach-all; add-missing = dedupe + only objects not yet attached; legacy = old library behaviour (detach-all + every object twice)
        // 13:00: 'off' left the bracelet + earrings (2nd/3rd object on RightHand) off: the sim only restores one object per point,
        // so the default is now 'add-missing': wait for attachments to settle, then add only COF objects not attached, no detach-all
        // 2026-12-06 (LibreMetaverse #218 rework): the library now always sends only the delta after a bake (attach what the COF
        // lists and isn't on, detach what's on and the COF doesn't list, never detach-all). 'delta' = that upstream behaviour;
        // 'add-missing' keeps our settle wait and never detaches (we attach HUDs, hand poses etc. without COF links);
        // 'dedupe' and 'legacy' are gone (no detach-all any more) and fall back to add-missing.
        var outfitMode = OutfitResendMode(Env("GT_OUTFIT_RESEND", "add-missing"));
        client.Settings.Agent.SendOutfitAfterBake = outfitMode != "off";
        client.Settings.Agent.OutfitSendDetachUnlisted = outfitMode == "delta";
        client.Settings.Agent.OutfitSendSkipAttachedSettleMs = outfitMode == "add-missing" ? 15000 : 0;
        // 13:03 (David): the Firestorm LSL Bridge is only for Firestorm (which re-adds it itself): never re-attach it from the text client.
        // The COF link stays as it is. Comma-separated name prefixes, GT_OUTFIT_KEEP_OFF.
        var keepOff = Env("GT_OUTFIT_KEEP_OFF", "#Firestorm LSL Bridge").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // 2026-10-05: clothing color HUDs ('<HUD> ...', '[HUD ...') are transient: never re-attached by the after-bake outfit send
        client.Settings.Agent.OutfitSendExclude = (id, name) => LoginVeilHeld(id) || keepOff.Any(k => name.StartsWith(k, StringComparison.OrdinalIgnoreCase)) || ClothingHudNameRx.IsMatch(name ?? "");
        client.Settings.Agent.OutfitSendRank = OutfitSendRank;
        client.Settings.Agent.OutfitSendBusy = OutfitChanging;   // Wardrobe.cs: never re-add from a COF read taken while an outfit change was running   // LoginStart.cs: body / head / hands first, accessories and HUDs last
        Log("appearance", $"login outfit send keeps off: {string.Join(", ", keepOff)}");
        Log("appearance", $"login outfit re-send mode: {outfitMode} (SendOutfitAfterBake={client.Settings.Agent.SendOutfitAfterBake}, detach-unlisted={client.Settings.Agent.OutfitSendDetachUnlisted})");
        client.Throttle.Wind = 0; client.Throttle.Cloud = 0;
        client.Throttle.Land = 200000; client.Throttle.Task = 1338000; // task = object updates; LMV max. Warehouse 21 (2026-10-05): 1000 -> 1338 kbps took 49 -> 89 objects/s
        client.Throttle.Texture = 50000; client.Throttle.Asset = 100000;
        Hook();
        _ = Task.Run(feetSvc.FeetLoop); // foot pose follows worn heels (FeetAuto.cs)
        HookAttachWatch(); // own AvatarAnimation watch with sources (AttachWatch.cs)
        SimPace.Hook(client, () => loginCoverBusy, () => loginPaceScale); // SimPace.cs: waits wake on state changes and stretch with server speed
        HookAgentDataSeen(client); // ActiveGroup.cs: the active group is set once the server's own AgentDataUpdate is in
        HookExperiences(); // Experience perms + temp attaches (Experiences.cs)
        StartCapsLaneLog(); // CapsLanes.cs: [caps] per-lane summary when a caps lane overflowed
        HookGroups(); // current-groups cache + JoinGroupReply log (GroupPicks.cs)
        HookHandBones(); // HandBones.cs: per-avatar animation lists for the finger-bone check
        HookKissDetect(); // David kisses her via the Real Kisser -> "kissed" webhook event (KissDetect.cs)
        HookRestart(); // region restart warnings -> evacuate + return (RegionRestart.cs)
        HookCoarse(); // region map avatar list for coarse-only avatars (Crowd.cs)
        HookParcelWatch(); // our parcel + who is on it, entry/leave events (ParcelWatch.cs)
        HookScriptsWatch(); // do my attachments' scripts run on this parcel? [scripts] line + status (ScriptsWatch.cs)
        StartVmForkWatch(); // VmForkWatch.cs (idempotent)
        EnsureWatchdog(); // Watchdog.cs: heartbeat, freeze/stale checks, UDP drops, packet ages (idempotent; MCP connector too)
        StartLastOnlineTimer(); // ConnectionDiag.cs: run/last-online.txt on its own timer (idempotent)
        StartSeatAdjustWatch(); // SeatAdjustRun.cs: every sit gets a render check (idempotent)
        HookWatchdog(); // packet-arrival stamp for the stale-connection check (Watchdog.cs)
        HookPacketAges(); // per-region last packet received / processed (ConnectionDiag.cs)
        HookQuiet(); // other avatars' ground-sit animations for the session detector (Quiet.cs)
        HookAnimClock(); // every avatar's playing animations + since when, for scene export / look (SceneExport.cs)
        HookNeighbors(); // neighbor regions (child agents), border crossings (Neighbors.cs)
        HookWalkStop(); // her own position-sample receipt stamp for the walk stop re-aim (NavWalk.cs)
        string password;
        try { password = ReadPassword(); } catch (Exception ex) { Log("error", "cannot read secrets file: " + ex.GetType().Name); return "FAILED: cannot read secrets file"; }
        if (string.IsNullOrEmpty(password)) { Log("error", "password empty; refusing to log in"); return "FAILED: password empty"; }
        var lp = client.Network.DefaultLoginParams(First, Last, password, Channel, Version);
        password = null;
        var lastOn = ReadLastOnline();
        loginGap = lastOn == null ? null : DateTime.UtcNow - lastOn.Value;   // RlvPlace.cs: seat/placement restore only after a quick relog
        var chosen = startOverride ?? ChooseLoginStart(Start, lastOn, DateTime.UtcNow);
        if (startOverride == null && chosen != Start) Log("login", $"offline only {(DateTime.UtcNow - lastOn.Value).TotalMinutes:F0} min (< {ShortAbsence.TotalMinutes:F0}): starting at the last location, not '{Start}'");
        quickLogin = startOverride == null && chosen == "last" && Start != "last";
        lp.Start = chosen; lp.URI = LoginUri; startOverride = null;
        Log("login", $"logging in {First} {Last} to '{lp.Start}' via {LoginUri} (channel {Channel} {Version})");
        var sw = Stopwatch.StartNew();
        bool ok;
        bool ghostPending = File.Exists(GhostMarkerPath);   // CrashGuard.cs: the previous connector died logged in
        int ghostTries = 0, timeoutRetries = 0, forkRetries = 0;
        while (true)
        {
            string cancelled;
            try { (ok, cancelled) = await LoginAttemptAsync(lp); }   // LoginRequest.cs: own limit on the login-server reply; a VM fork cancels it
            catch (Exception ex) { var b = ex.GetBaseException(); Log("error", $"login exception: {ex.Message} / {b.GetType().Name}: {b.Message}"); return "FAILED: " + b.Message; }
            var retry = ok ? null : LoginRequestRetry(cancelled, timeoutRetries, forkRetries, DeliberateStopRequested());
            if (retry != null)
            {
                if (retry == "timeout") timeoutRetries++; else forkRetries++;
                ghostPending = true;   // the grid may have finished the cancelled login: wait out a "presence" refusal like a ghost
                Log("login", $"login request cancelled after {sw.Elapsed.TotalSeconds:F1}s ({cancelled}); retrying now");
                continue;
            }
            if (ok || !ShouldRetryGhostLogin(client.Network.LoginMessage, ghostPending, ++ghostTries)) break;
            Log("ghost", $"login refused while the ghost session of the dead connector is still on the grid ({client.Network.LoginMessage}); retrying in 20 s (attempt {ghostTries + 1}/3)");
            await Task.Delay(Jitter.Of(20000));
        }
        lp.Password = "";
        if (!ok)
        {
            Log("login", $"FAILED after {sw.Elapsed.TotalSeconds:F1}s: {client.Network.LoginMessage}");
            return "FAILED: " + client.Network.LoginMessage;
        }
        try { File.WriteAllText(LockPath, Environment.ProcessId.ToString()); } catch { }
        GhostSessionReplaced();
        RlvRestoreAtLogin();   // RlvPlace.cs: restrictions + hold from before the relog; only after a real login (2026-11-29: never on a failed one)
        await Set360(); _ = Ensure360ForCurrentRegion("login");
        var msg = $"OK in {sw.Elapsed.TotalSeconds:F1}s: region {client.Network.CurrentSim?.Name} pos {Fmt(client.Self.SimPosition)} agent {client.Self.AgentID}";
        Log("login", msg);
        _ = Task.Run(() => LoginHealthCheck(healthGen)); // LoginHealth.cs: no caps / empty region at +15 s = FAILED
        if (tickerTask == null) tickerTask = Task.Run(Ticker);
        if (followTask == null) followTask = Task.Run(FollowLoop); // Follow.cs
        EffectsAuditStart(); // log every outgoing ViewerEffect (LookAt.cs)
        VisitorWatchStart(); // visitor_arrival wakes at home (VisitorArrival.cs)
        FriendWatchStart(); // David Nightingale online -> 'david_login' wake ~10 s later (FriendWatch.cs)
        IdlePoseLoginStart(); // clear a leftover collar pose / AO ground sit (IdlePose.cs)
        GestureWarmAfterLogin(); // decode the active gestures for chat triggers (Gestures.cs)
        LoginJoinStart(); // walk over to David myself + measured placement for the david_login wake (LoginJoin.cs)
        _ = Task.Run(LoginFaceHim); // after the join walk: face David if he is within 20 m (IdlePose.cs)
        if (QuickRelogClear(QuickRelogPath)) Log("login", "quick relog done: automatic re-dress after a stand is back on (AdultRedress.cs)");
        _ = Task.Run(AfterQuickLogin); // quick relog: floor spot beside the furniture, never re-sit (LoginStart.cs)
        _ = Task.Run(AfterLoginHeight); // pin hover + verify appearance/size (HeightGuard.cs)
        animLogUntil = DateTime.Now.AddMinutes(10);
        _ = Task.Run(() => RefreshMutes(20000));
        offlineImsViaCap = false; offlineImFetch = Task.Run(FetchOfflineIms); // IMs stored while logged out / session dead (OfflineIm.cs)
        _ = Task.Run(ActiveGroupAfterLogin); // routes/_active-group.json: saved active group (or none) (ActiveGroup.cs)
        _ = Task.Run(ResurfaceRestoredOffers); // restored group invites: re-check + urgent webhook again ~45 s after login (OfferStore.cs)
        OutfitZonesLoad();
        loginManualOutfit = null; loginOutfitPassActive = true;
        LoadLoginOutfitRequest();
        _ = Task.Run(DailyOutfitAfterLogin); // once per PT calendar day: random non-Bikini outfit (OutfitZones.cs)
        if (attachBlockTask == null) attachBlockTask = Task.Run(SeatAttachLoop); // seat-off attachments (AttachWatch.cs)
        GC.Collect();
        return msg;
    }
    static Task tickerTask, followTask;
    static Task attachBlockTask;
    // Default SL interest list is frustum-based (objects behind the camera are not sent); a headless
    // client wants everything around it, like Firestorm's 360 capture.
    static async Task Set360()
    {
        try { await client.InterestList.SetModeAsync(LibreMetaverse.Messages.Linden.InterestListMode.Panoramic360); }
        catch (Exception ex) { Log("warn", "360 interest list failed: " + ex.GetBaseException().Message); }
    }

    // deliberate-stop marker (2026-09-26): written by text-galatay.sh stop (and by a logout command in the daemon), cleared
    // only by a manual text-galatay.sh start; galatay-autostart.sh does nothing while it exists. run/stop-requested is the
    // supervisor's own stop flag (also written by stop).
    static readonly string StopMarkerPath = Env("GT_STOP_MARKER", "/home/box/viewers/textclient/run/deliberate-stop");
    static readonly string StopRequestPath = Env("GT_STOP_REQUEST", "/home/box/viewers/textclient/run/stop-requested");
    static bool DeliberateStopRequested() { try { return File.Exists(StopMarkerPath) || File.Exists(StopRequestPath); } catch { return false; } }
    static void MarkDeliberateStop(string why)
    {
        try { if (!File.Exists(StopMarkerPath)) File.WriteAllText(StopMarkerPath, $"stopped deliberately at {DateTime.Now:yyyy-MM-dd HH:mm:ss} by the client ({why})\n"); }
        catch (Exception ex) { Log("warn", "deliberate-stop marker write failed: " + ex.Message); }
    }

    public static async Task Shutdown(string why)
    {
        CancelPendingRelogin("logout: " + why);
        if (shuttingDown) return; shuttingDown = true;
        bool wasLoggedIn = LoggedIn;   // 2026-11-02: a session lost during the stand still owes the next login a covered start
        try { if (LoggedIn) await Task.WhenAny(IdleExplicitStand("logout"), Task.Delay(Jitter.Of(15000))); } catch { }   // IdlePose.cs: stand up (pose + AO force sit off) before every logout
        bool deliberate = why == "logout command" || DeliberateStopRequested();
        // 2026-09-26: a signal without a stop request (hang monitor's TERM, a stray kill) exits 75 so the supervisor relaunches
        ExitCode = ShutdownExitCode(why, deliberate, ExitCode);
        try { WanderOnShutdown(deliberate); } catch { }
        try { if (LoggedIn) await LoginVeilOnForLogout(); else if (wasLoggedIn) LoginVeilMissedWrite("before the veil step (session lost during the stand)"); } catch { }   // LoginVeil.cs: the next login starts with the body hidden
        try { LiveObjectCache?.Flush(); } catch { }
        try { await VoiceShutdown(); } catch { } // leave voice (Voice.cs); the sidecar finishes its transcript on its own
        if (deliberate && ExitOnLogout) MarkDeliberateStop(why); // daemon only: a logout command also keeps her down across a reboot
        Log("logout", $"logging out ({why}{(deliberate ? "; deliberate stop" : "")})");
        try
        {
            if (client?.Network?.Connected == true)
            {
                LastOnlineHeartbeat(force: true);
                var t = Task.Run(() => client.Network.Logout());
                await Task.WhenAny(t, Task.Delay(Jitter.Of(15000)));
            }
        }
        catch (Exception ex) { Log("error", "logout: " + ex.Message); }
        try { LiveObjectCache?.Dispose(); } catch { }
        LiveObjectCache = null;
        if (client?.Objects != null) client.Objects.CacheProvider = null;
        try { if (File.Exists(LockPath) && File.ReadAllText(LockPath).Trim() == Environment.ProcessId.ToString()) File.Delete(LockPath); } catch { }
        followId = UUID.Zero;
        if (ExitOnLogout) cts.Cancel();
    }

    // ---- events --------------------------------------------------------
    static void Remember(string name, UUID id)
    {
        if (string.IsNullOrWhiteSpace(name) || id == UUID.Zero) return;
        lock (nameToId) { nameToId[name] = id; idToName[id] = name; }
    }
    static string NameOf(UUID id)
    {
        lock (nameToId) if (idToName.TryGetValue(id, out var n)) return n;
        return id.ToString();
    }

    // allow-list entries are names (First Last / first.last) or avatar UUIDs
    // SL system notices that arrive as agent IMs ("User not online - message will be stored...", sender "Second Life",
    // null sender, busy/away auto-responses): logged as [im-system], not forwarded to the webhook
    static readonly Regex SystemImText = new(@"^(User not online - message will be stored|.{0,80}\b(is (away|busy|in do not disturb)|auto-?respon))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static bool SystemImNotice(InstantMessage im) =>
        im.FromAgentID == UUID.Zero || string.Equals(im.FromAgentName?.Trim(), "Second Life", StringComparison.OrdinalIgnoreCase)
        || im.Dialog == InstantMessageDialog.BusyAutoResponse || SystemImText.IsMatch(im.Message ?? "");
    static bool LureAllowed(string name, UUID id = default) =>
        LureAllow.Any(a => (id != UUID.Zero && UUID.TryParse(a, out var u) && u == id) ||
                           string.Equals(a, name, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(a.Replace(' ', '.'), name, StringComparison.OrdinalIgnoreCase));

    static void Hook()
    {
        client.Self.ChatFromSimulator += (s, e) =>
        {
            if (e.Type is ChatType.StartTyping or ChatType.StopTyping or ChatType.Debug) return;
            if (string.IsNullOrEmpty(e.Message)) return;
            // neighbor regions (Neighbors.cs): a line near a border can reach her from two regions; position is local to the sender
            if (MultiSims && ChatDup(chatSeen, e.SourceID, e.Message, DateTime.Now)) return;
            var chatPos = ChatPosInCur(client.Network.CurrentSim?.Handle ?? 0, e.Simulator?.Handle ?? 0, e.Position);
            if (e.SourceType == ChatSourceType.Agent) Remember(e.FromName, e.SourceID);
            if (e.SourceType == ChatSourceType.Agent && e.SourceID != client.Self.AgentID && e.Type is ChatType.Normal or ChatType.Whisper) NoteChatPartner(e.SourceID);
            if (e.SourceType == ChatSourceType.Agent ? MutedDrop(e.SourceID, e.FromName, "chat") : MutedDrop(e.OwnerID, NameOf(e.OwnerID), "object chat")) return;
            if (e.SourceType == ChatSourceType.Agent && e.SourceID != UUID.Zero && e.SourceID != client.Self.AgentID
                && e.Type is ChatType.Normal or ChatType.Whisper or ChatType.Shout)
            {   // 2026-09-27 (David): a short acknowledgement of her greeting is not a conversation: no pause, no approach, no webhook
                var (ack, why) = ShortGreetReply(e.Message, GreetedAt(e.SourceID), DateTime.Now, InChatConversation);
                if (ack)
                {
                    Log("greet-reply", $"[short greeting reply, ignored] {e.FromName}: {e.Message} ({why})");
                    WanderShortReply(e.SourceID, e.FromName);
                    return;
                }
            }
            var src = e.SourceType == ChatSourceType.Agent ? "" : e.SourceType == ChatSourceType.Object ? " (object)" : " (system)";
            var t = e.Type == ChatType.Normal ? "" : $" {e.Type.ToString().ToLowerInvariant()}";
            Log("chat", $"{e.FromName}{src}{t}: {e.Message}");
            LoginOrderNoteChat(e.SourceType, e.FromName, e.Message);   // LoginOrder.cs
            if (e.SourceType == ChatSourceType.Agent && e.SourceID != UUID.Zero && e.SourceID != client.Self.AgentID
                && e.Type is ChatType.Normal or ChatType.Whisper or ChatType.Shout && !string.IsNullOrWhiteSpace(e.Message))
            {
                double? dist = null;
                try { if (chatPos != Vector3.Zero) dist = Math.Round(Vector3.Distance(chatPos, client.Self.SimPosition), 1); } catch { }
                long chatId = NoteChatInbound(e.SourceID.ToString(), e.Message); // chat guard + msg_id (ChatGuard.cs)
                bool lapReq = LapRequestIn(e.SourceID, e.Message, chatId, false);   // LapAuto.cs: before the webhook sees the line
                // ChatAddress.cs (2026-12-02 "hi elara"): who the line is for, by display name, rides along for the routine
                var addrNote = ChatAddresseeFor(e.Message, e.SourceID, out var addrKind, out var addrWho);
                if (addrNote != null) Log("addressee", $"{e.FromName} -> {addrKind} {addrWho}");
                Notify("local_chat", e.FromName, e.SourceID, e.Message, dist, chatId, addressee: addrNote); // webhook: always, including far/unknown speakers
                if (e.SourceID == DavidId && IsFollowRequest(e.Message)) NoteDavidFollow("nearby chat");
                else if (e.SourceID == DavidId && IsComeRequest(e.Message)) NoteDavidComeHere("nearby chat");
                if (!lapReq) WanderChatIn(e.SourceID, e.FromName, chatPos, false, e.Message); // pause only if PlanChatInbound says so (5 m / IM)
                if (e.SourceID != DavidId || !TryInstantReply(e.SourceID, e.FromName, e.Message, chatId, false)) // InstantReplies.cs; reply path is not gated by wander range
                {
                    if (e.SourceID == DavidId) TypingStart(false);
                    if (e.Type != ChatType.Shout) TryFastChat(e.SourceID, e.FromName, e.Message, chatId, false, UUID.Zero); // FastChat.cs
                }
                AutoFollowFromDavid(e.SourceID, e.Message); // "stop following" / "follow me" (AutoFollow.cs)
            }
        };
        client.Self.IM += (s, e) => HandleIm(e.IM);
        client.Self.AlertMessage += (s, e) => { NoteAlertForSit(e.Message); Log("alert", e.Message); RoamNoteAlert(e.Message); };
        // roam #15 (David 17:07: another avatar bumping into her while she walked slowly): the sim's MeanCollisionAlert
        // (bump / push / physical object / selected object / scripted push) is logged, and noted in the roam log
        client.Self.MeanCollision += (s, e) =>
        {
            var line = CollisionLine(e.Type.ToString(), e.Aggressor == UUID.Zero ? "?" : NameOf(e.Aggressor), e.Aggressor, e.Magnitude,
                                     client.Network.CurrentSim?.Name, client.Self.SimPosition);
            Log("collision", line);
            if (RoamOn) RoamLog("collision: " + line);
        };
        RlvHook();   // Rlv.cs
        HookRest();
    }

    // Every incoming IM, live or stored-offline (OfflineIm.cs feeds the ReadOfflineMsgs reply through here too).
    static void HandleIm(InstantMessage im)
    {
            bool offline = IsOfflineIm(im);
            string offTag = offline ? $" [offline, {OfflineSentText(im)}]" : "";
            if (offline && im.Dialog is not (InstantMessageDialog.StartTyping or InstantMessageDialog.StopTyping)) Interlocked.Increment(ref offlineImCount);
            if (im.FromAgentID != UUID.Zero && !string.IsNullOrEmpty(im.FromAgentName) && im.Dialog != InstantMessageDialog.MessageFromObject)
                Remember(im.FromAgentName, im.FromAgentID);
            if (im.Dialog is not (InstantMessageDialog.StartTyping or InstantMessageDialog.StopTyping) && MutedDrop(im.FromAgentID, im.FromAgentName, im.Dialog.ToString())) return;
            switch (im.Dialog)
            {
                case InstantMessageDialog.StartTyping:
                case InstantMessageDialog.StopTyping:
                    return;
                case InstantMessageDialog.MessageFromAgent:
                    if (string.IsNullOrEmpty(im.Message)) return;
                    if (SystemImNotice(im)) { Log("im-system", $"{im.FromAgentName} ({im.FromAgentID}): {im.Message}"); return; } // logged only, never to the webhook
                    Log("im", $"{im.FromAgentName} ({im.FromAgentID}){offTag}: {im.Message}");
                    long? msgId = null;
                    if (!im.GroupIM && im.FromAgentID != UUID.Zero) { NoteImFrom(im.FromAgentID.ToString(), DateTimeOffset.Now); msgId = NoteInbound(im.FromAgentID.ToString(), im.Message); } // im guard + message ids (ImGuard.cs)
                    if (im.FromAgentID != UUID.Zero && im.FromAgentID != client.Self.AgentID && !im.GroupIM && !string.IsNullOrWhiteSpace(im.Message))
                    {
                        double? dist = null;
                        try
                        {
                            var sim = client.Network.CurrentSim;
                            var av = sim?.ObjectsAvatars.Values.FirstOrDefault(x => x != null && x.ID == im.FromAgentID);
                            if (av != null && (av.ParentID == 0 || sim.ObjectsPrimitives.ContainsKey(av.ParentID)))
                                dist = Math.Round(Vector3.Distance(PositionHelper.GetAvatarPosition(sim, av), client.Self.SimPosition), 1);
                        }
                        catch { }
                        bool lapReq = !offline && ImAutoReact(im) && LapRequestIn(im.FromAgentID, im.Message, msgId, true);   // LapAuto.cs
                        Notify("im", im.FromAgentName, im.FromAgentID, offline ? $"[offline IM, {OfflineSentText(im)}] {im.Message}" : im.Message, offline ? null : dist, msgId);
                        if (!offline && im.FromAgentID == DavidId && IsFollowRequest(im.Message)) NoteDavidFollow("IM");
                        else if (!offline && im.FromAgentID == DavidId && IsComeRequest(im.Message)) NoteDavidComeHere("IM");
                        if (!lapReq && ImAutoReact(im)) WanderChatIn(im.FromAgentID, im.FromAgentName, Vector3.Zero, true, im.Message); // old messages: no wander pause/approach/reply
                        if (!offline && (im.FromAgentID != DavidId || !TryInstantReply(im.FromAgentID, im.FromAgentName, im.Message, msgId ?? 0, true))) // InstantReplies.cs (after the wander chat pause)
                        {
                            if (im.FromAgentID == DavidId) TypingStart(true);
                            TryFastChat(im.FromAgentID, im.FromAgentName, im.Message, msgId ?? 0, true, im.IMSessionID); // FastChat.cs (same IM session)
                        }
                        if (!offline) AutoFollowFromDavid(im.FromAgentID, im.Message); // AutoFollow.cs
                    }
                    return;
                case InstantMessageDialog.MessageFromObject:
                    Log("objim", $"{im.FromAgentName}{offTag}: {im.Message}"); return;
                case InstantMessageDialog.SessionSend:
                    Log("groupim", $"{im.FromAgentName} (session {im.IMSessionID}){offTag}: {im.Message}"); return;
                case InstantMessageDialog.RequestTeleport:
                    if (!LureMayAutoAccept(im)) { Log("lure", $"stored teleport offer from {im.FromAgentName}{offTag} ('{im.Message}'): IGNORED (old)"); return; }
                    Notify("teleport_offer", im.FromAgentName, im.FromAgentID, $"teleport offer from {im.FromAgentName}: '{im.Message}' ({(LureAllowed(im.FromAgentName, im.FromAgentID) ? (autoLure ? "allow-listed: auto-accept" : "allow-listed: pending") : "NOT allow-listed: ignored")})", null); // urgent webhook (immediate)
                    if (LureAllowed(im.FromAgentName, im.FromAgentID))
                    {
                        pendingLure = (im.FromAgentID, im.FromAgentName, im.IMSessionID, im.Message);
                        if (autoLure && RobeMaybeWorn(out var robeHowL))
                            Log("lure", $"WARNING teleport offer from {im.FromAgentName} ('{im.Message}'): NOT auto-accepted because the VIOLETTE robe is worn ({robeHowL}) and the robe stays at the Buddha Center; held as pending - change to the 'Original' outfit, then 'accept' (or 'decline')");
                        else if (autoLure && leash != null && LeashStrictNow() && !im.FromAgentName.Equals(leash.holderName, StringComparison.OrdinalIgnoreCase))
                            RlvLog($"leash: teleport offer from {im.FromAgentName} NOT auto-accepted: strict leash held by {leash.holderName} (pending; MAYDAY ends the leash)");
                        else if (autoLure)
                        {
                            Log("lure", $"teleport offer from {im.FromAgentName} ('{im.Message}'): ACCEPTING (allow-listed)");
                            var lf = im.FromAgentID; var ls = im.IMSessionID; pendingLure = null; NoteLureAccepted(lf);
                            if (lf == DavidId) _ = Task.Run(async () => { var pr = await JoinDavidBeachPrep("lure"); if (pr != null) Log("lure", pr); client.Self.TeleportLureRespond(lf, ls, true); });
                            else client.Self.TeleportLureRespond(lf, ls, true);
                        }
                        else Log("lure", $"teleport offer from {im.FromAgentName} ('{im.Message}'): pending; send 'accept' to go");
                    }
                    else Log("lure", $"teleport offer from {im.FromAgentName} ('{im.Message}'): IGNORED (not allow-listed)");
                    return;
                case InstantMessageDialog.FriendshipOffered:
                    Log("offer", $"friendship offer from {im.FromAgentName}{offTag}: NOT accepted (pending; see 'offers')"); RecordOffer(im, offline); return;
                case InstantMessageDialog.InventoryOffered:
                case InstantMessageDialog.TaskInventoryOffered:
                    if (!OfferIn(im)) RecordOffer(im, offline); return; // WearOps.cs: logs it; accepts ONLY an armed 'offer allow' from her own named object; else pending (NewCmds.cs 'offers')
                case InstantMessageDialog.GroupInvitation:
                    RecordGroupInvite(im, offline); return; // GroupPicks.cs: pending, listed in 'offers' / 'group invites', persisted, urgent webhook; only the Sunrise Suites rule auto-accepts
                default:
                    if (!string.IsNullOrEmpty(im.Message))
                        Log("im-" + im.Dialog, $"{im.FromAgentName}{offTag}: {im.Message}");
                    return;
            }
    }

    static void HookRest()
    {
        HookTeleportDetail(); // teleport failure details (AlertInfo, alerts) -> [teleport] detail: lines (TeleportDetail.cs)
        HookLoadUrl(); // llLoadURL -> [loadurl] log line + last-loadurl.txt (LoadUrlLog.cs)
        client.Self.ScriptDialog += (s, e) => { lastDialog = e; WanderDialogIn(e); Log("dialog", $"'{e.ObjectName}' ({e.FirstName} {e.LastName}) ch {e.Channel}: {e.Message} [buttons: {string.Join(" | ", e.ButtonLabels ?? new())}] (answer with: dialog <button>)"); };
        client.Self.TeleportProgress += (s, e) =>
        {
            if (e.Status is TeleportStatus.Finished or TeleportStatus.Failed or TeleportStatus.Cancelled or TeleportStatus.Start)
                Log("teleport", $"{e.Status}: {e.Message}");
        };
        client.Self.AvatarSitResponse += (s, e) => { Log("sit", $"sit response for object {e.ObjectID} (autopilot={e.Autopilot})"); NoteSitForWash(e.ObjectID); NotePoseSitResponse(e.ObjectID); };
        client.Objects.AvatarSitChanged += (s, e) => { try { if (e.Avatar != null && e.Avatar.ID == client.Self.AgentID) NotePoseSitChanged(e.SittingOn); } catch { } };
        PoseSitDefaultLoad();
        client.Network.SimChanged += (s, e) => { Log("region", $"now in {client.Network.CurrentSim?.Name}"); if (LoggedIn) { _ = RecoverAfterRegionChange(); _ = Ensure360ForCurrentRegion("region change"); _ = Task.Run(async () => { await SimPace.Settle(3000); await PostHover(PinnedHover(), "region change"); }); hoverSvc.HoverCheckRequest("region", SimPace.Ms(12000)); } };
        client.Network.Disconnected += (s, e) =>
        {
            Log("disconnect", $"{e.Reason}: {e.Message}" + (e.Reason == NetworkManager.DisconnectType.NetworkTimeout ? $"; last packets: {PacketAgesSummary()}; {TickerStatus()}" : ""));   // ConnectionDiag.cs
            try { if (File.Exists(LockPath) && File.ReadAllText(LockPath).Trim() == Environment.ProcessId.ToString()) File.Delete(LockPath); } catch { }
            if (!shuttingDown && MaybeScheduleReconnect(e.Reason, e.Message)) return; // region restart/shutdown -> re-login later (RegionRestart.cs)
            if (!shuttingDown && e.Reason != NetworkManager.DisconnectType.ClientInitiated)
            {   // unexpected (NetworkTimeout, kicked, ...): keep the wander flag, exit 75 so the supervisor logs back in
                try { WanderOnShutdown(); } catch { }
                ExitCode = ExitRelaunch; Log("disconnect", $"unexpected disconnect: exit {ExitRelaunch} for a relaunch by the supervisor");
                if (KickedElsewhere(e.Message))
                {   // 2026-10-11 17:28/17:30: two sessions of this account kept kicking each other (box update); tell the supervisor to back off
                    try { File.WriteAllText(KickedMarkerPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Message}\n"); } catch { }
                    Log("disconnect", "kicked by a login of this account elsewhere: marker written, the supervisor waits longer before logging back in");
                }
                // 2026-10-23 15:34: in the MCP connector (ExitOnLogout=false) nothing exits, so no supervisor ever relaunched:
                // she stayed offline 23 min. Embedded: log back in from inside the process.
                if (DisconnectAction(ExitOnLogout, false, shuttingDown) == "relogin") ScheduleEmbeddedRelogin(KickedElsewhere(e.Message));
            }
            if (!shuttingDown) { shuttingDown = true; if (ExitOnLogout) cts.Cancel(); }
        };
        client.Network.LoggedOut += (s, e) => Log("logout", "logged out by server/client");
        client.Avatars.UUIDNameReply += (s, e) => { foreach (var kv in e.Names) Remember(kv.Value, kv.Key); };
        client.Friends.FriendshipOffered += (s, e) => { /* ignored on purpose (logged via IM handler) */ };
    }

    // pure (tested): the log line for a MeanCollisionAlert
    internal static string CollisionLine(string type, string who, UUID id, float magnitude, string region, Vector3 at) =>
        $"{type} by {who} ({id}), magnitude {magnitude:F1}, at {Fmt(at)} in {region ?? "?"}";

    // pure (tests): the SL message when the same account logs in from somewhere else
    internal static bool KickedElsewhere(string msg) =>
        msg != null && System.Text.RegularExpressions.Regex.IsMatch(msg, @"log(ged)?\s*in\s+from\s+another\s+location|logging\s+in\s+from\s+another", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static string KickedMarkerPath => Path.Combine(AppContext.BaseDirectory, "..", "run", "kicked-elsewhere");

    // ---- periodic work (follow) ---------------------------------------
    // 2026-10-04 (David in front of her, `avatars` empty): the sim sends avatars only within the draw distance (Far, 128 m) of
    // the CAMERA center we report in AgentUpdate. LibreMetaverse moves the camera only on TurnToward/UpdateFromHeading, so
    // after a relog + sit (no turn, no walk) it stayed at its default <128,128,20>, ~123 m away: prims still streamed (360
    // interest list), avatars didn't. Keep the camera on her whenever it is more than 4 m off (checked every second).
    static void CameraAnchorTick()
    {
        if (!LoggedIn) return;
        var mv = client.Self.Movement; var me = client.Self.SimPosition;
        if (Vector3.Distance(mv.Camera.Position, me) <= 4f) return;
        var f0 = Vector3.UnitX * client.Self.SimRotation; var fwd = new Vector3(f0.X, f0.Y, 0); if (fwd.Length() < 0.01f) fwd = Vector3.UnitX;
        Log("camera", $"camera center {Fmt(mv.Camera.Position)} is {Vector3.Distance(mv.Camera.Position, me):F0} m from me: re-anchored at {Fmt(me)}");
        mv.Camera.LookAt(me, me + Vector3.Normalize(fwd) * 5f); mv.SendUpdate(true);
    }
    static async Task Ticker()
    {
        while (!cts.IsCancellationRequested)
        {
            // follow itself runs in FollowLoop (Follow.cs, 250 ms: standoff point, bands, doors)
            // 2026-11-20: every step is timed (ConnectionDiag.cs: > 5 s is logged, and the watchdog logs a step still running);
            // LastOnlineHeartbeat moved to its own timer (StartLastOnlineTimer)
            TickerStepBegin("AutoFollowTick"); try { AutoFollowTick(); } catch (Exception ex) { Log("autofollow", "tick error: " + ex.GetBaseException().Message); } TickerStepEnd(); // AutoFollow.cs
            TickerStepBegin("CameraAnchorTick"); try { CameraAnchorTick(); } catch { } TickerStepEnd();
            TickerStepBegin("ParcelWatchTick"); try { ParcelWatchTick(); } catch (Exception ex) { Log("parcel", "tick error: " + ex.GetBaseException().Message); } TickerStepEnd(); // ParcelWatch.cs
            TickerStepBegin("ScriptsWatchTick"); try { ScriptsWatchTick(); } catch (Exception ex) { Log("scripts", "tick error: " + ex.GetBaseException().Message); } TickerStepEnd(); // ScriptsWatch.cs
            TickerStepBegin("NeighborTick"); try { NeighborTick(); } catch (Exception ex) { Log("regions", "tick error: " + ex.GetBaseException().Message); } TickerStepEnd(); // Neighbors.cs crossing watch + neighbor cap
            TickerStepBegin("OutfitZoneTick"); try { await OutfitZoneTick(); } catch (Exception ex) { Log("outfit-zone", "tick error: " + ex.GetBaseException().Message); } TickerStepEnd(); // OutfitZones.cs beach/house
            try { await Task.Delay(Jitter.Of(1000), cts.Token); } catch { }
        }
    }

    static readonly TimeSpan CmdReplyCap = TimeSpan.FromSeconds(double.TryParse(Env("GT_CMD_REPLY_CAP_S", "85"), NumberStyles.Float, CultureInfo.InvariantCulture, out var crc) && crc >= 5 ? crc : 85);
    // ---- socket server ------------------------------------------------
    static async Task SocketServer()
    {
        try { File.Delete(SockPath); } catch { }
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SockPath));
        File.SetUnixFileMode(SockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(8);
        Log("ready", $"command socket {SockPath}");
        while (!cts.IsCancellationRequested)
        {
            Socket conn;
            try { conn = await listener.AcceptAsync(cts.Token); } catch { break; }
            _ = Task.Run(async () =>
            {
                using (conn)
                using (var ns = new NetworkStream(conn))
                using (var rd = new StreamReader(ns, Encoding.UTF8))
                using (var wr = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    try
                    {
                        var line = await rd.ReadLineAsync();
                        if (line == null) return;
                        string resp;
                        // 2026-10-03: never keep a caller waiting forever (inv find hung for an hour): after CmdReplyCap the caller
                        // gets a "still running" reply; the command continues and its late result is logged as [cmd-late].
                        var cmdLine = line.Trim();
                        var exec = Task.Run(() => { ExplicitCmd.Value = true; return Exec(cmdLine); }); // operator socket = explicit (MaturityPref.cs)
                        if (await Task.WhenAny(exec, Task.Delay(Jitter.Of(CmdReplyCap))) == exec)
                        {
                            try { resp = await exec; }
                            catch (Exception ex) { resp = "error: " + ex.Message; }
                        }
                        else
                        {
                            resp = $"(no result after {CmdReplyCap.TotalSeconds:F0} s: '{(cmdLine.Length > 60 ? cmdLine[..60] + "…" : cmdLine)}' keeps running in the background; its result will be logged as [cmd-late])";
                            _ = exec.ContinueWith(t => Log("cmd-late", $"{(cmdLine.Length > 60 ? cmdLine[..60] + "…" : cmdLine)} -> {(t.IsFaulted ? "error: " + t.Exception?.GetBaseException().Message : (t.Result ?? "").Replace("\n", " | ")[..Math.Min(400, (t.Result ?? "").Length)])}"), TaskScheduler.Default);
                        }
                        await wr.WriteAsync(resp.EndsWith('\n') ? resp : resp + "\n");
                    }
                    catch { }
                }
            });
        }
    }


    // ---- structured (JSON-friendly) views for the MCP server ----------
    public static object StatusObj()
    {
        var sim = client?.Network?.CurrentSim;
        using var proc = Process.GetCurrentProcess();
        if (!LoggedIn) return new { logged_in = false, rss_mb = proc.WorkingSet64 / 1048576 };
        var p = client.Self.SimPosition;
        return new
        {
            logged_in = true, region = sim?.Name, pos = new[] { p.X, p.Y, p.Z },
            sitting_on = client.Self.SittingOn == 0 ? null : SeatName(client.Self.SittingOn),
            following = followId == UUID.Zero ? null : followName,
            auto_accept_lures_from = autoLure ? LureAllow : Array.Empty<string>(),
            pending_lure = pendingLure?.name, queued_events = Events.Count,
            rss_mb = proc.WorkingSet64 / 1048576, objects_known = sim?.ObjectsPrimitives.Count, avatars_known = sim?.ObjectsAvatars.Count,
            neighbor_regions = ViewSims().Skip(1).Select(v => v.sim.Name).ToArray(),
            outfit_change = OutfitJobStatus(),   // OutfitJob.cs
            scripts_allowed = ScriptsAllowedValue(scriptsState, sim?.Handle ?? 0), scripts_detail = ScriptsDetail()   // ScriptsWatch.cs
        };
    }

    public static async Task<object> NearbyObj(float radius, string filter, int max)
    {
        var sim = Sim; var me = client.Self.SimPosition;
        // one entry per avatar: freshest stamped sighting (drops stale other-sim duplicates)
        var avs = new List<object>();
        var seenAv = new HashSet<UUID>();
        foreach (var (id, a, nsim, p, d) in TrackedAvatars(Math.Max(radius, 64f)))
        {
            if (!seenAv.Add(id)) continue;
            var name = a?.Name ?? NameOf(id);
            if (!string.IsNullOrEmpty(name) && name != id.ToString()) Remember(name, id);
            avs.Add(new
            {
                name, display_name = ChatDisplayName(id), uuid = id.ToString(), distance = (float?)MathF.Round(d, 1),
                pos = new[] { MathF.Round(p.X, 1), MathF.Round(p.Y, 1), MathF.Round(p.Z, 1) },
                seated_on = a != null && a.ParentID != 0 ? (nsim == sim ? SeatName(a.ParentID) : "(object in " + nsim.Name + ")") : null,
                on_our_parcel = nsim == sim ? AvatarOnOurParcel(id) : false
            });
        }
        var roots = ViewSims().SelectMany(v => v.sim.ObjectsPrimitives.Values
            .Where(p => p != null && p.ParentID == 0 && p.PrimData.PCode == PCode.Prim)
            .Select(p => (p, s: v.sim, pos: p.Position + v.off)))
            .Select(t => (t.p, t.s, t.pos, d: Vector3.Distance(t.pos, me))).Where(t => t.d <= radius)
            .OrderBy(t => t.d).Take(string.IsNullOrEmpty(filter) ? 400 : 3000).ToList();
        foreach (var g in roots.GroupBy(t => t.s)) await EnsureProperties(g.Key, g.Select(t => t.p).ToList());
        var sits = roots.Select(t => t.s).Distinct().ToDictionary(x => x, x => Sitters(x));
        var objs = roots.Where(t => string.IsNullOrEmpty(filter) || (t.p.Properties?.Name ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Take(max).Select(t => new
            {
                name = t.p.Properties?.Name, uuid = t.p.ID.ToString(), distance = MathF.Round(t.d, 1),
                pos = new[] { MathF.Round(t.pos.X, 1), MathF.Round(t.pos.Y, 1), MathF.Round(t.pos.Z, 1) },
                owner = t.p.Properties != null ? NameOf(t.p.Properties.OwnerID) : null,
                occupied_by = sits[t.s].TryGetValue(t.p.LocalID, out var l) ? l : null,
                region = t.s == sim ? null : t.s.Name
            }).ToList();
        return new { region = sim.Name, me = new[] { me.X, me.Y, me.Z }, avatars = avs, objects = objs,
                     neighbor_regions = ViewSims().Skip(1).Select(v => new { name = v.sim.Name, dir = SimGeo.Dir(sim.Handle, v.sim.Handle), offset = new[] { v.off.X, v.off.Y } }).ToList() };
    }

    public static List<EventItem> DrainEvents(int max)
    {
        var list = new List<EventItem>();
        while (list.Count < max && Events.TryDequeue(out var e)) list.Add(e);
        return list;
    }

    public static Task<string> Run(string line) => Exec(line);

    // ---- profile (About text) ------------------------------------------
    // Prefer the AgentProfile capability (HTTP GET/PUT <cap>/<agent_id>, what the current SL viewer uses);
    // fall back to legacy UDP AvatarPropertiesRequest/Reply + AvatarPropertiesUpdate.
    static readonly SemaphoreSlim profileLock = new(1, 1);
    const int MaxAboutChars = 4000;

    static Uri ProfileCapUri()
    {
        var cap = client?.Network?.CurrentSim?.Caps?.CapabilityURI("AgentProfile");
        return cap == null ? null : new Uri(cap.AbsoluteUri.TrimEnd('/') + "/" + client.Self.AgentID);
    }

    static async Task<(OSDMap map, string err)> CapGetProfile()
    {
        var uri = ProfileCapUri();
        if (uri == null) return (null, "AgentProfile capability not available");
        try
        {
            using var t = new CancellationTokenSource(Jitter.Of(15000));
            var (resp, data) = await client.HttpCapsClient.GetAsync(uri, t.Token);
            if (!resp.IsSuccessStatusCode) return (null, $"AgentProfile GET HTTP {(int)resp.StatusCode}");
            if (data == null || data.Length == 0) return (null, "AgentProfile GET empty body");
            return OSDParser.Deserialize(data) is OSDMap m ? (m, null) : (null, "AgentProfile GET: not an LLSD map");
        }
        catch (Exception ex) { return (null, "AgentProfile GET failed: " + ex.GetBaseException().Message); }
    }

    static async Task<Avatar.AvatarProperties?> UdpGetProfile()
    {
        var me = client.Self.AgentID;
        var tcs = new TaskCompletionSource<Avatar.AvatarProperties>(TaskCreationOptions.RunContinuationsAsynchronously);
        void H(object s, AvatarPropertiesReplyEventArgs e) { if (e.AvatarID == me) tcs.TrySetResult(e.Properties); }
        client.Avatars.AvatarPropertiesReply += H;
        try
        {
            client.Avatars.RequestAvatarProperties(me);
            return await Task.WhenAny(tcs.Task, Task.Delay(Jitter.Of(10000))) == tcs.Task ? tcs.Task.Result : null;
        }
        finally { client.Avatars.AvatarPropertiesReply -= H; }
    }

    static object CapView(OSDMap m) => new
    {
        about_text = m["sl_about_text"].AsString(), first_life_text = m["fl_about_text"].AsString(),
        image_id = m["sl_image_id"].AsUUID().ToString(), first_life_image_id = m["fl_image_id"].AsUUID().ToString(),
        profile_url = m["home_page"].AsString(), allow_publish = m["allow_publish"].AsBoolean(), mature_profile = m["mature_profile"].AsBoolean()
    };
    static object UdpView(Avatar.AvatarProperties p) => new
    {
        about_text = p.AboutText, first_life_text = p.FirstLifeText, image_id = p.ProfileImage.ToString(), first_life_image_id = p.FirstLifeImage.ToString(),
        profile_url = p.ProfileURL, allow_publish = p.AllowPublish, mature_publish = p.MaturePublish, flags = p.Flags.ToString()
    };

    public static async Task<object> GetProfileObj()
    {
        if (!LoggedIn) return new { ok = false, result = "not logged in" };
        if (ProfileCapUri() != null)
        {
            var (m, err) = await CapGetProfile();
            if (m != null) return new { ok = true, via = "AgentProfile capability", profile = CapView(m) };
            Log("profile", "cap read failed (" + err + "); trying legacy UDP");
        }
        var p = await UdpGetProfile();
        return p is { } pp ? new { ok = true, via = "legacy UDP AvatarPropertiesRequest", profile = UdpView(pp) }
                           : new { ok = false, result = "no profile reply (cap unavailable/failed and UDP timed out)" };
    }

    // volatile keys that may legitimately differ between two reads
    static readonly HashSet<string> VolatileKeys = new() { "online", "display_name_next_update", "sl_about_text" };
    static List<string> ChangedKeys(OSDMap a, OSDMap b)
    {
        var keys = new HashSet<string>(a.Keys); keys.UnionWith(b.Keys);
        return keys.Where(k => !VolatileKeys.Contains(k))
                   .Where(k => OSDParser.SerializeJsonString(a.ContainsKey(k) ? a[k] : new OSD()) != OSDParser.SerializeJsonString(b.ContainsKey(k) ? b[k] : new OSD()))
                   .OrderBy(k => k).ToList();
    }

    public static async Task<object> SetAboutObj(string about)
    {
        if (!LoggedIn) return new { ok = false, result = "not logged in" };
        about ??= "";
        about = about.Replace("\r\n", "\n");
        if (about.Length > MaxAboutChars) return new { ok = false, result = $"about_text too long ({about.Length} > {MaxAboutChars} chars)" };
        if (!await profileLock.WaitAsync(Jitter.Of(30000))) return new { ok = false, result = "another profile update is in progress" };
        try
        {
            var backupDir = Path.GetDirectoryName(LogPath)!;
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            if (ProfileCapUri() != null)
            {
                var (before, err) = await CapGetProfile();
                if (before == null) return new { ok = false, result = "refusing to write: could not read current profile first (" + err + ")" };
                var backup = Path.Combine(backupDir, $"profile-backup-{stamp}.json");
                try { File.WriteAllText(backup, OSDParser.SerializeJsonString(before, true)); } catch { backup = null; }
                // Same as the SL viewer's "save description": a partial PUT with only sl_about_text. The server
                // leaves every other field (images, first-life text, URL, publish flags) as stored. Nothing else is resent.
                var payload = new OSDMap { ["sl_about_text"] = OSD.FromString(about) };
                int status;
                try
                {
                    using var t = new CancellationTokenSource(Jitter.Of(15000));
                    var (resp, _) = await client.HttpCapsClient.PutAsync(ProfileCapUri(), OSDFormat.Xml, payload, t.Token);
                    status = (int)resp.StatusCode;
                }
                catch (Exception ex) { return new { ok = false, via = "AgentProfile capability (PUT)", result = "PUT failed: " + ex.GetBaseException().Message, backup }; }
                Log("profile", $"About text PUT via AgentProfile cap: HTTP {status} ({about.Length} chars)");
                if (status < 200 || status >= 300) return new { ok = false, via = "AgentProfile capability (PUT)", result = $"PUT returned HTTP {status}", backup };
                var (after, err2) = await SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map["sl_about_text"].AsString() == about, 3000);   // ends when the new text reads back
                if (after == null) return new { ok = false, via = "AgentProfile capability (PUT)", http_status = status, result = "written, but read-back failed: " + err2, backup };
                var got = after["sl_about_text"].AsString();
                var changed = ChangedKeys(before, after);
                return new
                {
                    ok = got == about, via = "AgentProfile capability (PUT, sl_about_text only)", http_status = status,
                    readback_matches = got == about, previous_about = before["sl_about_text"].AsString(), about_text = got,
                    other_fields_changed = changed, profile = CapView(after), backup
                };
            }
            else
            {
                var cur = await UdpGetProfile();
                if (cur is not { } p) return new { ok = false, result = "refusing to write: no AvatarPropertiesReply for current profile (10 s)" };
                var backup = Path.Combine(backupDir, $"profile-backup-{stamp}.json");
                try { File.WriteAllText(backup, JsonSerializer.Serialize(UdpView(p))); } catch { backup = null; }
                var prev = p.AboutText;
                var upd = p; // copy of the current values; only AboutText changes
                upd.AboutText = about;
                upd.AllowPublish = p.AllowPublish; upd.MaturePublish = p.MaturePublish;
                client.Self.UpdateProfileUdp(upd);
                Log("profile", $"About text sent via legacy AvatarPropertiesUpdate ({about.Length} chars)");
                var after = await SimPace.ReadUntil(UdpGetProfile, a => a?.AboutText == about, 4000);   // ends when the new text reads back
                if (after is not { } a) return new { ok = false, via = "legacy UDP AvatarPropertiesUpdate", result = "sent, but read-back timed out", backup };
                var diffs = new List<string>();
                if (a.FirstLifeText != p.FirstLifeText) diffs.Add("first_life_text");
                if (a.ProfileImage != p.ProfileImage) diffs.Add("image_id");
                if (a.FirstLifeImage != p.FirstLifeImage) diffs.Add("first_life_image_id");
                if (a.ProfileURL != p.ProfileURL) diffs.Add("profile_url");
                if (((a.Flags ^ p.Flags) & (ProfileFlags.AllowPublish | ProfileFlags.MaturePublish)) != 0) diffs.Add("publish_flags");
                return new
                {
                    ok = a.AboutText == about, via = "legacy UDP AvatarPropertiesUpdate (all fields resent unchanged)", readback_matches = a.AboutText == about,
                    previous_about = prev, about_text = a.AboutText, other_fields_changed = diffs, profile = UdpView(a), backup
                };
            }
        }
        finally { profileLock.Release(); }
    }

    // ---- balance / prices / caps (read-only) ----------------------------
    public static async Task<int?> BalanceAsync()
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        void H(object s, BalanceEventArgs e) => tcs.TrySetResult(e.Balance);
        client.Self.MoneyBalance += H;
        try
        {
            client.Self.RequestBalance();
            return await Task.WhenAny(tcs.Task, Task.Delay(Jitter.Of(8000))) == tcs.Task ? tcs.Task.Result : (int?)null;
        }
        finally { client.Self.MoneyBalance -= H; }
    }

    static readonly string[] InterestingCaps = { "AgentProfile", "UploadAgentProfileImage", "SetDisplayName", "GetDisplayNames", "NewFileAgentInventory", "ViewerBenefits" };
    public static object CapsObj()
    {
        var caps = client.Network.CurrentSim?.Caps;
        return InterestingCaps.ToDictionary(c => c, c => caps?.CapabilityURI(c) != null); // never print cap URLs
    }

    public static async Task<object> UploadPriceObj()
    {
        int econ = -1;
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        void H(object s, PacketReceivedEventArgs e) { if (e.Packet is EconomyDataPacket ep) tcs.TrySetResult(ep.Info.PriceUpload); }
        client.Network.RegisterCallback(PacketType.EconomyData, H);
        try
        {
            client.Network.SendPacket(new EconomyDataRequestPacket());
            if (await Task.WhenAny(tcs.Task, Task.Delay(Jitter.Of(5000))) == tcs.Task) econ = tcs.Task.Result;
        }
        finally { client.Network.UnregisterCallback(PacketType.EconomyData, H); }
        var b = client.Self.Benefits;
        var vb = client.Self.ViewerBenefits?.AccountLevelBenefits;
        return new
        {
            economy_price_upload = econ,
            login_texture_upload_cost = b?.TextureUploadCost, login_large_texture_upload_cost = b?.LargeTextureUploadCost,
            viewer_benefits_texture_upload_cost = vb?.TextureUploadCost, viewer_benefits_large_texture_upload_cost = vb?.LargeTextureUploadCost,
            account_type = client.Self.ViewerBenefits?.AccountType,
            note = "texture_upload_cost applies up to 1024x1024; large_texture_upload_cost tiers apply above (2048x2048)"
        };
    }

    // ---- display name ---------------------------------------------------
    public static async Task<object> DisplayNameObj()
    {
        var me = client.Self.AgentID;
        var (ok, names, bad) = await client.Avatars.GetDisplayNamesAsync(new List<UUID> { me });
        var n = ok ? names?.FirstOrDefault(x => x.ID == me) : null;
        if (n == null) return new { ok = false, result = "GetDisplayNames failed" };
        return new { ok = true, display_name = n.DisplayName, username = n.UserName, legacy_name = n.LegacyFullName, is_default = n.IsDefaultDisplayName,
                     next_update = n.NextUpdate == DateTime.MinValue ? null : n.NextUpdate.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) };
    }

    public static async Task<object> SetDisplayNameObj(string newName)
    {
        newName = (newName ?? "").Trim();
        if (newName.Length < 1 || newName.Length > 31) return new { ok = false, result = "display name must be 1-31 characters" };
        var me = client.Self.AgentID;
        var (ok, names, _) = await client.Avatars.GetDisplayNamesAsync(new List<UUID> { me });
        var cur = ok ? names?.FirstOrDefault(x => x.ID == me) : null;
        if (cur == null) return new { ok = false, result = "could not read current display name (GetDisplayNames failed)" };
        if (cur.DisplayName == newName) return new { ok = true, result = "already set", display_name = cur.DisplayName };
        var cap = client.Network.CurrentSim?.Caps?.CapabilityURI("SetDisplayName");
        if (cap == null) return new { ok = false, result = "SetDisplayName capability not available" };
        var tcs = new TaskCompletionSource<SetDisplayNameReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void H(object s, SetDisplayNameReplyEventArgs e) => tcs.TrySetResult(e);
        client.Self.SetDisplayNameReply += H;
        int http;
        try
        {
            var msg = new LibreMetaverse.Messages.Linden.SetDisplayNameMessage { OldDisplayName = cur.DisplayName, NewDisplayName = newName };
            using (var t = new CancellationTokenSource(Jitter.Of(15000)))
            {
                var (resp, _) = await client.HttpCapsClient.PostAsync(cap, OSDFormat.Xml, msg.Serialize(), t.Token);
                http = (int)resp.StatusCode;
            }
            Log("profile", $"SetDisplayName '{cur.DisplayName}' -> '{newName}': HTTP {http}");
            var got = await Task.WhenAny(tcs.Task, Task.Delay(Jitter.Of(20000))) == tcs.Task ? tcs.Task.Result : null;
            await SimPace.Settle(1500);   // the name service has no change event; settle stretches with server speed
            var after = await DisplayNameObj();
            Log("profile", $"SetDisplayNameReply: {(got == null ? "none" : $"{got.Status} {got.Reason}")}");
            return new
            {
                ok = got?.Status == 200, http_status = http, previous = cur.DisplayName, previous_next_update = cur.NextUpdate.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture),
                reply_status = got?.Status, reply_reason = got?.Reason, reply_display_name = got?.DisplayName?.DisplayName,
                reply_next_update = got?.DisplayName == null ? null : got.DisplayName.NextUpdate.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture),
                lookup_after = after
            };
        }
        catch (Exception ex) { return new { ok = false, result = "SetDisplayName failed: " + ex.GetBaseException().Message }; }
        finally { client.Self.SetDisplayNameReply -= H; }
    }

    // ---- profile picture via UploadAgentProfileImage (free cap used by the SL viewer's "Upload Photo") ----
    // Two stages, exactly like llpanelprofile.cpp post_profile_image(): POST {"profile-image-asset":"sl_image_id"} to the cap
    // -> {"uploader": url}; POST the J2C codestream (Content-Type application/jp2) to the uploader -> {"state":"complete","new_asset":uuid}.
    // No inventory item, no expected_upload_cost. One attempt only. Aborts if stage 1 mentions any price/cost/fee.
    static readonly SemaphoreSlim imageLock = new(1, 1);
    public static async Task<object> SetProfileImageObj(string path)
    {
        path = (path ?? "").Trim().Trim('"');
        if (!File.Exists(path)) return new { ok = false, result = "file not found: " + path };
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0x4F || bytes[2] != 0xFF || bytes[3] != 0x51)
            return new { ok = false, result = "not a raw JPEG2000 codestream (.j2c, magic FF4FFF51)" };
        if (bytes.Length > 4_000_000) return new { ok = false, result = "file too large" };
        var cap = client.Network.CurrentSim?.Caps?.CapabilityURI("UploadAgentProfileImage");
        if (cap == null) return new { ok = false, result = "UploadAgentProfileImage capability not offered by this region; NOT falling back to a paid upload" };
        if (ProfileCapUri() == null) return new { ok = false, result = "AgentProfile capability missing; cannot verify" };
        if (!await imageLock.WaitAsync(Jitter.Of(1000))) return new { ok = false, result = "another image upload is in progress" };
        try
        {
            var (before, err0) = await CapGetProfile();
            if (before == null) return new { ok = false, result = "cannot read profile before upload: " + err0 };
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = Path.Combine(Path.GetDirectoryName(LogPath)!, $"profile-backup-{stamp}.json");
            try { File.WriteAllText(backup, OSDParser.SerializeJsonString(before, true)); } catch { backup = null; }
            var balBefore = await BalanceAsync();
            // stage 1
            OSDMap r1;
            int s1;
            using (var t = new CancellationTokenSource(Jitter.Of(20000)))
            {
                var (resp, data) = await client.HttpCapsClient.PostAsync(cap, OSDFormat.Xml, new OSDMap { ["profile-image-asset"] = OSD.FromString("sl_image_id") }, t.Token);
                s1 = (int)resp.StatusCode;
                r1 = data != null && data.Length > 0 ? OSDParser.Deserialize(data) as OSDMap : null;
            }
            var keys1 = r1?.Keys.ToList() ?? new List<string>();
            Log("profile", $"UploadAgentProfileImage stage 1: HTTP {s1}, keys [{string.Join(",", keys1)}]");
            if (s1 < 200 || s1 >= 300 || r1 == null || !r1.ContainsKey("uploader"))
                return new { ok = false, stage = 1, http_status = s1, response_keys = keys1, state = r1?["state"].AsString(), message = r1?["message"].AsString(), balance_before = balBefore };
            var priceKeys = keys1.Where(k => k.Contains("cost", StringComparison.OrdinalIgnoreCase) || k.Contains("price", StringComparison.OrdinalIgnoreCase) || k.Contains("fee", StringComparison.OrdinalIgnoreCase)).ToList();
            if (priceKeys.Count > 0 && priceKeys.Any(k => r1[k].AsInteger() != 0))
                return new { ok = false, stage = 1, result = "ABORTED before sending image: stage-1 response mentions a price", price_fields = priceKeys.ToDictionary(k => k, k => r1[k].AsString()) };
            var uploader = r1["uploader"].AsUri();
            // stage 2
            int s2; OSDMap r2; string raw2 = null;
            using (var t = new CancellationTokenSource(Jitter.Of(60000)))
            {
                var (resp, data) = await client.HttpCapsClient.PostAsync(uploader, "application/jp2", bytes, t.Token);
                s2 = (int)resp.StatusCode;
                r2 = null;
                if (data != null && data.Length > 0) { try { r2 = OSDParser.Deserialize(data) as OSDMap; } catch { } if (r2 == null) raw2 = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 300)); }
            }
            var state = r2?["state"].AsString(); var newAsset = r2 != null ? r2["new_asset"].AsUUID() : UUID.Zero;
            Log("profile", $"UploadAgentProfileImage stage 2: HTTP {s2}, state {state}, new_asset {newAsset}, {bytes.Length} bytes");
            if (s2 < 200 || s2 >= 300 || state != "complete" || newAsset == UUID.Zero)
            {
                var bf = await BalanceAsync();
                return new { ok = false, stage = 2, http_status = s2, state, message = r2?["message"].AsString(), raw = raw2, response_keys = r2?.Keys.ToList(), balance_before = balBefore, balance_after = bf };
            }
            var (after, err1) = await SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map["sl_image_id"].AsUUID() == newAsset, 4000);   // ends when the new image reads back
            string putNote = null;
            if (after != null && after["sl_image_id"].AsUUID() != newAsset)
            {
                // server did not attach it itself; set only sl_image_id (partial PUT, like the viewer's "Change Photo")
                using var t = new CancellationTokenSource(Jitter.Of(15000));
                var (resp, _) = await client.HttpCapsClient.PutAsync(ProfileCapUri(), OSDFormat.Xml, new OSDMap { ["sl_image_id"] = OSD.FromUUID(newAsset) }, t.Token);
                putNote = $"server had not set sl_image_id; PUT sl_image_id -> HTTP {(int)resp.StatusCode}";
                Log("profile", putNote);
                (after, err1) = await SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map["sl_image_id"].AsUUID() == newAsset, 3000);
            }
            var balAfter = await BalanceAsync();
            if (after == null) return new { ok = false, new_asset = newAsset.ToString(), result = "uploaded, but read-back failed: " + err1, balance_before = balBefore, balance_after = balAfter };
            var changed = ChangedKeys(before, after).Where(k => k != "sl_image_id").ToList();
            return new
            {
                ok = after["sl_image_id"].AsUUID() == newAsset, via = "UploadAgentProfileImage (free profile upload cap)", new_asset = newAsset.ToString(),
                readback_image_id = after["sl_image_id"].AsUUID().ToString(), previous_image_id = before["sl_image_id"].AsUUID().ToString(),
                about_unchanged = after["sl_about_text"].AsString() == before["sl_about_text"].AsString(), about_text = after["sl_about_text"].AsString(),
                other_fields_changed = changed, put_note = putNote, bytes = bytes.Length, balance_before = balBefore, balance_after = balAfter, backup
            };
        }
        catch (Exception ex) { return new { ok = false, result = "profile image upload failed: " + ex.GetBaseException().Message }; }
        finally { imageLock.Release(); }
    }

    // ---- clear profile picture (viewer "Remove Photo": partial PUT sl_image_id = null UUID) ----
    public static async Task<object> ClearProfileImageObj()
    {
        if (!LoggedIn) return new { ok = false, result = "not logged in" };
        if (ProfileCapUri() == null) return new { ok = false, result = "AgentProfile capability missing" };
        if (!await imageLock.WaitAsync(Jitter.Of(1000))) return new { ok = false, result = "another image operation is in progress" };
        try
        {
            var (before, err0) = await CapGetProfile();
            if (before == null) return new { ok = false, result = "refusing to write: could not read current profile first (" + err0 + ")" };
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = Path.Combine(Path.GetDirectoryName(LogPath)!, $"profile-backup-{stamp}.json");
            try { File.WriteAllText(backup, OSDParser.SerializeJsonString(before, true)); } catch { backup = null; }
            int status;
            using (var t = new CancellationTokenSource(Jitter.Of(15000)))
            {
                var (resp, _) = await client.HttpCapsClient.PutAsync(ProfileCapUri(), OSDFormat.Xml, new OSDMap { ["sl_image_id"] = OSD.FromUUID(UUID.Zero) }, t.Token);
                status = (int)resp.StatusCode;
            }
            Log("profile", $"clear profile image: PUT sl_image_id=00000000-... via AgentProfile cap: HTTP {status}");
            if (status < 200 || status >= 300) return new { ok = false, via = "AgentProfile capability (PUT sl_image_id only)", http_status = status, backup };
            var (after, err1) = await SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map["sl_image_id"].AsUUID() == UUID.Zero, 3000);   // ends when the cleared image reads back
            if (after == null) return new { ok = false, http_status = status, result = "written, but read-back failed: " + err1, backup };
            var changed = ChangedKeys(before, after).Where(k => k != "sl_image_id").ToList();
            return new
            {
                ok = after["sl_image_id"].AsUUID() == UUID.Zero, via = "AgentProfile capability (PUT sl_image_id only)", http_status = status,
                previous_image_id = before["sl_image_id"].AsUUID().ToString(), readback_image_id = after["sl_image_id"].AsUUID().ToString(),
                about_unchanged = after["sl_about_text"].AsString() == before["sl_about_text"].AsString(), about_text = after["sl_about_text"].AsString(),
                other_fields_changed = changed, backup
            };
        }
        catch (Exception ex) { return new { ok = false, result = "clear profile image failed: " + ex.GetBaseException().Message }; }
        finally { imageLock.Release(); }
    }

    // ---- paid texture upload (NewFileAgentInventory, the viewer's File > Upload > Image path) ----
    // Guarded: one paid upload per marker file, hard ceiling MaxPaidUploadL, price checked from ViewerBenefits
    // (2K tier) before stage 1 and against any price field in the stage-1 reply before the image is sent.
    // Never calls PayUploadFee / any L$ transfer; the server itself charges on stage-2 completion.
    const int MaxPaidUploadL = 50;
    // one marker per approved upload: paid-upload.done = 2026-09-25 Burne-Jones profile 2K; paid-upload-firstlife.done = First Life 2K; paid-upload-profile-20261021.done = 2026-10-21 profile 2K;
    // this build = 2026-10-31 profile photo 2K (David approved the fee in chat t2847u, ~16:20 PT)
    internal static readonly string PaidMarker = "/workspace/secondlife/paid-upload-profile-20261031.done";

    static (int w, int h)? J2cDims(byte[] b)
    {
        if (b.Length < 24 || b[0] != 0xFF || b[1] != 0x4F || b[2] != 0xFF || b[3] != 0x51) return null;
        int U32(int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
        int xs = U32(8), ys = U32(12), xo = U32(16), yo = U32(20);
        return (xs - xo, ys - yo);
    }

    // pure (tests): LL's published 2K upload fee by AgentProfile customer_type; -1 = unknown.
    // 2026-10-21: "Monthly" (Premium, monthly billing) was charged L$40; the login/stage-1 price of 10 is wrong for 2K.
    internal static int TwoKFeeFor(string customerType) => customerType switch
    { "Base" or "Plus" => 50, "Premium" or "Monthly" => 40, "Premium_Plus" or "Premium Plus" or "PremiumPlus" => 0, _ => -1 };

    // pure (tests): stage 2 refused the fee before charging -> the paid-upload guard may be re-armed
    internal static bool FeeRefusedNoCharge(string state, string message, int? balBefore, int? balAfter) =>
        state == "failure" && (message ?? "").Contains("different upload fee") && balBefore != null && balAfter == balBefore;

    static async Task<(int cost, object info)> TextureCostFor(int w, int h)
    {
        LibreMetaverse.Messages.Linden.ViewerBenefitsMessage vbm = null;
        try { using var t = new CancellationTokenSource(Jitter.Of(15000)); vbm = await client.Self.GetViewerBenefitsAsync(t.Token); } catch { }
        var vb = vbm?.AccountLevelBenefits;
        var lb = client.Self.Benefits;
        int std = vb?.TextureUploadCost ?? lb?.TextureUploadCost ?? -1;
        var large = vb?.LargeTextureUploadCost?.ToList() ?? new List<int>();
        bool big = (long)w * h > 1024L * 1024L;
        // viewer (llagentbenefits.cpp): 2K cost = sorted large_texture_upload_cost[0]; falls back to texture_upload_cost if absent
        int cost = !big ? std : (large.Count > 0 ? large.OrderBy(x => x).First() : std);
        string source = !big ? "texture_upload_cost" : large.Count > 0 ? "server large_texture_upload_cost" : null;
        string customerType = null;
        if (big && large.Count == 0)
        {
            // No 2K tier from login/ViewerBenefits (LibreMetaverse falls back to the 1K price, which the server rejects with
            // "The server expects a different upload fee"). Use LL's published 2K schedule keyed by the profile's customer_type.
            var (pm, _) = await CapGetProfile();
            customerType = pm?["customer_type"].AsString();
            cost = TwoKFeeFor(customerType);
            source = $"LL 2K schedule for customer_type '{customerType}'";
        }
        return (cost, new
        {
            price_source = source, customer_type = customerType,
            width = w, height = h, is_2k = big, account_type = vbm?.AccountType,
            viewer_benefits_texture_upload_cost = vb?.TextureUploadCost, viewer_benefits_large_texture_upload_cost = vb?.LargeTextureUploadCost,
            login_texture_upload_cost = lb?.TextureUploadCost, login_large_texture_upload_cost = lb?.LargeTextureUploadCost,
            viewer_benefits_fetched = vbm != null, large_tier_from_server = large.Count > 0
        });
    }

    static async Task<UUID> TexturesFolder()
    {
        var f = client.Inventory.FindFolderForType(FolderType.Texture);
        var root = client.Inventory.Store?.RootFolder?.UUID ?? client.Network.LoginResponseData?.InventoryRoot ?? UUID.Zero;
        if (root == UUID.Zero) return UUID.Zero;
        if (f != UUID.Zero && f != root) return f;
        try
        {
            using var t = new CancellationTokenSource(Jitter.Of(20000));
            var items = await client.Inventory.FolderContentsAsync(root, client.Self.AgentID, true, false, InventorySortOrder.ByName, t.Token);
            var tf = items?.OfType<InventoryFolder>().FirstOrDefault(x => x.PreferredType == FolderType.Texture);
            if (tf != null) return tf.UUID;
        }
        catch { }
        return UUID.Zero;
    }

    static OSDMap PaidStage1Body(UUID folder, string name, int expected, string description = null) => new OSDMap
    {
        ["folder_id"] = OSD.FromUUID(folder), ["asset_type"] = OSD.FromString("texture"), ["inventory_type"] = OSD.FromString("texture"),
        ["name"] = OSD.FromString(name), ["description"] = OSD.FromString(description ?? name),
        ["next_owner_mask"] = OSD.FromInteger((int)(PermissionMask.Move | PermissionMask.Transfer | PermissionMask.Copy | PermissionMask.Modify)),
        ["group_mask"] = OSD.FromInteger(0), ["everyone_mask"] = OSD.FromInteger(0),
        ["expected_upload_cost"] = OSD.FromInteger(expected)
    };

    static Dictionary<string, string> SafeKeys(OSDMap m) => m == null ? null :
        m.Keys.ToDictionary(k => k, k => k == "uploader" ? "(url hidden)" : m[k].AsString());

    // quote: dims + benefits price + textures folder + balance; with probe=true also does stage 1 only
    // (reply keys shown, uploader URL discarded, nothing sent to it, so no asset and no charge).
    public static async Task<object> UploadQuoteObj(string path, bool probe)
    {
        path = (path ?? "").Trim().Trim('"');
        if (!File.Exists(path)) return new { ok = false, result = "file not found: " + path };
        var bytes = File.ReadAllBytes(path);
        var d = J2cDims(bytes);
        if (d == null) return new { ok = false, result = "not a raw JPEG2000 codestream (.j2c)" };
        var (cost, info) = await TextureCostFor(d.Value.w, d.Value.h);
        var folder = await TexturesFolder();
        var bal = await BalanceAsync();
        object stage1 = null;
        if (probe)
        {
            var cap = client.Network.CurrentSim?.Caps?.CapabilityURI("NewFileAgentInventory");
            if (cap == null) stage1 = "NewFileAgentInventory cap missing";
            else
            {
                using var t = new CancellationTokenSource(Jitter.Of(20000));
                var (resp, data) = await client.HttpCapsClient.PostAsync(cap, OSDFormat.Xml, PaidStage1Body(folder, "(probe - not uploaded)", cost), t.Token);
                OSDMap r = null; try { r = data != null && data.Length > 0 ? OSDParser.Deserialize(data) as OSDMap : null; } catch { }
                stage1 = new { http_status = (int)resp.StatusCode, reply = SafeKeys(r) };
                Log("upload", $"quote probe stage 1 only: HTTP {(int)resp.StatusCode}, keys [{string.Join(",", r?.Keys ?? new List<string>())}] (uploader discarded)");
            }
        }
        var bal2 = probe ? await BalanceAsync() : bal;
        return new { ok = true, file = path, bytes = bytes.Length, expected_cost = cost, price_info = info, textures_folder = folder.ToString(), balance = bal, stage1_probe = stage1, balance_after_probe = bal2, marker_exists = File.Exists(PaidMarker) };
    }

    static readonly SemaphoreSlim paidLock = new(1, 1);
    public static async Task<object> PaidTextureUploadObj(int maxL, string path, string name)
    {
        path = (path ?? "").Trim().Trim('"'); name = (name ?? "").Trim();
        if (maxL < 0 || maxL > MaxPaidUploadL) return new { ok = false, result = $"max price must be 0..{MaxPaidUploadL}" };
        if (name.Length == 0 || name.Length > 63) return new { ok = false, result = "name must be 1-63 chars" };
        if (File.Exists(PaidMarker)) return new { ok = false, result = "REFUSED: a paid upload was already done/attempted (marker " + PaidMarker + ")" };
        if (!File.Exists(path)) return new { ok = false, result = "file not found: " + path };
        var bytes = File.ReadAllBytes(path);
        var d = J2cDims(bytes);
        if (d == null) return new { ok = false, result = "not a raw JPEG2000 codestream (.j2c)" };
        var (w, h) = d.Value;
        bool Pow2(int v) => v >= 16 && v <= 2048 && (v & (v - 1)) == 0;
        if (!Pow2(w) || !Pow2(h)) return new { ok = false, result = $"dimensions {w}x{h} must be powers of two <= 2048" };
        if (bytes.Length > 8_000_000) return new { ok = false, result = "file too large" };
        var cap = client.Network.CurrentSim?.Caps?.CapabilityURI("NewFileAgentInventory");
        if (cap == null) return new { ok = false, result = "NewFileAgentInventory capability missing" };
        if (!await paidLock.WaitAsync(Jitter.Of(1000))) return new { ok = false, result = "another paid upload is in progress" };
        try
        {
            var (cost, info) = await TextureCostFor(w, h);
            // 2026-10-21: customer_type 'Monthly' (not in the schedule) -> the caller's approved max is sent as the expected fee
            bool costFromMax = false;
            if (cost < 0 && w * h > 1024 * 1024) { cost = maxL; costFromMax = true; }
            if (cost < 0) return new { ok = false, result = "could not determine upload price", price_info = info };
            if (cost > maxL) return new { ok = false, result = $"STOPPED: price L${cost} exceeds max L${maxL}; nothing uploaded", price_info = info };
            var folder = await TexturesFolder();
            if (folder == UUID.Zero) return new { ok = false, result = "Textures folder not found; nothing uploaded" };
            var balBefore = await BalanceAsync();
            if (balBefore == null) return new { ok = false, result = "no balance reply; nothing uploaded" };
            if (balBefore < cost) return new { ok = false, result = $"balance L${balBefore} < price L${cost}; nothing uploaded" };
            // stage 1
            OSDMap r1; int s1;
            using (var t = new CancellationTokenSource(Jitter.Of(20000)))
            {
                var (resp, data) = await client.HttpCapsClient.PostAsync(cap, OSDFormat.Xml, PaidStage1Body(folder, name, cost), t.Token);
                s1 = (int)resp.StatusCode;
                r1 = null; try { r1 = data != null && data.Length > 0 ? OSDParser.Deserialize(data) as OSDMap : null; } catch { }
            }
            Log("upload", $"paid texture stage 1: HTTP {s1}, keys [{string.Join(",", r1?.Keys ?? new List<string>())}], expected_upload_cost {cost}");
            if (s1 < 200 || s1 >= 300 || r1 == null || r1["state"].AsString() != "upload" || !r1.ContainsKey("uploader"))
                return new { ok = false, stage = 1, http_status = s1, reply = SafeKeys(r1), result = "stage 1 refused; nothing uploaded, no charge", balance_before = balBefore };
            foreach (var k in r1.Keys.Where(k => k.Contains("price", StringComparison.OrdinalIgnoreCase) || k.Contains("cost", StringComparison.OrdinalIgnoreCase) || k.Contains("fee", StringComparison.OrdinalIgnoreCase)))
                if (r1[k].AsInteger() > maxL)
                    return new { ok = false, stage = 1, result = $"STOPPED: stage-1 reply {k}={r1[k].AsInteger()} exceeds max L${maxL}; image NOT sent", reply = SafeKeys(r1), balance_before = balBefore };
            var stage1Reply = SafeKeys(r1);
            var uploader = r1["uploader"].AsUri();
            // one attempt only; marker written first so this can never be repeated (even after a crash)
            File.WriteAllText(PaidMarker, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss zzz} paid texture upload '{name}' {w}x{h} {bytes.Length} bytes, expected L${cost}\n");
            int s2; OSDMap r2 = null; string raw2 = null;
            try
            {
                using var t = new CancellationTokenSource(Jitter.Of(80000));
                var (resp, data) = await client.HttpCapsClient.PostAsync(uploader, "application/octet-stream", bytes, t.Token);
                s2 = (int)resp.StatusCode;
                if (data != null && data.Length > 0) { try { r2 = OSDParser.Deserialize(data) as OSDMap; } catch { } if (r2 == null) raw2 = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 300)); }
            }
            catch (Exception ex) { s2 = -1; raw2 = "stage 2 exception: " + ex.GetBaseException().Message; }
            var state = r2?["state"].AsString();
            var newAsset = r2 != null ? r2["new_asset"].AsUUID() : UUID.Zero;
            var newItem = r2 != null ? r2["new_inventory_item"].AsUUID() : UUID.Zero;
            var price = r2 != null && r2.ContainsKey("upload_price") ? r2["upload_price"].AsInteger() : (int?)null;
            Log("upload", $"paid texture stage 2: HTTP {s2}, state {state}, new_asset {newAsset}, item {newItem}, upload_price {price?.ToString() ?? "-"}, {bytes.Length} bytes");
            var balAfter = await SimPace.ReadUntil(BalanceAsync, b => b.HasValue && b != balBefore, 4000);   // ends when the charge shows (a refused upload waits the stretched deadline)
            File.AppendAllText(PaidMarker, $"result: HTTP {s2} state {state} asset {newAsset} item {newItem} upload_price {price} balance {balBefore} -> {balAfter}\n");
            // fee mismatch = server refused before charging: re-arm the guard (marker kept as a record under another name)
            if (FeeRefusedNoCharge(state, r2?["message"].AsString(), balBefore, balAfter))
                try { File.Move(PaidMarker, PaidMarker + $".feemismatch-L{cost}-{DateTime.Now:yyyyMMdd-HHmmss}"); } catch { }
            if (newItem != UUID.Zero) try { client.Inventory.RequestFetchInventory(newItem, client.Self.AgentID); } catch { }
            return new
            {
                ok = s2 >= 200 && s2 < 300 && state == "complete" && newAsset != UUID.Zero,
                http_status = s2, state, new_asset = newAsset.ToString(), new_inventory_item = newItem.ToString(), upload_price = price,
                expected_cost = cost, cost_from_max = costFromMax, price_info = info, textures_folder = folder.ToString(), name, width = w, height = h, bytes = bytes.Length,
                stage1_reply = stage1Reply, reply = SafeKeys(r2), raw = raw2, balance_before = balBefore, balance_after = balAfter
            };
        }
        catch (Exception ex) { return new { ok = false, result = "paid upload failed: " + ex.GetBaseException().Message }; }
        finally { paidLock.Release(); }
    }

    // set profile picture to an existing texture asset UUID: partial PUT {"sl_image_id": uuid} (viewer "Change Photo"), read-back
    public static async Task<object> SetProfileImageIdObj(string idText)
    {
        if (!UUID.TryParse((idText ?? "").Trim(), out var id) || id == UUID.Zero) return new { ok = false, result = "usage: profile image-id <texture asset uuid>" };
        if (ProfileCapUri() == null) return new { ok = false, result = "AgentProfile capability missing" };
        if (!await imageLock.WaitAsync(Jitter.Of(1000))) return new { ok = false, result = "another image operation is in progress" };
        try
        {
            var (before, err0) = await CapGetProfile();
            if (before == null) return new { ok = false, result = "refusing to write: could not read current profile first (" + err0 + ")" };
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = Path.Combine(Path.GetDirectoryName(LogPath)!, $"profile-backup-{stamp}.json");
            try { File.WriteAllText(backup, OSDParser.SerializeJsonString(before, true)); } catch { backup = null; }
            int status; string body = null;
            using (var t = new CancellationTokenSource(Jitter.Of(15000)))
            {
                var (resp, data) = await client.HttpCapsClient.PutAsync(ProfileCapUri(), OSDFormat.Xml, new OSDMap { ["sl_image_id"] = OSD.FromUUID(id) }, t.Token);
                status = (int)resp.StatusCode;
                if (data != null && data.Length > 0) body = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 300));
            }
            Log("profile", $"set profile image: PUT sl_image_id={id} via AgentProfile cap: HTTP {status}");
            var (after, err1) = await SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map["sl_image_id"].AsUUID() == id, 3000);   // ends when the new image reads back
            if (after == null) return new { ok = false, http_status = status, response = body, result = "read-back failed: " + err1, backup };
            var changed = ChangedKeys(before, after).Where(k => k != "sl_image_id").ToList();
            return new
            {
                ok = status >= 200 && status < 300 && after["sl_image_id"].AsUUID() == id, via = "AgentProfile capability (PUT sl_image_id only)", http_status = status, response = body,
                previous_image_id = before["sl_image_id"].AsUUID().ToString(), readback_image_id = after["sl_image_id"].AsUUID().ToString(),
                about_unchanged = after["sl_about_text"].AsString() == before["sl_about_text"].AsString(), about_text = after["sl_about_text"].AsString(),
                other_fields_changed = changed, backup
            };
        }
        catch (Exception ex) { return new { ok = false, result = "set profile image id failed: " + ex.GetBaseException().Message }; }
        finally { imageLock.Release(); }
    }

    // ---- First Life tab (fl_about_text / fl_image_id): partial PUT of ONE field, same as the viewer ----
    static readonly HashSet<string> ReadVolatileKeys = new() { "online", "display_name_next_update" };
    static List<string> ChangedKeysExcept(OSDMap a, OSDMap b, string field)
    {
        var keys = new HashSet<string>(a.Keys); keys.UnionWith(b.Keys);
        return keys.Where(k => k != field && !ReadVolatileKeys.Contains(k))
                   .Where(k => OSDParser.SerializeJsonString(a.ContainsKey(k) ? a[k] : new OSD()) != OSDParser.SerializeJsonString(b.ContainsKey(k) ? b[k] : new OSD()))
                   .OrderBy(k => k).ToList();
    }

    public static async Task<object> SetFirstLifeAboutObj(string text)
    {
        if (!LoggedIn) return new { ok = false, result = "not logged in" };
        text ??= "";
        text = text.Replace("\r\n", "\n");
        if (text.Length > MaxAboutChars) return new { ok = false, result = $"fl_about_text too long ({text.Length} > {MaxAboutChars} chars)" };
        if (ProfileCapUri() == null) return new { ok = false, result = "AgentProfile capability missing (no legacy fallback for First Life)" };
        if (!await profileLock.WaitAsync(Jitter.Of(30000))) return new { ok = false, result = "another profile update is in progress" };
        try
        {
            var (before, err) = await CapGetProfile();
            if (before == null) return new { ok = false, result = "refusing to write: could not read current profile first (" + err + ")" };
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = Path.Combine(Path.GetDirectoryName(LogPath)!, $"profile-backup-{stamp}.json");
            try { File.WriteAllText(backup, OSDParser.SerializeJsonString(before, true)); } catch { backup = null; }
            var payload = new OSDMap { ["fl_about_text"] = OSD.FromString(text) };
            int status;
            try
            {
                using var t = new CancellationTokenSource(Jitter.Of(15000));
                var (resp, _) = await client.HttpCapsClient.PutAsync(ProfileCapUri(), OSDFormat.Xml, payload, t.Token);
                status = (int)resp.StatusCode;
            }
            catch (Exception ex) { return new { ok = false, via = "AgentProfile capability (PUT)", result = "PUT failed: " + ex.GetBaseException().Message, backup }; }
            Log("profile", $"First Life text PUT via AgentProfile cap: HTTP {status} ({text.Length} chars)");
            if (status < 200 || status >= 300) return new { ok = false, via = "AgentProfile capability (PUT)", result = $"PUT returned HTTP {status}", backup };
            var (after, err2) = await SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map["fl_about_text"].AsString() == text, 3000);   // ends when the new text reads back
            if (after == null) return new { ok = false, via = "AgentProfile capability (PUT)", http_status = status, result = "written, but read-back failed: " + err2, backup };
            var got = after["fl_about_text"].AsString();
            var changed = ChangedKeysExcept(before, after, "fl_about_text");
            return new
            {
                ok = got == text && changed.Count == 0, via = "AgentProfile capability (PUT, fl_about_text only)", http_status = status,
                readback_matches = got == text, previous_fl_about = before["fl_about_text"].AsString(), fl_about_text = got,
                other_fields_changed = changed,
                sl_about_unchanged = after["sl_about_text"].AsString() == before["sl_about_text"].AsString(),
                sl_image_unchanged = after["sl_image_id"].AsUUID() == before["sl_image_id"].AsUUID(),
                profile = CapView(after), backup
            };
        }
        catch (Exception ex) { return new { ok = false, result = "set first life text failed: " + ex.GetBaseException().Message }; }
        finally { profileLock.Release(); }
    }

    public static async Task<object> SetFirstLifeImageIdObj(string idText)
    {
        if (!UUID.TryParse((idText ?? "").Trim(), out var id) || id == UUID.Zero) return new { ok = false, result = "usage: profile fl-image-id <texture asset uuid>" };
        if (!LoggedIn) return new { ok = false, result = "not logged in" };
        if (ProfileCapUri() == null) return new { ok = false, result = "AgentProfile capability missing" };
        if (!await imageLock.WaitAsync(Jitter.Of(1000))) return new { ok = false, result = "another image operation is in progress" };
        try
        {
            var (before, err0) = await CapGetProfile();
            if (before == null) return new { ok = false, result = "refusing to write: could not read current profile first (" + err0 + ")" };
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = Path.Combine(Path.GetDirectoryName(LogPath)!, $"profile-backup-{stamp}.json");
            try { File.WriteAllText(backup, OSDParser.SerializeJsonString(before, true)); } catch { backup = null; }
            int status; string body = null;
            using (var t = new CancellationTokenSource(Jitter.Of(15000)))
            {
                var (resp, data) = await client.HttpCapsClient.PutAsync(ProfileCapUri(), OSDFormat.Xml, new OSDMap { ["fl_image_id"] = OSD.FromUUID(id) }, t.Token);
                status = (int)resp.StatusCode;
                if (data != null && data.Length > 0) body = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 300));
            }
            Log("profile", $"set first life image: PUT fl_image_id={id} via AgentProfile cap: HTTP {status}");
            var (after, err1) = await SimPace.ReadUntil(CapGetProfile, r => r.map != null && r.map["fl_image_id"].AsUUID() == id, 3000);   // ends when the new image reads back
            if (after == null) return new { ok = false, http_status = status, response = body, result = "read-back failed: " + err1, backup };
            var changed = ChangedKeysExcept(before, after, "fl_image_id");
            return new
            {
                ok = status >= 200 && status < 300 && after["fl_image_id"].AsUUID() == id && changed.Count == 0, via = "AgentProfile capability (PUT fl_image_id only)", http_status = status, response = body,
                previous_fl_image_id = before["fl_image_id"].AsUUID().ToString(), readback_fl_image_id = after["fl_image_id"].AsUUID().ToString(),
                sl_image_id = after["sl_image_id"].AsUUID().ToString(),
                sl_about_unchanged = after["sl_about_text"].AsString() == before["sl_about_text"].AsString(),
                fl_about_unchanged = after["fl_about_text"].AsString() == before["fl_about_text"].AsString(),
                other_fields_changed = changed, backup
            };
        }
        catch (Exception ex) { return new { ok = false, result = "set first life image id failed: " + ex.GetBaseException().Message }; }
        finally { imageLock.Release(); }
    }

    // ---- helpers ------------------------------------------------------
    static string Fmt(Vector3 v) => string.Format(CultureInfo.InvariantCulture, "<{0:F1}, {1:F1}, {2:F1}>", v.X, v.Y, v.Z);
    static bool F(string s, out float f) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out f);

    static Simulator Sim => client.Network.CurrentSim ?? throw new InvalidOperationException("not connected to a region");

    // dist = -1 when the avatar sits on an object we have not received yet (position unknown)
    static List<(Avatar av, Vector3 pos, float dist)> Avatars()
    {
        var sim = Sim; var me = client.Self.SimPosition;
        return sim.ObjectsAvatars.Values.Where(a => a != null && a.ID != client.Self.AgentID)
            .Select(a =>
            {
                if (a.ParentID != 0 && !sim.ObjectsPrimitives.ContainsKey(a.ParentID)) return (a, Vector3.Zero, -1f);
                var p = PositionHelper.GetAvatarPosition(sim, a); return (a, p, Vector3.Distance(p, me));
            })
            .OrderBy(t => t.Item3 < 0 ? float.MaxValue : t.Item3).ToList();
    }

    static async Task EnsureProperties(Simulator sim, List<Primitive> prims)
    {
        var need = prims.Where(p => p.Properties == null).ToList();
        if (need.Count == 0) return;
        var waiting = new HashSet<UUID>(need.Select(p => p.ID));
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void H(object s, ObjectPropertiesEventArgs e)
        {
            lock (waiting) { waiting.Remove(e.Properties.ObjectID); if (waiting.Count == 0) tcs.TrySetResult(true); }
        }
        client.Objects.ObjectProperties += H;
        try
        {
            foreach (var chunk in need.Chunk(50))
                client.Objects.SelectObjects(sim, chunk.Select(p => p.LocalID).ToArray(), true);
            await Task.WhenAny(tcs.Task, Task.Delay(Jitter.Of(Math.Min(15000, 2000 + 20 * need.Count))));
        }
        finally
        {
            client.Objects.ObjectProperties -= H;
            try { foreach (var chunk in need.Chunk(50)) client.Objects.DeselectObjects(sim, chunk.Select(p => p.LocalID).ToArray()); } catch { }
        }
        var owners = need.Where(p => p.Properties != null).Select(p => p.Properties!.OwnerID).Distinct()
            .Where(o => o != UUID.Zero && !idToName.ContainsKey(o)).ToList();
        if (owners.Count > 0) { client.Avatars.RequestAvatarNames(owners); await SimPace.Until(() => { lock (nameToId) return owners.All(idToName.ContainsKey); }, 1500); }   // ends when every owner name arrived (UUIDNameReply)
    }

    static Dictionary<uint, List<string>> Sitters(Simulator sim)
    {
        // map root-prim localID -> names of avatars seated on it (or on one of its child prims)
        var res = new Dictionary<uint, List<string>>();
        foreach (var a in sim.ObjectsAvatars.Values)
        {
            if (a == null || a.ParentID == 0) continue;
            uint root = a.ParentID;
            if (sim.ObjectsPrimitives.TryGetValue(root, out var p) && p.ParentID != 0 && sim.ObjectsPrimitives.ContainsKey(p.ParentID)) root = p.ParentID;
            if (!res.TryGetValue(root, out var l)) res[root] = l = new();
            l.Add(a.ID == client.Self.AgentID ? "ME" : a.Name);
        }
        return res;
    }

    static async Task<string> Objects(float radius, string filter, int max = 60)
    {
        var sim = Sim; var me = client.Self.SimPosition;
        // current region and (Neighbors.cs) connected neighbors, positions in the current region's frame
        var roots = ViewSims().SelectMany(v => v.sim.ObjectsPrimitives.Values
            .Where(p => p != null && p.ParentID == 0 && p.PrimData.PCode == PCode.Prim)
            .Select(p => (p, s: v.sim, pos: p.Position + v.off)))
            .Select(t => (t.p, t.s, t.pos, d: Vector3.Distance(t.pos, me)))
            .Where(t => t.d <= radius).OrderBy(t => t.d).Take(string.IsNullOrEmpty(filter) ? 400 : 3000).ToList();
        foreach (var g in roots.GroupBy(t => t.s)) await EnsureProperties(g.Key, g.Select(t => t.p).ToList());
        var sits = roots.Select(t => t.s).Distinct().ToDictionary(x => x, x => Sitters(x));
        var sb = new StringBuilder();
        int n = 0;
        foreach (var (p, s, pos, d) in roots)
        {
            var name = p.Properties?.Name ?? "(name unknown)";
            if (!string.IsNullOrEmpty(filter) && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (++n > max) { sb.AppendLine($"... (more; narrow with a radius or filter)"); break; }
            var owner = p.Properties != null ? NameOf(p.Properties.OwnerID) : "?";
            var occ = sits[s].TryGetValue(p.LocalID, out var l) ? $"  OCCUPIED by {string.Join(", ", l)}" : "";
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,6:F1}m  {1}  {2}  owner={3}  at {4}{5}{6}", d, p.ID, name, owner, Fmt(pos), occ, RegionTag(s)));
        }
        if (n == 0) sb.AppendLine("(no objects matched)");
        return sb.ToString();
    }

    static string AvatarList()
    {
        var sb = new StringBuilder();
        var cur = client?.Network?.CurrentSim;
        var list = TrackedAvatars();
        var seen = new HashSet<UUID>();
        foreach (var (id, a, sim, p, d) in list)
        {
            if (!seen.Add(id)) continue;
            var name = a?.Name ?? NameOf(id);
            if (a != null && !string.IsNullOrEmpty(a.Name)) Remember(a.Name, id);
            var seat = a != null && a.ParentID != 0 ? (sim == cur ? $"  seated on {SeatName(a.ParentID)}" : "  (seated)") : "";
            var head = a != null ? "  " + FmtAvatarHeading(a.Rotation) : "";
            var tag = sim != cur ? RegionTag(sim) : "";
            var coarseMark = a == null ? "  (coarse)" : "";
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,6:F1}m  {1}  {2}  at {3}{4}{5}{6}{7}", d, id, name, Fmt(p), tag, seat, head, coarseMark));
        }
        var coarse = CoarseOnlyLines();
        if (list.Count == 0) sb.AppendLine(NoAvatarsLine(CoarseReceived, coarse.Length > 0));
        return sb.ToString() + coarse;
    }

    static string SeatName(uint localId)
    {
        var sim = Sim;
        if (sim.ObjectsPrimitives.TryGetValue(localId, out var p))
        {
            var root = p;
            if (p.ParentID != 0 && sim.ObjectsPrimitives.TryGetValue(p.ParentID, out var r)) root = r;
            return $"{root.Properties?.Name ?? "object"} {root.ID}";
        }
        return $"localid {localId}";
    }

    static async Task<UUID> ResolveAvatar(string who)
    {
        who = who.Trim().Trim('"');
        if (UUID.TryParse(who, out var id)) return id;
        var norm = who.Contains('.') && !who.Contains(' ') ? who.Replace('.', ' ') : who;
        if (!norm.Contains(' ')) norm += " Resident";
        lock (nameToId) if (nameToId.TryGetValue(norm, out var c)) return c;
        try
        {
            var av = Sim.ObjectsAvatars.Values.FirstOrDefault(a => string.Equals(a.Name, norm, StringComparison.OrdinalIgnoreCase));
            if (av != null) { Remember(av.Name, av.ID); return av.ID; }
        }
        catch { }
        var tcs = new TaskCompletionSource<UUID>(TaskCreationOptions.RunContinuationsAsynchronously);
        UUID q = UUID.Zero;
        void H(object s, DirPeopleReplyEventArgs e)
        {
            if (e.QueryID != q) return;
            foreach (var m in e.MatchedPeople)
            {
                var full = $"{m.FirstName} {m.LastName}";
                if (string.Equals(full, norm, StringComparison.OrdinalIgnoreCase)) { Remember(full, m.AgentID); tcs.TrySetResult(m.AgentID); return; }
            }
        }
        client.Directory.DirPeopleReply += H;
        try
        {
            q = client.Directory.StartPeopleSearch(norm, 0);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(Jitter.Of(8000)));
            return done == tcs.Task ? tcs.Task.Result : UUID.Zero;
        }
        finally { client.Directory.DirPeopleReply -= H; }
    }

    // split "im" arguments into (target, text)
    static (string target, string text) SplitTarget(string rest)
    {
        rest = rest.Trim();
        if (rest.StartsWith('"'))
        {
            var end = rest.IndexOf('"', 1);
            if (end > 0) return (rest[1..end], rest[(end + 1)..].Trim());
        }
        var toks = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (toks.Length == 0) return ("", "");
        if (UUID.TryParse(toks[0], out _) || toks[0].Contains('.')) return (toks[0], rest[toks[0].Length..].Trim());
        if (toks.Length >= 3) return ($"{toks[0]} {toks[1]}", toks[2]);
        return (toks[0], toks.Length > 1 ? toks[1] : "");
    }

    const string Help = @"commands (one per line):
  help | status | where
  say [--re <msg id[,id..]>] [--force] <text> | shout ... | whisper ... | chan <n> <text>
  say --re <msg id[,id..]> <text>   claim-and-send for nearby chat (msg_id from the webhook / chatlog); refused if any id was already answered
  fastchat [status | test [--im|--voice] [--from First_Last] <line>]   fast API replies (routes/_fast-chat.json); test = dry run, nothing sent
  chatlog [name] [n=20]   READ-ONLY nearby chat + message ids / answered state (never says)
  chatguard [selftest]   nearby-chat duplicate / claim-and-send guard (ChatGuard.cs)
  im [--headsup|--force] <First Last|username|uuid|""Name""> <text>   per-recipient guard: 'skipped: ...' if I IMed them < 5 s ago or already answered their latest IM (David: only the 5 s window); --headsup = ONE short 'please wait' note per their latest IM (still 5 s window); --force = manual/David-directed only
  im --re <msg id[,id..]> <to> <text>   claim-and-send: answers exactly those incoming messages (msg_id from the webhook / imlog); refused if any was already answered (names the answer + the open ids)
  imlog <name> [n=20] | im history <name> [n]   READ-ONLY IM history with that avatar + message ids / answered state (never sends)
  imguard [check <name>|selftest]   duplicate-IM guard status / dry run / offline test (ImGuard.cs)
  nearby [radius=20]          avatars + objects (uuid, distance, facing, owner, occupancy)
  avatars                    avatars in view with facing heading (ObjectUpdate rotation)
  front <avatar> [m=1.5]     walk a tight ~1 m arc to m metres in front of them, then face them
  avatars | objects [radius=20] [name filter] | find <name filter> (64 m)
  objinfo <uuid>
  sit <object uuid> | stand     (sit guard re-checks pose/hover ~6 s after each sit)
  height | diag               sit-height diagnostics: sim size, hover, animations, seat offset
  hover [get] | hover set <m> | hover repin   hover height (AgentPreferences); set also pins it in hover.txt
  rebake | anim [list|stop <uuid>|start <uuid>] | sitguard [on|off]
  worn [scripts]              attachments incl. HUDs: item id, scripted, animations each plays (scripts = list contents)
  worn all                    READ-ONLY: body parts + clothing (wearables/COF), attachments + HUDs (points, COF links), My Outfits (Outfit.cs)
  detach <item> | attach <item> [point]   reversible; logged; detach also removes COF link(s) (seat-off/AO-restore keep COF); attach-block.txt items off while seated, re-worn on stand
  attach move <item|obj|name> <dx> <dy> <dz> [hudok] [force]   nudge worn attachment root by metres in attachment-local frame (±0.1 m/axis; HUD needs hudok; all-RIGGED mesh refused unless force: rigged mesh follows the skeleton, a move is invisible); logged with undo
  attach pos <item|obj|name>   print worn attachment root local position + rotation, rigged-mesh prim count, owner modify perms (quote names with spaces)
  walk_path x,y,z;x,y,z;... | goto_avatar <name> | sit_near <avatar> | sit_lap <avatar> | walk_status | walk_stop   walking navigation (never teleports; add --fly to allow the stuck fly hop once)
  nav [status|doors|places|reload|selftest] | nav door <name> [touch] | nav plan|to <x,y|place|door|avatar>[;...]   grid planner (routes/_nav-*.json)
  nofly [on|off]   walking never flies (default on)
  map [radius] [x y] | terrain <x> <y>   planning data: objects with size/rotation, ground height
  route list | route show <name> | route status | route steer [smooth|legacy]   named routes (textclient/routes/*.json) + places of this region's path graph
  route walk <name> [reverse] [allow_zendo] [allow_outside]   follow a route (joins at the nearest point; carrot steering 2.5 m ahead)
  wander start|stop|pause|hold|resume|status|seats|selftest|resumetest   Naberrie: deerpark<->landing; Peronaut home: front/patio/living loop + upper seats (Wander.cs); resumes after restart/reboot unless stale after a deliberate stop
  roam on|off|status [radius_m]  non-home roaming: walkable spots within radius_m (default 40) of the start, including adjacent connected same-estate or Linden regions; pauses for nearby chat (never IMs); stops on teleport, sit, leash/follow, come here, or logout
  quiet status | quiet selftest | quiet override <min 1-30>|off   session detector (>= 3 seated in zendo / Deer Park -> quiet: no greetings, keep 15 m away, nearby say refused) (Quiet.cs)
  goto_place <place> [nosit] [allow_zendo] [allow_outside]    shortest way over the path graph (Naberrie places, or Peronaut home: home/living/front/chairs/patio-*/desk/bed/...); poolrock ends with sit_home
  route record <avatar> <name> | route record stop | route stop   record an avatar's walk as a route / stop walking+recording
     (bounds: The Buddha Center parcel in Naberrie, never the zendo unless allowed; stuck -> max 1 m sidestep, no flying, stop+log; avatars on the path -> pause 10 s, 1 m sidestep, else wait/stop)
  overhead [tag] | snapshot [tag]   map-tile overhead picture (position, avatars, seats, path, route) -> /workspace/secondlife/images/overhead-<time>[-tag].png
  mute <uuid|name> | unmute <uuid|name> | mutelist   server mute list; muted avatars' chat/IM/offers are dropped locally
  animwatch on|off|<minutes> | posekeeper on|off   log own animation start/stop with source; re-assert seat pose
  moveto <x> <y> <z>  (goto is an alias)  | walk <meters> | turn <degrees> | face <x y z | avatar name> | stop
  teleport [force] <region name> <x> <y> <z> | home [force]  (refused outside Naberrie while the robe is worn)
  follow <First Last> [m] | follow off | follow dist [m] | follow status|selftest   keep ~1.5 m behind (default, 'follow dist' persists; [m] = this follow only); stops at ~1.9 m, resumes > 2.5 m, backs off if he stands still and she is < 1 m; routes around furniture on a nav grid; stalled at a door -> door sequence
  autofollow on|off|status|selftest   follow David automatically when he is within 20 m in the same region (default on, persisted); 'follow off' snoozes it 10 min
  door [name filter|uuid]     touch the nearest door/gate/entrance prim (incl. house links) within 10 m; reports what moved
  door try [filter|uuid]      full door sequence: touch, walk into, dialog Open / locked check, back up 1.5 m + re-approach +-0.5 m; every attempt logged [door] | door selftest
  accept | decline            pending teleport offer (allow-list only)
  tp_offer [--confirm] <name|username|uuid|""First Last""> [message]   (alias: offer_teleport) send a teleport offer so they can come to me; default allow-list is David Nightingale only, anyone else needs --confirm; default message 'Join me here!'; skipped if the same person was offered in the last 10 s; never a teleport request
  dialog <button label>       answer the last script dialog (e.g. AVsitter pose menu)
  kiss [name] [lips|cheek]    kiss David (default) via his worn Real Kisser: face + touch its lips prim, ~instant | kiss status
  touch <object uuid>         touch an object (seat/HUD) so it opens its own menu (NOT the AO HUD: a touch toggles it off)
  pose [change|couples|path A>B>C|selftest]   solo random by default (never auto-couples); 'pose couples' only if David asks; 'pose path' restores an exact menu path
  exp [list|status|refresh|selftest] | exp info|allow|block|forget <id>   Experience Tools: auto-grant land/allowlist (AVsitter); TEMP props in worn; Debit never granted
  watchdog [selftest]         freeze / heartbeat (60 s) / stale-connection (45 s) watchdog -> clean logout + exit 75 -> supervisor relogin
  offlineim [status|selftest] stored (offline) IMs: fetched at every login, logged [offline, sent ...], sent to the webhook; no auto-actions
  ao [status|selftest]        AO guard: no walking unless the AO override stand/walk is playing (restore = detach+re-attach HUD)
  autolure on|off             auto-accept offers from allow-listed avatars (now: {0})
  profile get | profile set <text>   read / set ONLY the profile About text (read-back verified)
  profile image <file.j2c>           set profile picture via the free UploadAgentProfileImage cap (no paid fallback)
  profile image clear                remove the profile picture (AgentProfile PUT sl_image_id = null UUID)
  profile image-id <uuid>            set profile picture to an existing texture asset (PUT sl_image_id only, read-back)
  profile fl-set <text>              set ONLY the First Life text (PUT fl_about_text; literal \n = line break; backup + read-back)
  profile fl-image-id <uuid>         set the First Life picture to an existing texture asset (PUT fl_image_id only, backup + read-back)
  upload quote <file.j2c> [probe]    price for this texture (ViewerBenefits 2K tier), Textures folder, balance; probe = stage 1 only, no charge
  upload texture <maxL$> <file.j2c> <name>   ONE paid texture upload (NewFileAgentInventory), max L$50, one-shot marker
  displayname get | displayname set <name>
  group list | group info <group uuid>   current groups / group profile (name, open enrollment, fee, members)
  group activate <none|group name|uuid>   set the active group (tag); saved to routes/_active-group.json and re-applied at each login
  group join <group uuid|parcel>  joins ONLY if open enrollment and fee L$0 (profile checked first); hides it from my profile; never changes my active group
  group invites [all|selftest] pending group invitations (group, inviter, role, fee, session); kept across restarts, urgent webhook; auto-accept ONLY 'Sunrise Suites' at L$0 from shadowknight.falconer/andyandroid (then sethome if in Peronaut)
  group accept <n|group name> [confirm] [force] | group decline <n|group name>   accept only David/Sophie/the Peronaut rental group; others need 'confirm' (David's OK); fee > L$0 or unknown needs 'force'
  pick list | pick info <pick id> | pick delete <pick id>   own profile picks
  pick lookup <region> <x> <y> <z>   dry run: parcel id, parcel name, snapshot id a pick there would use
  pick create <region> <x> <y> <z> | <name> | <description>   new pick (literal \n = line break), read back
  balance | prices | caps            read-only: L$ balance, upload prices, which caps exist (no URLs)
  webhook_test | webhook status      probe the chat webhook (HTTP status) / show config (never the key)
  webhook cap [<n>|selftest] | webhook reset-cap   daily POST cap (default 600, GT_WEBHOOK_DAILY_CAP); urgent kinds + David's IMs/chat are exempt
  webhook debounce [<quiet s> [<max s> [<detect s>]]] | webhook debounce detect <s> | webhook debounce selftest   per-conversation debounce: single line after 4 s detect window; burst (2nd line inside it) after 20 s quiet, cap 60 s; urgent = immediate
  webhook retry selftest   bounded POST retry (400/408/429/5xx) with backoff; same body/msg_ids (Webhook.cs)
  restart status | restart test [fast] | restart cancel   region-restart evacuation: state / simulate a warning / abort
                              (warning -> stand, go home [fallbacks, else logout], poll every 60 s, return >= 3 min after the restart, re-sit; 45 min limit)
  sit_home                    Naberrie seat rule: her pillow 10d8a656 if both rock pillows are free, else a quiet free seat in The Buddha Center parcel (not the zendo), else stand
  offers [all|selftest] | offers accept <n> [confirm] | offers decline <n>   pending inventory offers + friendship requests (never auto-accepted; non-allow-listed sender needs 'confirm' = David's OK)
  friend list | friend accept|decline <name> [confirm] | friend add <name> [confirm]   friendships (allow-list: David Nightingale, Sophie-Jeanne)
  lookat [status|mode head|private|audit on|off|selftest]   head-turn LookAt policy (LookAt.cs): head = short Respond turns at avatars she deliberately looks at, nothing else
  instant [status|test <text>]   instant replies to a few clear requests from David (routes/_instant-replies.json, read fresh): act, reply, claim like say --re
  friendwatch [status|selftest|simulate]   David Nightingale online -> urgent 'david_login' webhook ~10 s later (10 min debounce); simulate = 'david_login_test'
  payprice <object uuid> | pay object <uuid> <L$> confirm | pay selftest   quick-pay buttons (read-only) / pay an object (needs confirm = David's OK; never over the balance)
  remind add <text> | remind list | remind done <n>   in-world reminders for David (/workspace/secondlife/inworld-reminders.md; pending ones ride on david_login)
  landmark create <name> | landmark list | landmark raw <name> | landmark tp <name|item uuid> [pos] [force]   landmarks (pos = teleport to the exact stored position instead of the landmark request; raw = stored asset text)
  sethome                     set home to the current spot; prints the server's reply (e.g. refused off your own/group land)
  parcel [x y]                teleport routing, landing point, owner/group and whether Galatay may ignore the landing point
  collar scripts              can my collar's scripts run on this parcel? (the collar Stealth steps skip when not)
  parcel_info [x y]            current parcel (or at x,y): name, owner, area, scripts/build/fly/push/damage/voice/access, music/media URL presence
  worn links <attachment|ao>  every prim of a worn attachment/HUD: link no., local id, name, description, faces, touch flag
  material set <prim local id> <faces 0,2|all> <pbr material uuid|none> | material get <local id>   PBR material on faces of one prim of her own worn attachment (ModifyMaterialParams; logs undo)
  glow set <prim local id> <faces 0,2|all> <0..1> | glow get <local id>   legacy glow on faces of one prim of her own worn attachment (TextureEntry update; logs before)
  fullbright set <prim local id> <faces 0,2|all> <on|off> | fullbright get <local id>   fullbright on faces of one prim of her own worn attachment (logs before)
  color set <prim local id> <faces 0,2|all> <r> <g> <b> | color get <local id>   tint (0..255, alpha kept) on faces of one prim of her own worn attachment (logs before)
  texture set <prim local id> <faces 0,2|all> <texture uuid> | texture get <local id>   texture id on faces of one prim of her own worn attachment (logs before)
  touch-attachment <attachment|ao> <link no.|prim name|local:<id>> [face] [st=u,v]   press one HUD button / prim face (quote names with spaces)
  shape get [filter] | shape set [@""<name>""] <slider|param id> <0-100>   worn shape sliders; set only on the Petite shape or a copy in routes/_editable-shapes.txt (backup in shape-backups/, upload + rebake)
  shape wear <shape item uuid>   wear a shape (body part replace)
  wear bodypart <item uuid>   wear a skin/shape/eyes/hair base, replacing the same type (old COF link removed)
  inv copy <item uuid> <new name>   copy a wearable next to the original; a copied shape becomes editable by 'shape set'
  scene export [radius]       READ-ONLY: prims (shapes, sculpt/mesh ids, faces) within radius + my attachments + my bakes -> /workspace/secondlife/vision/export-*/ (SceneExport.cs)
  alone                      who is on OUR parcel (the sexual-pose check) and each avatar of the region on / off it; entry / leave events are logged as [parcel] PARCEL ENTER / LEAVE (ParcelWatch.cs)
  crowd [radius]             READ-ONLY: per nearby avatar, attachments received vs the sim's list (complete/partial/bare), map-only avatars, interest mode (Crowd.cs)
  far [metres]               show / set the draw distance the sim streams within (AgentUpdate Far; default 128)
  throttle [task <kbps>]      show / set the UDP object-update throttle (AgentThrottle; max 1338 kbps task)
  interest [status|360|default]   SL interest list mode per region (360 = stream everything around her, not just the camera frustum)
  look [self [front|back|left|right|<deg>|all]|around|at <name>] [fast] [far] [env]  READ-ONLY (far: +96 m backdrop; env: include the shared parcel/region environment in the export, for Photographer HD renders; quick looks stay noenv): scene export + mesh + CPU render on the box -> image path(s) (Look.cs, vision/look.py)
  photo hd [self|view|<name>] [landscape|portrait]  READ-ONLY: 4K still for David (3840x2160 / 2160x3840, Cycles+denoise, ~3-5 min CPU) -> PNG+JPG in /workspace/secondlife/photos, paths logged as [look]
  texture save <uuid>         download a texture and save it as PNG under /workspace/secondlife/textures/
  faces <object name|uuid> [face=<n>] [r=<m>]   faces of a nearby object/linkset with texture UUIDs; saves the non-blank ones as PNG
  vendor look <name filter> [radius]   nearby objects matching name/hover text (default 20 m): face PNGs + index.json in textures/scan-*/
  inv find <text>[|text2]     READ-ONLY recursive inventory search (path, type, item id, desc, last attach point) (max 30 s per call; PARTIAL results resume on the next call)
  inv ls <folder uuid>        READ-ONLY direct contents of one folder
  inv mkdir <parent uuid> <name> | inv move <item|folder uuid> <dest folder uuid> | inv move undo   organize (InvMove.cs; logged, reversible; not Trash/COF/My Outfits)
  inv read <notecard item>    READ-ONLY print the text of one of her notecards
  undress                     take off clothing attachments + clothing/alpha layers where she stands (not seated), then the undress extras (routes/_topless-extras.txt: nipple rings, The V + HUD); dressing = outfit wear
  thev [status] | thev pubes <shaved | black|brown|blond|ginger [trimmed|strip|bush]> | thev pierce none|ball|bars|hoop   The V pubic hair + piercing via its Play HUD (TheV.cs, routes/the-v-hud.md)
  wear add|remove <item> [pt] ADD an object/clothing layer (never replace) + COF link / take it off + remove only its COF link(s); body parts refused
  rez <item> | take <object>  rez her own Object item 1.5 m in front of her / take her own object back into Objects
  offer allow <object name> [min] | offer status | offer off   accept task-inventory offers ONLY from her own object with that name (default 5 min, one offer)
  outfit plan|create <name> [extra ids]   dry run / create an Outfit folder under My Outfits with links to the original items (COF minus LSL Bridge)
  outfit rename <old> <new>      rename a My Outfits folder (reversible; Spicy Bikini also matches folder named Spicy)
  outfit wear <name> [replace|add]   wear an Outfit folder without stacking (hair/head/body replace, never two hairs; AO untouched) + clothing color HUDs randomized
  outfit huds <name>             attach each clothing HUD of that outfit, random color/pattern (never the last one), verify, detach
  outfit hudmap                  READ-ONLY: routes/_clothing-huds.json — each clothing HUD, what it can pick, its last pick
  outfit coffix                  add COF links for worn items that have none (so relog keeps the look)
  outfit link-remove <outfit> <name part> | outfit link-add <outfit> <item uuid>   edit an outfit definition (removed link -> Trash)
  outfit trash <name|folder uuid>[, …] [force] | defaults   move outfit folder(s) to Trash (exact names or folder uuids, comma separated; Bikini + run/daily-outfits.txt refused without force) | outfit untrash <name>
  outfit zone status|selftest    Peronaut beach/house outfit swap status
  outfit daily status            last once-per-PT-day random outfit pick
  outfit check                   READ-ONLY: WARNING for COF object links whose items are not attached (stale links re-attach on relog)
  bikini on|off                  on: wear Bikini outfit, attach Spicy Bikini HUD, random [TEXTURE] (D/W/T color or pattern), detach HUD; off: bikini off, strapless+jeans on. Auto on Peronaut beach zone; restore remembered outfit upstairs.
  invitem <item uuid>         check that an inventory item exists (FetchItem; never attaches)
  voice on|off|status|tail [n] | voice wake off|name|all|test|selftest   LISTEN-ONLY SL voice + webhook wake (default wake=name: only when a line mentions me); transcript /workspace/secondlife/voice/transcript-<date>.md; mic never sent; off after every login (Voice.cs)
  maturity                    READ-ONLY: account maturity ceiling + preferred (General/Moderate/Adult) as the grid reports them, and the current region rating
  maturity set <general|moderate|adult> --david-ok   CHANGES the account maturity preference (UpdateAgentInformation, then read back; one try, no retry). Needs DAVID'S OK (the flag); operator socket only, refused from any automated path; the grid may refuse (age verification)
  gesture list | show <g> | play [--sound] [--chat] <g> | stop   her gestures (by default only animation + wait steps; sound / chat steps only with --sound / --chat or GT_GESTURE_SOUND / GT_GESTURE_CHAT=on) (* = active, [trigger]); play one by name or trigger (/wave): animation, sound, chat and wait steps like a viewer (Gestures.cs); an active gesture's trigger word in her own say plays it
  login [outfit <name>]      log in (start last). no outfit = what was worn at logout (an android outfit is never swapped). outfit = wear that exact My Outfits folder (only when David names one), skip the daily pick (also run/login-outfit.txt); daily stays pending
  logout                      log out cleanly and exit";

    static async Task<string> Exec(string line)
    {
        if (line.Length == 0) return "";
        var sp = line.IndexOf(' ');
        var cmd = (sp < 0 ? line : line[..sp]).ToLowerInvariant();
        var rest = sp < 0 ? "" : line[(sp + 1)..].Trim();
        var a = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (cmd != "status" && cmd != "where" && cmd != "help" && line != "anim list") Log("cmd", line);
        if (cmd == "login")
        {
            var outfit = UsualOutfit.ParseLoginOutfitArg(rest);
            if (outfit != null)
            {
                if (LoggedIn) return $"already logged in (use outfit wear '{outfit}' to change now)";
                WriteLoginOutfitRequest(outfit);
            }
            var lr = await LoginAsync(manual: true);   // cancels pending auto-relogins only once it holds loginGate (BUSY cancels nothing)
            if (ManualLoginRearm(lr, LoggedIn, DeliberateStopRequested(), embedded: !ExitOnLogout))   // LoginHealth.cs: a failed manual login must not leave nothing retrying
            {
                Log("disconnect", $"manual login failed ({lr.Trim()}): auto-relogin re-armed");
                ScheduleEmbeddedRelogin(false);
            }
            return lr;
        }
        if (cmd == "remind") return RemindCmd(a); // works logged out (FriendWatch.cs)
        if (!LoggedIn && cmd != "help" && cmd != "restart") return "not logged in" + (cmd is "status" or "where" ? "" : " (use login)");
        if (cmd is "say" or "shout" or "whisper" || (cmd == "chan" && a.Length > 0 && a[0] == "0")) { var qg = QuietChatGuard(); if (qg != null) { Log("quiet", $"manual {cmd} {qg}"); return qg; } }
        {   // Rlv.cs: restrictions from her worn RLV items (collar); MAYDAY always passes and clears them locally
            var rb = RlvGuard(cmd, rest) ?? LeashGuard(cmd, rest);   // Leash.cs: strict leash
            if (rb == null && cmd == "detach" && a.Length == 1 && UUID.TryParse(a[0], out var dl) && RlvLockedItems().Contains(dl)) rb = "refused (RLV @detach=n: this item is locked on)";
            if (rb != null) { RlvLog($"own command '{line}' {rb}"); return rb; }
            if (cmd is "say" or "shout" or "whisper" && IsSafeword(rest)) { RlvRelease("safeword"); LeashEnd("safeword MAYDAY"); var n = rlv.ClearAll(); RlvLog($"SAFEWORD said ('{rest}'): {n} local restriction(s) cleared"); RlvSaveState(); }
        }
        bool imRead = cmd == "im" && IsImHistoryCmd(a); // read-only, no rate guard (ImGuard.cs)
        if (cmd is "say" or "shout" or "whisper" or "chan" or "im" && !imRead) { var rg = RateGuard(); if (rg != null) return rg; WanderOwnChat(); }
        switch (cmd)
        {
            case "help": return string.Format(Help, autoLure ? "on" : "off");
            case "status":
            case "where":
            {
                var sim = client.Network.CurrentSim;
                using var proc = Process.GetCurrentProcess();
                return $"connected={client.Network.Connected} region={sim?.Name} pos={Fmt(client.Self.SimPosition)} " +
                       $"sitting_on={(client.Self.SittingOn == 0 ? "-" : SeatName(client.Self.SittingOn))} follow={(followId == UUID.Zero ? "-" : followName)}{(afEngaged ? "(auto)" : "")} autofollow={(AutoFollowOn ? (DateTime.Now < afSnoozeUntil ? "snoozed" : "on") : "off")} " +
                       $"autolure={(autoLure ? "on" : "off")} pending_lure={(pendingLure?.name ?? "-")} uptime={(DateTime.Now - started):hh\\:mm\\:ss} " +
                       $"rss_mb={proc.WorkingSet64 / 1048576} objects={sim?.ObjectsPrimitives.Count} avatars={sim?.ObjectsAvatars.Count} quiet={QuietFlag()} ao={AoFlag()}" +
                       (MultiSims ? $" neighbors={ViewSims().Count - 1}{(crossing.State != CrossingWatch.Phase.Idle ? $" crossing={crossing.State}" : "")}" : "");
            }
            case "say": case "shout": case "whisper":
            {
                // claim-and-send for nearby chat (ChatGuard.cs); mirrors 'im --re'
                bool force = false; var re = new List<long>();
                while (true)
                {
                    if (rest.StartsWith("--force ", StringComparison.OrdinalIgnoreCase)) { force = true; rest = rest[8..].TrimStart(); continue; }
                    if (rest.StartsWith("--re ", StringComparison.OrdinalIgnoreCase))
                    {
                        var rp = rest[5..].TrimStart().Split(' ', 2); rest = rp.Length > 1 ? rp[1].TrimStart() : "";
                        foreach (var x in rp[0].Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (long.TryParse(x, out var v)) re.Add(v);
                            else return $"usage: {cmd} --re <msg id[,msg id..]> <text>  ('{x}' is not a message id; see 'chatlog'); nothing said";
                        }
                        continue;
                    }
                    break;
                }
                if (rest.Length == 0) return re.Count > 0
                    ? $"usage: {cmd} --re <msg id[,msg id..]> <text>"
                    : $"usage: {cmd} [--re <msg ids>] [--force] <text>";
                var t = cmd == "say" ? ChatType.Normal : cmd == "shout" ? ChatType.Shout : ChatType.Whisper;
                string gNote = null;   // Gestures.cs: a trigger word of an active gesture plays it and is replaced (or dropped), like a viewer
                if (GestureChatTrigger(rest) is { } gt)
                {
                    gNote = gt.note;
                    if (gt.text.Trim().Length == 0) { Log("me-chat", $"({cmd}) {rest} -> {gNote}; nothing left to say"); return $"ok ({gNote}; the line was only the trigger, nothing said)"; }
                    rest = gt.text;
                }
                rest = ChatFixSelfName(rest);   // ChatAddress.cs: she is Galatea in chat, never the account name
                HeadTurnForSay();   // someone nearby talking with her: a short head turn to them (LookAt.cs)
                var (sent, skip) = ChatGuardedSay(t, rest, force, re);
                if (!sent) return skip;
                TypingStop("said in nearby chat");   // InstantReplies.cs
                NoteGreetedFromOwnNearbySay(rest); // login/chat-routine hi to David: wander must not greet him again
                NoteSpokeToNearby(t);              // anyone in chat range heard her: no wander greeting for 15 min
                Log("me-chat", $"({cmd}{(re.Count > 0 ? " --re " + string.Join(",", re) : "")}) {rest}{(gNote != null ? $" [{gNote}]" : "")}");
                return gNote != null ? $"ok ({gNote})" : "ok";
            }
            case "gesture": return await GestureCmd(a, rest);   // Gestures.cs
            case "body" when a.Length >= 1 && a[0] == "reattach": return await BodyReattachCmd();
            case "chan":
            {
                if (a.Length < 2 || !int.TryParse(a[0], out var ch)) return "usage: chan <n> <text>";
                var text = rest[a[0].Length..].Trim();
                client.Self.Chat(text, ch, ChatType.Normal);
                if (ch == 0) NoteSpokeToNearby(ChatType.Normal);
                Log("me-chat", $"(channel {ch}) {text}");
                return "ok";
            }
            case "im":
            {
                // read-only history: 'im history|log <name> [n]' (21:08 PT: this used to IM the name to 'History Resident')
                if (IsImHistoryCmd(a)) return await ImLog(a[1..]);
                bool force = false, headsup = false; var re = new List<long>();
                while (true)
                {
                    if (rest.StartsWith("--force ", StringComparison.OrdinalIgnoreCase)) { force = true; rest = rest[8..].TrimStart(); continue; }
                    if (rest.StartsWith("--headsup ", StringComparison.OrdinalIgnoreCase)) { headsup = true; rest = rest[10..].TrimStart(); continue; }
                    if (rest.StartsWith("--re ", StringComparison.OrdinalIgnoreCase))
                    {
                        var rp = rest[5..].TrimStart().Split(' ', 2); rest = rp.Length > 1 ? rp[1].TrimStart() : "";
                        foreach (var x in rp[0].Split(',', StringSplitOptions.RemoveEmptyEntries)) { if (long.TryParse(x, out var v)) re.Add(v); else return $"usage: im --re <msg id[,msg id..]> <name|uuid> <text>  ('{x}' is not a message id; see 'imlog <name>'); nothing sent"; }
                        continue;
                    }
                    break;
                }
                // recipient: quoted name / uuid / known contact decides how many words the name has (ImTarget.cs)
                var imsp = SplitImTarget(rest, ImNameKnown);
                var quoted = imsp.Quoted; var target = imsp.Target; var text = ChatFixSelfName(imsp.Text);
                if (target.Length == 0 || text.Length == 0) return "usage: im [--re <msg ids>] [--headsup|--force] <name|\"First Last\"|uuid> <text>";
                var bad = ImTargetCheck(target, quoted, ImNameKnown(target));
                if (bad != null) { Log("im-guard", bad); return bad; }
                var id = await ResolveAvatar(target);
                if (id == UUID.Zero && imsp.AltTarget != null && imsp.AltText.Length > 0)
                {
                    // 'First Last' did not resolve: the first word is a one-word username and the rest is the message
                    var bad1 = ImTargetCheck(imsp.AltTarget, false, ImNameKnown(imsp.AltTarget));
                    var id1 = bad1 == null ? await ResolveAvatar(imsp.AltTarget) : UUID.Zero;
                    if (id1 != UUID.Zero) { Log("im-guard", $"'{target}' not found; sending to username '{imsp.AltTarget}' with text '{imsp.AltText}'"); id = id1; target = imsp.AltTarget; text = ChatFixSelfName(imsp.AltText); }
                }
                if (id == UUID.Zero) return $"could not resolve avatar '{target}'{(imsp.AltTarget != null ? $" (nor '{imsp.AltTarget}')" : "")}; nothing sent. Quote the name (\"First Last\") or use the uuid.";
                // per-recipient duplicate guard (ImGuard.cs); also feeds the webhook dedupe hint (my_last_im_to_sender)
                var (sent, skip) = ImGuardedSend(id.ToString(), NameOf(id), id == DavidId, force, () => client.Self.InstantMessage(id, text), null, headsup, re, text);
                if (!sent) return skip;
                if (id == DavidId) TypingStop("IM sent to David");   // InstantReplies.cs
                Log("me-im", $"to {NameOf(id)} ({id}): {text}");
                NoteGreeted(id); // UUID: outgoing IM partner is not a stranger-greet candidate
                return $"sent to {NameOf(id)} ({id})";
            }
            case "nearby":
            {
                float r = 20; if (a.Length > 0 && !F(a[0], out r)) return "usage: nearby [radius]";
                return "AVATARS\n" + ParcelSummaryLine() + AvatarList() + $"OBJECTS within {r} m\n" + await Objects(r, "");
            }
            case "avatars": return ParcelSummaryLine() + AvatarList();
            case "alone": return AloneCmd();
            case "crowd": return CrowdCmd(a);
            case "throttle": return ThrottleCmd(a);
            case "far": return FarCmd(a);
            case "interest": return await InterestCmd(a);
            case "front": return await FrontCmd(rest);
            case "objects":
            {
                float r = 20; string filt = "";
                if (a.Length > 0 && F(a[0], out var rr)) { r = rr; filt = string.Join(' ', a.Skip(1)); } else filt = rest;
                return await Objects(r, filt);
            }
            case "find": return rest.Length == 0 ? "usage: find <name filter>" : await Objects(64, rest);
            case "objinfo":
            {
                if (!UUID.TryParse(rest, out var id)) return "usage: objinfo <uuid>";
                var sim = Sim;
                var p = sim.ObjectsPrimitives.Values.FirstOrDefault(x => x.ID == id);
                if (p == null) return "object not in view";
                await EnsureProperties(sim, new() { p });
                var pos = PositionHelper.GetPrimPosition(sim, p);
                var c = p.Textures?.DefaultTexture?.RGBA;
                var sit = Sitters(sim);
                return $"name={p.Properties?.Name} desc={p.Properties?.Description} owner={(p.Properties != null ? NameOf(p.Properties.OwnerID) : "?")} " +
                       $"pos={Fmt(pos)} dist={Vector3.Distance(pos, client.Self.SimPosition):F1}m localid={p.LocalID} parent={p.ParentID} " +
                       $"color0={(c.HasValue ? $"r{c.Value.R:F2} g{c.Value.G:F2} b{c.Value.B:F2} a{c.Value.A:F2}" : "?")} " +
                       $"occupied={(sit.TryGetValue(p.LocalID, out var l) ? string.Join(",", l) : "no")} " +
                       // 2026-09-26 11:30: what a click does (teleporters/doors): hover text, click action, touch/sit menu text, scripted
                       $"click={p.ClickAction} touchname='{p.Properties?.TouchName}' sitname='{p.Properties?.SitName}' " +
                       $"scripted={((p.Flags & PrimFlags.Scripted) != 0 ? "yes" : "no")} touch={((p.Flags & PrimFlags.Touch) != 0 ? "yes" : "no")} " +
                       $"text='{(p.Text ?? "").Replace("\n", " / ")}'";
            }
            case "sit":
            {
                if (!UUID.TryParse(rest, out var id)) return "usage: sit <object uuid>";
                MoverClaim(MoverKind.Sit, "sit " + id); client.Self.AutoPilotCancel();   // Movers.cs (a sit is never refused)
                await DetachSeatOffBeforeSit(); // AO off before sitting (attach-block.txt)
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void H(object s, AvatarSitResponseEventArgs e) => tcs.TrySetResult(true);
                client.Self.AvatarSitResponse += H;
                try
                {
                    client.Self.RequestSit(id, Vector3.Zero);
                    var got = await Task.WhenAny(tcs.Task, Task.Delay(Jitter.Of(6000))) == tcs.Task;
                    client.Self.Sit();
                    await UntilSeated(2500);   // ends the moment the sim has her seated (SimPace.cs)
                    var on = client.Self.SittingOn;
                    if (got) ScheduleSitGuard(id);
                    return got
                        ? (on != 0 ? $"seated (on {SeatName(on)})" : "sit response received and AgentSit sent; not confirmed yet (check 'status')")
                        : "no sit response from simulator within 6 s (object too far, no room, or not sittable); AgentSit sent anyway";
                }
                finally { client.Self.AvatarSitResponse -= H; }
            }
            case "height": case "diag": return await HeightDiag();
            case "hover": return await HoverCmd(a);
            case "rebake": { try { await client.Appearance.RequestSetAppearance(true); return "appearance update (server bake) requested"; } catch (Exception ex) { return "rebake failed: " + ex.GetBaseException().Message; } }
            case "anim" when a.Length >= 1 && a[0] is "info" or "check": return await AnimInfoCmd(a);   // AnimHeaders.cs (read-only)
            case "anim": return AnimCmd(a);
            case "mute": case "unmute": case "mutelist": return await MuteCmds(cmd, rest);
            case "regions": case "neighbors": return RegionsCmd(a);   // Neighbors.cs
            case "crossing": case "crossings": return CrossingCmd(a);   // Crossing.cs: fast hand-over switch + timelines
            case "walk_path": case "goto_avatar": case "sit_near": case "walk_status": case "walk_stop": case "map": case "terrain": case "walk_to":
                if (cmd is "walk_path" or "goto_avatar" or "sit_near" or "walk_to" && WanderBlocksManualWalk) return "wander is running: 'wander pause' (or 'wander stop') first";
                { string prep = cmd is "goto_avatar" or "sit_near" && NamesDavid(TakeFlyFlag(rest, out _)) ? await JoinDavidBeachPrep(cmd) : null;
                  var nr = await NavCmds(cmd, rest, a); return prep == null ? nr : prep + "\n" + nr; }
            case "sit_lap": return await SitLapCmd(rest);   // SitFixes.cs: sit on the avatar's seat + lap pose
            case "wander": return await WanderCmds(a);
            case "roam": return await RoamCmd(a);
            case "instant": return InstantCmdText(a);   // InstantReplies.cs
            case "fastchat": return await FastChatCmd(a);   // FastChat.cs
            case "quiet": return QuietCmds(a);
            case "pose": return await PoseCmd(a);
            case "exp": return await ExpCmd(a); // Experiences.cs
            case "voice": return await VoiceCmd(a); // listen-only SL voice + transcript (Voice.cs)
            case "watchdog": return a.Length > 0 && a[0] == "selftest" ? WatchdogSelfTest() : WatchdogStatus();
            case "ao": return a.Length > 0 && a[0] == "selftest" ? AoSelfTest() : AoStatus();
            case "imguard": return await ImGuardCmd(a);
            case "imlog": return await ImLog(a); // read-only IM history (ImGuard.cs)
            case "chatguard": return await ChatGuardCmd(a);
            case "chatlog": return await ChatLog(a); // read-only nearby chat + ids (ChatGuard.cs)
            case "offlineim": return a.Length > 0 && a[0] == "selftest" ? OfflineImSelfTest() : OfflineImStatus();
            case "route": case "routes": case "goto_place": case "overhead": case "snapshot": return await RouteCmds(cmd, rest, a);
            case "offers": return await OffersCmd(a);
            case "friend": case "friends": return await FriendCmd(a);
            case "friendwatch": return FriendWatchCmd(a);
            case "visitors": return VisitorsCmd(a);
            case "lookat": return LookAtCmd(a);
            case "payprice": return await PayPriceCmd(a);
            case "pay": return await PayCmd(a);
            case "stopanims": return await StopAnimsCmd();   // StopAnims.cs
            case "redress": return await RedressCmd();   // VAuto.cs
            case "rlv" when a.Length > 0 && a[0] == "layers": return await RlvLayersReport();
            case "rlv" when a.Length >= 2 && a[0] == "force":   // local test of an RLV force (same code path, logged)
            { var fc = rest[5..].Trim().Replace("_SP_", " "); var c = RlvParse("@" + fc + (fc.Contains('=') ? "" : "=force"))?.FirstOrDefault(); if (c == null || c.Param != "force") return "usage: rlv force <behaviour[:option]>";
              var r = await RlvForce(c.Behav, c.Option); RlvLog($"LOCAL TEST force {c.Behav}:{c.Option} -> {r}"); return r; }
            case "rlv": return RlvCmdText(a);   // Rlv.cs
            case "idlepose": return await IdlePoseCmd(a);   // IdlePose.cs
            case "collar" when a.Length == 1 && a[0] == "stealth": return await CollarStealthOn("command");   // CollarStealth.cs
            case "collar" when a.Length == 1 && a[0] == "scripts": return "collar: " + (await CollarScriptsCheck()).Summary;   // CollarScripts.cs
            case "invdump": return await InvDumpCmd(a);   // InvDump.cs
            case "veil" when a.Length >= 1 && a[0] == "create": return await LoginVeilCreateCmd(a);   // LoginVeilCreate.cs
            case "landmark": case "landmarks": case "lm": return await LandmarkCmd(a, rest);
            case "sethome": return await SetHomeCmd();
            case "autofollow": return AutoFollowCmd(a);
            case "door": case "doors": return await DoorTouch(rest);
            case "nav": return await NavCmd(a, rest);       // NavPlan.cs
            case "nofly": return NoFlyCmd(a);
            case "parcel": return await ParcelCmd(a);
            case "parcel_info": return await ParcelInfoCmd(a);
            case "scene" when a.Length > 0 && a[0] == "export": return await SceneExport(a);
            case "look": return await LookCmd(a);
            case "photo": return await PhotoCmd(a);
            case "texture" when a.Length > 0 && a[0] == "save": case "faces": case "vendor" when a.Length > 0 && a[0] == "look": return await TextureCmds(cmd, a, rest);
            case "hudrender": return await HudRenderCmd(rest);   // HudRender.cs — READ-ONLY picture of one worn HUD
            case "worn" when a.Length >= 2 && a[0] == "tex": { var it = UUID.TryParse(a[1], out var wid) ? wid : UUID.Zero; var sb2 = new System.Text.StringBuilder(); foreach (var kv in SnapshotTextures(new[] { it })) sb2.AppendLine($"local {kv.Key}: {kv.Value}"); return sb2.Length == 0 ? "not worn / no prims" : sb2.ToString().TrimEnd(); } // READ-ONLY: face texture UUIDs (default;f0;f1..) per prim of a worn item
            case "worn" when a.Length >= 2 && a[0] == "links": return await WornLinks(rest.Substring(rest.IndexOf("links") + 5).Trim().Trim('"'));
            case "touch-attachment": case "touchatt": return await TouchAttachment(rest);
            case "material": return await MaterialCmd(rest);
            case "glow": return await GlowCmd(rest);
            case "fullbright": return await FullbrightCmd(rest);
            case "color": case "colour": return await ColorCmd(rest);
            case "texture" when a.Length > 0 && (a[0] == "set" || a[0] == "get"): return await TextureCmd(rest);
            case "shape": return await ShapeCmd(a);
            case "maturity": return await MaturityCmd(a);
            case "worn": case "detach": case "attach": case "animwatch": case "posekeeper": return await AttachCmds(cmd, a, rest);
            case "inv" when a.Length >= 1 && a[0] == "trash": return await InvTrashCmd(rest.Substring(rest.IndexOf("trash", StringComparison.Ordinal) + 5));
            case "inv" when a.Length >= 2 && a[0] == "ls": return await WearOpsCmd("invls", a[1..]);
            case "wear" when a.Length >= 2 && a[0] == "bodypart": return await BodyPartWearCmd(a[1], null);
            case "inv" when a.Length >= 1 && a[0] == "copy": return await InvCopyCmd(rest.Substring(rest.IndexOf("copy", StringComparison.Ordinal) + 4));
            case "inv" when a.Length >= 1 && a[0] == "move": return await InvMoveCmd(a[1..]);
            case "inv" when a.Length >= 1 && a[0] == "mkdir": return await InvMkdirCmd(rest.Substring(rest.IndexOf("mkdir", StringComparison.Ordinal) + 5));
            case "inv" when a.Length == 2 && a[0] == "read":
            {   // 2026-09-27 (David's gift): READ-ONLY - print the text of one of her own notecards (never modifies anything)
                if (!UUID.TryParse(a[1], out var nid)) return "usage: inv read <notecard item uuid>";
                InventoryItem nit;
                try { using var t = new CancellationTokenSource(Jitter.Of(15000)); nit = await client.Inventory.FetchItemAsync(nid, client.Self.AgentID, t.Token); }
                catch (Exception ex) { return "fetch failed: " + ex.GetBaseException().Message; }
                if (nit == null) return "item not found";
                if (nit.AssetType != AssetType.Notecard) return $"'{nit.Name}' is a {nit.AssetType}, not a notecard";
                LibreMetaverse.Assets.Asset asset;
                try { using var t2 = new CancellationTokenSource(Jitter.Of(30000)); asset = await client.Assets.RequestInventoryAssetAsync(nit, true, UUID.Random(), t2.Token); }
                catch (Exception ex) { return "download failed: " + ex.GetBaseException().Message; }
                if (asset is not LibreMetaverse.Assets.AssetNotecard nc) return $"download returned {(asset == null ? "nothing" : asset.GetType().Name)}";
                try { nc.Decode(); } catch (Exception ex) { return "decode failed: " + ex.GetBaseException().Message; }
                var body = nc.BodyText ?? "";
                Log("inv", $"read notecard '{nit.Name}' {nid}: {body.Length} chars, {nc.EmbeddedItems?.Count ?? 0} embedded item(s)");
                string full = null;   // 2026-10-07: long notecards (The V FAQ, 11.9k chars) are saved whole; the reply stays capped
                if (body.Length > 6000) try { Directory.CreateDirectory("/workspace/secondlife/notecards"); full = $"/workspace/secondlife/notecards/{nid}.txt"; File.WriteAllText(full, body); } catch { full = null; }
                return $"notecard '{nit.Name}' ({body.Length} chars{(nc.EmbeddedItems?.Count > 0 ? ", embedded: " + string.Join(", ", nc.EmbeddedItems.Select(e => e.Name)) : "")}):\n" + (body.Length > 6000 ? body[..6000] + $"\n(... truncated{(full != null ? "; full text in " + full : "")})" : body);
            }
            case "undress": return await UndressCmd();
            case "thev": return await TheVCmd(rest);
            case "wear": case "rez": case "take": case "return": case "delete": case "offer": return await WearOpsCmd(cmd, a);
            case "inv": return a.Length >= 2 && a[0] == "find" ? await InvFind(rest.Substring(rest.IndexOf("find") + 4).Trim()) : "usage: inv find <text>[|text2...] | inv trash <exact name|uuid|folder uuid>[, ...] | inv mkdir <parent uuid> <name> | inv move <uuid> <dest folder uuid> | inv move undo";
            case "feet": return await feetSvc.FeetCmd(a);
            case "kiss": return KissCmd(rest);
            case "hands": return await HandsCmd(a);
            case "seatadjust": return await SeatAdjustCmd(a);
            case "outfit" when a.Length >= 1 && a[0] == "start": return OutfitJobStart(a[1..]);   // OutfitJob.cs: MCP outfit_wear, returns at once
            case "outfit" when a.Length >= 2 && a[0] == "wear" && OutfitWearBlockedByJob() is string ob: return ob;   // OutfitJob.cs: never two swaps
            case "outfit" when a.Length >= 2 && a[0] == "wear":
            {
                bool force = a.Any(x => x.Equals("force", StringComparison.OrdinalIgnoreCase)); a = a.Where(x => !x.Equals("force", StringComparison.OrdinalIgnoreCase)).ToArray();
                var pre = await ChangeInBedroomFirst("outfit " + string.Join(' ', a[1..]), force);
                return (pre == null ? "" : pre + "\n") + await OutfitCmd(a);
            }
            case "outfit": return await OutfitCmd(a);
            case "bikini" when a.Length >= 1 && (a[0] == "on" || a[0] == "off") && !a.Contains("force"):
            {
                var pre = await ChangeInBedroomFirst("bikini " + a[0], false);
                return (pre == null ? "" : pre + "\n") + await BikiniDispatch(a);
            }
            case "bikini" when a.Contains("force"): return await BikiniDispatch(a.Where(x => x != "force").ToArray());
            case "bikini": return await BikiniDispatch(a);

            case "sitguard":
                if (a.Length == 1 && (a[0] == "on" || a[0] == "off")) sitGuard = a[0] == "on";
                return $"sit guard {(sitGuard ? "on" : "off")}; last check: {lastHeightCheck}";
            case "stand":
                if (!rlvForcing.Value) RlvRelease("stand command");   // RlvPlace.cs: David asked her to stand
                rlvReleasing = true; _ = Task.Run(async () => { await SimPace.Settle(3000); rlvReleasing = false; });
                Interlocked.Increment(ref sitGen);
                bool standWasOnObject = client.Self.SittingOn != 0;
                StandFaceFirst();
                await UntilStood(800);
                try { Log("idlepose", "stand: " + await IdleExplicitStand("stand command")); } catch { }   // AO force sit off + 30 min no idle sit
                if (client.Self.SittingOn == 0) _ = Task.Run(() => StandCommandAfter(standWasOnObject));   // StandStepOff.cs: step off the seat, then repin the -4 cm stand hover
                if (client.Self.SittingOn == 0) { try { SeatLingerTick(); } catch { } _ = Task.Run(CleanupTempAttachesAfterStand); return (DateTime.Now - lastSitEnded).TotalSeconds < 5 ? $"standing; seat anims: {seatLingerLast}" : "standing"; }   // SeatLinger.cs + Experiences.cs temp props
                return "stand sent (still reported seated)";
            case "moveto": case "goto":
            {
                if (client.Self.SittingOn == 0 && !AoStateNow().active) { AoLog($"moveto REFUSED: {AoStateNow().why}"); return "refused: AO not active (" + AoStateNow().why + "); not walking"; }
                if (a.Length != 3 || !F(a[0], out var x) || !F(a[1], out var y) || !F(a[2], out var z)) return "usage: moveto <x> <y> <z>  (region-local)";
                { var mr = MoverClaim(MoverKind.Walk, $"moveto {x:F0},{y:F0},{z:F0}"); if (mr != null) return mr; }   // Movers.cs
                if (!SimGeo.InRegion(new Vector3(x, y, z)) && client.Self.SittingOn == 0)   // across a border: walk it with crossing-aware legs (Neighbors.cs)
                    return await NavCmds("walk_to", $"{x.ToString(CultureInfo.InvariantCulture)} {y.ToString(CultureInfo.InvariantCulture)} {z.ToString(CultureInfo.InvariantCulture)}", new[] { x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture), z.ToString(CultureInfo.InvariantCulture) });
                {   // NavPlan.cs: on a nav grid with the straight line blocked, walk the planned route (walls, doors) instead
                    var me0 = client.Self.SimPosition; var ng = NavGridFor(Sim.Name, me0, new Vector3(x, y, z));
                    if (ng != null && client.Self.SittingOn == 0 && !NavStraightClear(ng, me0, new Vector3(x, y, z)) && !WanderBlocksManualWalk)
                        return StartWalk($"moveto {x:F1},{y:F1} via nav grid '{ng.Name}'", async ct => await NavWalkTo(ng, new Vector2(x, y), 0.8f, ct) ? $"arrived at {V(client.Self.SimPosition)}" : $"stopped at {V(client.Self.SimPosition)}");
                }
                // not on a nav grid: do not fire-and-forget AutoPilot (a z mismatch used to leave her walking in place ~1 m short).
                // WalkPath uses horizontal arrival (~1.5 m / still 2 s) and cancels autopilot; z is not required to match.
                var dest = new Vector3(x, y, z);
                return StartWalk($"moveto {x:F1},{y:F1},{z:F1}", async ct => await WalkPath(new() { dest }, ct) ? $"arrived at {V(client.Self.SimPosition)}" : $"stopped at {V(client.Self.SimPosition)}");
            }
            case "walk":
            {
                if (a.Length < 1 || !F(a[0], out var m)) return "usage: walk <meters>";
                if (client.Self.SittingOn != 0 || !AoStateNow().active) { AoLog($"walk REFUSED: {AoStateNow().why}"); return "refused: AO not active or seated (" + AoStateNow().why + "); not walking"; }
                { var mr = MoverClaim(MoverKind.Walk, $"walk {m} m"); if (mr != null) return mr; }   // Movers.cs
                var d0 = Vector3.UnitX * client.Self.SimRotation; var dir = new Vector3(d0.X, d0.Y, 0f);
                if (dir.Length() < 0.01f) dir = Vector3.UnitX; dir = Vector3.Normalize(dir);
                var tgt = client.Self.SimPosition + dir * m;
                Utils.LongToUInts(Sim.Handle, out var rx, out var ry);
                client.Self.AutoPilot(tgt.X + (double)rx, tgt.Y + (double)ry, tgt.Z);
                return $"walking {m} m to {Fmt(tgt)}";
            }
            case "turn":
            {
                if (a.Length < 1 || !F(a[0], out var deg)) return "usage: turn <degrees>  (positive = left/counter-clockwise)";
                var d0 = Vector3.UnitX * client.Self.SimRotation; var dir = new Vector3(d0.X, d0.Y, 0f);
                if (dir.Length() < 0.01f) dir = Vector3.UnitX; dir = Vector3.Normalize(dir);
                var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, deg * MathF.PI / 180f);
                var nd = dir * rot;
                client.Self.Movement.TurnToward(client.Self.SimPosition + nd * 5f);
                return $"turned {deg} deg";
            }
            case "face":
            {
                Vector3 tgt;
                if (a.Length == 3 && F(a[0], out var x) && F(a[1], out var y) && F(a[2], out var z)) tgt = new Vector3(x, y, z);
                else
                {
                    var av = Avatars().FirstOrDefault(t => t.av.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                    if (av.av == null) return "usage: face <x y z | avatar name in view>";
                    tgt = av.pos;
                }
                client.Self.Movement.TurnToward(tgt);
                return $"facing {Fmt(tgt)}";
            }
            case "stop":
                if (WanderOn) StopWander("stop command");
                StopRoamIfOn("stop command");
                followId = UUID.Zero; client.Self.AutoPilotCancel();
                walkCts?.Cancel(); WalkStopNow("stop command");   // like walk_stop: stop must cancel a running walk_to too
                                                                    // (live 2026-12-10 11:50: a stalled walk survived `stop` at
                                                                    // 11:50:31 and only the next walk_to's mover claim ended it)
                return "stopped";
            case "teleport": case "tp":
            {
                bool tpForce = a.Length > 0 && a[0].Equals("force", StringComparison.OrdinalIgnoreCase); if (tpForce) a = a[1..];
                if (a.Length < 4 || !F(a[^3], out var x) || !F(a[^2], out var y) || !F(a[^1], out var z)) return "usage: teleport [force] <region name> <x> <y> <z>";
                var region = string.Join(' ', a[..^3]);
                {   // 2026-09-27 (David): the robe is worn only at the Buddha Center
                    bool robeOn = RobeMaybeWorn(out var robeHow);
                    var block = RobeTpBlock(region, robeOn, tpForce);
                    if (block != null) { Log("robe", $"WARNING teleport to {region} {x},{y},{z} {block} ({robeHow})"); return block; }
                    if (robeOn && tpForce && !region.Equals(HomeSeatRegion, StringComparison.OrdinalIgnoreCase)) Log("robe", $"WARNING forced teleport to {region} while the robe is worn ({robeHow})");
                }
                MoverClaim(MoverKind.Teleport, $"teleport to {region}");   // Movers.cs: stops follow, roam, walk, wander sit
                var dest = new Vector3(x, y, z);
                bool sameRegion = region.Equals(client.Network.CurrentSim?.Name, StringComparison.OrdinalIgnoreCase);
                var ok = await client.Self.TeleportAsync(region, dest);
                if (ok && sameRegion) await WalkRemainderIfLandingMissed(dest, "teleport");
                return ok ? $"teleported to {client.Network.CurrentSim?.Name} {Fmt(client.Self.SimPosition)}" : $"teleport failed: {client.Self.TeleportMessage}";
            }
            case "home":
            {
                {   // home is Firestorm Orientation (outside the Buddha Center): same robe rule as teleport
                    bool robeOn = RobeMaybeWorn(out var robeHow);
                    var block = RobeTpBlock("home (Firestorm Orientation)", robeOn, rest.Equals("force", StringComparison.OrdinalIgnoreCase));
                    if (block != null) { Log("robe", $"WARNING go home {block} ({robeHow})"); return block; }
                }
                MoverClaim(MoverKind.Teleport, "go home");   // Movers.cs
                var ok = await client.Self.GoHomeAsync();
                return ok ? $"home: {client.Network.CurrentSim?.Name}" : $"go home failed: {client.Self.TeleportMessage}";
            }
            case "follow" when NamesDavid(rest): { var prep = await JoinDavidBeachPrep("follow"); var fr = FollowCmd(rest); return prep == null ? fr : prep + "\n" + fr; }
            case "follow": return FollowCmd(rest);   // Follow.cs
            case "leash": return LeashCmd(rest);     // Leash.cs
            case "cof" when a.Length >= 2 && a[0] == "unlink": return await CofUnlinkCmd(string.Join(' ', a.Skip(1)));   // CofUnlink.cs
            case "v" when a.Length >= 1 && a[0] == "pause": return VPauseCmd(a.Length > 1 ? a[1] : "");
            case "force" when a.Length >= 1 && a[0] == "rebake": return await ForceRebakeCmd();   // ForceRebake.cs
            case "att" when a.Length >= 2 && a[0] == "faces": { var q = rest[(rest.IndexOf("faces") + 5)..].Trim().Split('|'); return await AttFacesCmd(q[0].Trim(), q.Length > 1 ? q[1].Trim() : ""); }
            case "outfits" when a.Length >= 1 && a[0] == "collar": return await OutfitsCollarCmd(a.Length > 1 && a[1] == "check");   // OutfitCollarLinks.cs
            case "maitreya" when a.Length >= 2 && a[0] == "show" && a[1] == "all": return await MaitreyaShowAllCmd();   // MaitreyaShowAll.cs
            case "cof" when a.Length >= 1 && a[0] == "purge": return await CofPurgeCmd(string.Join(' ', a.Skip(1)));   // CofPurge.cs
            case "tp_offer": case "offer_teleport": return await TpOfferCmd(rest);   // TpOffer.cs: outbound lure, David only unless confirm
            case "accept":
            {
                if (pendingLure is not { } pl) return "no pending teleport offer";
                bool robeAcc = RobeMaybeWorn(out var robeHowA);
                if (robeAcc) Log("robe", $"WARNING accepting teleport from {pl.name} while the VIOLETTE robe is worn ({robeHowA}); the robe should stay at the Buddha Center");
                NoteLureAccepted(pl.from); client.Self.TeleportLureRespond(pl.from, pl.session, true); pendingLure = null;
                return $"accepted teleport from {pl.name}" + (robeAcc ? " (WARNING: the robe is worn; the robe stays at the Buddha Center - change to 'Original' if she leaves it)" : "");
            }
            case "decline":
            {
                if (pendingLure is not { } pl) return "no pending teleport offer";
                client.Self.TeleportLureRespond(pl.from, pl.session, false); pendingLure = null;
                return $"declined teleport from {pl.name}";
            }
            case "touch":
            {   // touch an object (e.g. a HUD or seat to open its own menu); logged
                if (a.Length != 1 || !UUID.TryParse(a[0], out var tid)) return "usage: touch <object uuid>";
                var sim = Sim; var tp = sim.ObjectsPrimitives.Values.FirstOrDefault(x => x != null && x.ID == tid);
                if (tp == null) return "object not found in this region's object list";
                client.Self.Touch(tp.LocalID); Log("touch", $"touched {tid} (local {tp.LocalID})");
                return $"touched {tid}; any menu shows up as a [dialog] log line ('dialog <button>' answers it)";
            }
            case "dialog":
            {
                var d = lastDialog;
                if (d == null) return "no script dialog received";
                var idx = d.ButtonLabels.FindIndex(b => b.Trim().Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return $"no button '{rest}'; buttons: {string.Join(" | ", d.ButtonLabels)}";
                client.Self.ReplyToScriptDialog(d.Channel, idx, d.ButtonLabels[idx], d.ObjectID);
                return $"pressed '{d.ButtonLabels[idx]}' on '{d.ObjectName}'";
            }
            case "autolure":
                if (rest == "on") autoLure = true; else if (rest == "off") autoLure = false; else return "usage: autolure on|off";
                return "autolure " + rest;
            case "profile":
            {
                var sub = a.Length > 0 ? a[0].ToLowerInvariant() : "get";
                if (sub == "get") return JsonSerializer.Serialize(await GetProfileObj());
                if (sub == "image-id") return JsonSerializer.Serialize(await SetProfileImageIdObj(a.Length > 1 ? a[1] : ""));
                if (sub == "fl-image-id") return JsonSerializer.Serialize(await SetFirstLifeImageIdObj(a.Length > 1 ? a[1] : ""));
                if (sub == "fl-set")
                {
                    var text = rest.Length > 6 ? rest[6..].Trim() : "";
                    if (text.Length == 0) return "usage: profile fl-set <first life text>";
                    text = text.Replace("\\n", "\n");
                    return JsonSerializer.Serialize(await SetFirstLifeAboutObj(text));
                }
                if (sub == "image")
                {
                    var path = rest.Length > 5 ? rest[5..].Trim() : "";
                    if (path.Length == 0) return "usage: profile image <path to .j2c codestream> | profile image clear";
                    if (path.Equals("clear", StringComparison.OrdinalIgnoreCase) || path.Equals("none", StringComparison.OrdinalIgnoreCase))
                        return JsonSerializer.Serialize(await ClearProfileImageObj());
                    return JsonSerializer.Serialize(await SetProfileImageObj(path));
                }
                if (sub == "set")
                {
                    var text = rest.Length > 3 ? rest[3..].Trim() : "";
                    if (text.Length == 0) return "usage: profile set <about text>";
                    // socket is one line per command: allow literal \n (backslash-n) as a line break
                    text = text.Replace("\\n", "\n");
                    return JsonSerializer.Serialize(await SetAboutObj(text));
                }
                return "usage: profile get | profile set <about text> | profile fl-set <first life text> | profile fl-image-id <uuid>";
            }
            case "restart": case "sit_home": case "invitem": return await RestartCmds(cmd, a);
            case "group": case "groups": return await GroupCmds(a);
            case "pick": case "picks": return await PickCmds(rest, a);
            case "webhook_test": return await GalatayMcp.Webhook.Test();
            case "displayname":
            {
                var sub = a.Length > 0 ? a[0].ToLowerInvariant() : "get";
                if (sub == "get") return JsonSerializer.Serialize(await DisplayNameObj());
                if (sub == "set") { var n = rest.Length > 3 ? rest[3..].Trim() : ""; return n.Length == 0 ? "usage: displayname set <name>" : JsonSerializer.Serialize(await SetDisplayNameObj(n)); }
                return "usage: displayname get | displayname set <name>";
            }
            case "balance": { var b = await BalanceAsync(); return b.HasValue ? $"L$ {b.Value}" : "no balance reply"; }
            case "prices": return JsonSerializer.Serialize(await UploadPriceObj());
            case "caps": return JsonSerializer.Serialize(CapsObj());
            case "upload":
            {
                var sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                if (sub == "quote" && a.Length >= 2) return JsonSerializer.Serialize(await UploadQuoteObj(a[1], a.Length > 2 && a[2].Equals("probe", StringComparison.OrdinalIgnoreCase)));
                if (sub == "texture" && a.Length >= 4 && int.TryParse(a[1], out var maxL))
                {
                    var name = string.Join(' ', a.Skip(3));
                    return JsonSerializer.Serialize(await PaidTextureUploadObj(maxL, a[2], name));
                }
                return "usage: upload quote <file.j2c> [probe] | upload texture <maxL$> <file.j2c> <name>";
            }
            case "webhook":
                if (a.Length > 0 && a[0].Equals("test", StringComparison.OrdinalIgnoreCase)) return await GalatayMcp.Webhook.Test();
                if (a.Length > 0 && a[0].Equals("reset-cap", StringComparison.OrdinalIgnoreCase)) return GalatayMcp.Webhook.ResetCap();
                if (a.Length > 0 && a[0].Equals("cap", StringComparison.OrdinalIgnoreCase)) return GalatayMcp.Webhook.CapCmd(a[1..]);
                if (a.Length > 0 && a[0].Equals("lease", StringComparison.OrdinalIgnoreCase)) return GalatayMcp.Webhook.LeaseCmd(a[1..]);
                if (a.Length > 0 && a[0].Equals("retry", StringComparison.OrdinalIgnoreCase) && a.Length > 1 && a[1].Equals("selftest", StringComparison.OrdinalIgnoreCase)) return await GalatayMcp.Webhook.RetrySelfTest();
                if (a.Length > 0 && a[0].Equals("debounce", StringComparison.OrdinalIgnoreCase)) return a.Length > 1 && a[1] == "selftest" ? await GalatayMcp.Webhook.DebounceSelfTest() : GalatayMcp.Webhook.DebounceCmd(a[1..]);
                return GalatayMcp.Webhook.ConfigSummary();
            case "logout": case "quit": case "exit":
            {
                if (a.Length > 0 && a[0].Equals("quick", StringComparison.OrdinalIgnoreCase)) QuickRelogMark(QuickRelogPath, "logout quick");   // AdultRedress.cs: no re-dress on the way out
                // 2026-11-02: the collar Stealth outcome (confirmed, or NOT CONFIRMED) goes into the logout result
                var rep = logoutCollarReport = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(async () => { await Task.Delay(Jitter.Of(200)); await Shutdown("logout command"); rep.TrySetResult("collar step did not run (not logged in, not worn, or turned off)"); });
                var done = await Task.WhenAny(rep.Task, Task.Delay(Jitter.Of(15000 + LoginVeil.CollarStealthMaxMs + 3000)));
                return "logging out; " + (done == rep.Task ? rep.Task.Result : "collar step still running (no answer yet)");
            }
            default:
                return $"unknown command '{cmd}'. Try 'help'.";
        }
    }
}
