// RoamSocial.cs (2026-12-02, David after the Xaara retest):
//   * a hello, once, to someone who lingers near us within chat range while I roam (sooner for someone David talks with).
//     Never to crowds or passers-by, never twice to the same person, and never when nearby chat is quiet / rate capped /
//     silenced after a complaint (the Oct 18 fast-reply rules still hold);
//   * now and then a short remark in nearby chat about what I am looking at, only when someone is within 20 m, spaced out
//     (jittered gap, a few stops apart), never about the same thing or with the same words twice, and not in busy places or
//     after a complaint. The line is written by the fast-chat model when it is set up, else from varied templates.
// Both run from the stop pause (RoamLife.cs RoamPauseWithLooks): event-driven, no timers of their own.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const float RoamChatRangeM = 20f, RoamHelloNearM = 12f;
    internal const double RoamHelloLingerS = 60, RoamHelloKnownLingerS = 25;
    internal const int RoamHelloBusyMax = 4, RoamCommentBusyMax = 6, RoamCommentMinStops = 2;
    internal const double RoamCommentGapS = 300;

    internal readonly record struct RoamPerson(UUID Id, string Name, float DistM, DateTime NearSince, bool DavidKnows);

    /// <summary>Pure (tested): whom to say hello to now, or null with why. Someone within RoamHelloNearM who has stayed within chat
    /// range for RoamHelloLingerS (RoamHelloKnownLingerS when David talks with them), not David, not greeted before; nobody
    /// when more than RoamHelloBusyMax people (David aside) are within chat range.</summary>
    internal static (RoamPerson? who, string why) RoamPickHello(IReadOnlyList<RoamPerson> people, UUID david, DateTime now,
        ICollection<UUID> greeted, string quietWhy = null)
    {
        if (quietWhy != null) return (null, "quiet: " + quietWhy);
        var others = (people ?? Array.Empty<RoamPerson>()).Where(p => p.Id != david && p.DistM <= RoamChatRangeM).ToList();
        if (others.Count == 0) return (null, "nobody near");
        if (others.Count > RoamHelloBusyMax) return (null, $"busy ({others.Count} people in chat range): no greetings");
        foreach (var p in others.OrderByDescending(p => p.DavidKnows).ThenBy(p => p.DistM))
        {
            if (greeted != null && greeted.Contains(p.Id)) continue;
            if (p.DistM > RoamHelloNearM) continue;
            double linger = p.DavidKnows ? RoamHelloKnownLingerS : RoamHelloLingerS;
            if ((now - p.NearSince).TotalSeconds < linger) continue;   // a passer-by
            return (p, "ok");
        }
        return (null, "nobody lingering who is new");
    }

    static readonly string[] RoamHelloTemplates = { "Hi {name}!", "Hey {name} :)", "Hello {name}!", "Hi there, {name}!", "Hey {name}, nice to see you!" };
    /// <summary>Pure (tested): a hello line, not the same template as last time.</summary>
    internal static string RoamHelloLine(string name, Random r, ref int last)
    {
        int i; do i = r.Next(RoamHelloTemplates.Length); while (i == last && RoamHelloTemplates.Length > 1);
        last = i;
        return RoamHelloTemplates[i].Replace("{name}", string.IsNullOrWhiteSpace(name) ? "there" : name);
    }

    /// <summary>Pure (tested): may she make a roam remark now? Someone (not her) within 20 m, at most RoamCommentBusyMax people,
    /// not silenced, the jittered gap since the last remark passed, and at least RoamCommentMinStops stops since.</summary>
    internal static string RoamCommentBlock(int peopleIn20m, DateTime now, DateTime lastAt, double gapS, int stopsSince, string quietWhy)
    {
        if (quietWhy != null) return "quiet: " + quietWhy;
        if (peopleIn20m <= 0) return "nobody within 20 m";
        if (peopleIn20m > RoamCommentBusyMax) return $"busy ({peopleIn20m} people within 20 m)";
        if ((now - lastAt).TotalSeconds < gapS) return "too soon after the last remark";
        if (stopsSince < RoamCommentMinStops) return "too few stops since the last remark";
        return null;
    }

    /// <summary>Pure (tested): a readable object name: creator tags, 'Full Perm', 'Mesh', version numbers and leading 'z' sort
    /// prefixes dropped ("^Upcycled^ Full Perm Mesh Flowers (med. bunch)-Purple" -> "Flowers").</summary>
    internal static string RoamCleanPoiName(string name)
    {
        var n = name ?? "";
        n = Regex.Replace(n, @"[\[\(\{<~^*:].*?[\]\)\}>~^*:]", " ");
        n = Regex.Replace(n, @"\b(full ?perm|mesh|fp|copy|mod|trans|v\d+(\.\d+)*|\d+(\.\d+)*|boxed|rezz?er|bento|adult|pg|animated|lod)\b", " ", RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"^\s*z(?=[A-Z])", "");
        n = Regex.Replace(n, @"\s*[-|/_]\s*.*$", "");
        n = Regex.Replace(n, @"[^\p{L}\p{N}' ]", " ");
        n = Regex.Replace(n, @"\s+", " ").Trim();
        if (n.Length > 32) n = n[..32].TrimEnd();
        return n;
    }

    static readonly Dictionary<string, string[]> RoamCommentTemplates = new()
    {
        [RoamPoiSign] = new[] { "Ooh, a {n} sign. Reading it…", "This {n} sign is kind of neat.", "Huh, the {n} sign is interesting.", "Stopping to read the {n} sign for a sec." },
        [RoamPoiSeat] = new[] { "That {n} looks comfy.", "Tempted to sit on that {n} for a bit.", "Nice spot, this {n}." },
        [RoamPoiFeature] = new[] { "Love this {n}.", "Oh, look at the {n}!", "The {n} is lovely up close.", "Whoever made this {n} did a nice job.", "Never noticed this {n} before.",
                                   "This {n} is so pretty.", "Okay, the {n} is really cool.", "I could look at this {n} for a while." },
    };
    /// <summary>Pure (tested): a template remark about the object, never one of <paramref name="used"/> (normalized); null if none left.</summary>
    internal static string RoamCommentTemplate(string kind, string name, Random r, ICollection<string> used)
    {
        var n = RoamCleanPoiName(name);
        if (n.Length < 3) return null;
        if (!RoamCommentTemplates.TryGetValue(kind ?? "", out var pool)) pool = RoamCommentTemplates[RoamPoiFeature];
        var left = pool.Select(t => t.Replace("{n}", n)).Where(l => used == null || !used.Any(u => FastNearIdentical(u, l))).ToList();
        return left.Count == 0 ? null : left[r.Next(left.Count)];
    }

    // ---- live --------------------------------------------------------------------------------------
    static readonly Dictionary<UUID, DateTime> roamNearSince = new();
    static readonly HashSet<UUID> roamHelloed = new();
    static readonly HashSet<UUID> roamCommentedOn = new();
    static readonly List<string> roamCommentsSaid = new();
    static DateTime roamLastComment = DateTime.MinValue; static double roamCommentGap = Jitter.Of(RoamCommentGapS);
    static int roamStopsSinceComment = RoamCommentMinStops, roamHelloLast = -1, roamSocialBusy;

    static string RoamSocialQuiet()
    {
        try
        {
            if (QuietChatGuard() is string q) return q;
            if (File.Exists("/home/box/viewers/textclient/nearby-quiet.txt")) return "nearby-quiet is on";
            if (DateTimeOffset.Now < fastGuard.SilentUntil) return "silent after a complaint";
            if (RateGuard() is string rg) return rg;
        }
        catch { }
        return null;
    }

    // names David has talked with (or who talked to him) in nearby chat lately
    static HashSet<string> RoamDavidKnows()
    {
        var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var hist = FastHistSnapshot().Where(h => h.Scope == "nearby").TakeLast(60).ToList();
            foreach (var h in hist)
                if (h.Speaker != null && !h.Mine && !h.Speaker.StartsWith("David Nightingale") && h.Text.Contains("david", StringComparison.OrdinalIgnoreCase)) res.Add(h.Speaker);
            foreach (var p in ChatNearbyPeople(RoamChatRangeM))
                if (hist.Any(h => h.Speaker != null && h.Speaker.StartsWith("David Nightingale") && ChatAddressee(h.Text, new[] { (p.Display, p.Legacy) }, out _) == ChatAddressKind.Other)) res.Add(p.Legacy);
        }
        catch { }
        return res;
    }

    /// <summary>One social check from the stop pause: track who is near, maybe say hello once.</summary>
    static void RoamHelloTick()
    {
        try
        {
            var now = DateTime.Now;
            var people = ChatNearbyPeople(RoamChatRangeM + 5);
            lock (roamNearSince)
            {
                foreach (var id in roamNearSince.Keys.ToList()) if (!people.Any(p => p.Id == id && p.DistM <= RoamChatRangeM)) roamNearSince.Remove(id);
                foreach (var p in people) if (p.DistM <= RoamChatRangeM && !roamNearSince.ContainsKey(p.Id)) roamNearSince[p.Id] = now;
            }
            if (Volatile.Read(ref roamSocialBusy) == 1) return;
            var knows = RoamDavidKnows();
            List<RoamPerson> ps; lock (roamNearSince) ps = people.Where(p => roamNearSince.ContainsKey(p.Id))
                .Select(p => new RoamPerson(p.Id, p.Legacy, p.DistM, roamNearSince[p.Id], knows.Contains(p.Legacy))).ToList();
            HashSet<UUID> greetedNow;
            lock (roamHelloed) greetedNow = roamHelloed.ToHashSet();
            lock (wGreeted) foreach (var p in ps) if (SpokeRecently(wGreeted, p.Id, now, SpokeWindow) || GreetedRecently(wGreeted, p.Id, now, GreetRepeatHours)) greetedNow.Add(p.Id);
            foreach (var p in ps) if (IsMuted(p.Id)) greetedNow.Add(p.Id);
            var (who, _) = RoamPickHello(ps, DavidId, now, greetedNow, RoamSocialQuiet());
            if (who is not { } w) return;
            Interlocked.Exchange(ref roamSocialBusy, 1);
            lock (roamHelloed) roamHelloed.Add(w.Id);
            _ = Task.Run(async () =>
            {
                try
                {
                    var name = await GreetName(w.Id, w.Name);
                    if (RoamSocialQuiet() is string q) { RoamLog($"hello to {w.Name} skipped: {q}"); return; }
                    var line = RoamHelloLine(name, roamRnd, ref roamHelloLast);
                    HeadTurnTo(w.Id, "roam hello");
                    var (sent, skip) = ChatGuardedSay(ChatType.Normal, line, false, Array.Empty<long>());
                    if (!sent) { RoamLog($"hello to {w.Name} not sent: {skip}"); return; }
                    NoteGreeted(w.Id); NoteSpokeToNearby(ChatType.Normal);
                    Log("me-chat", line + " (roam hello)");
                    RoamLog($"said hello to {w.Name} ({w.DistM:F0} m, near for {(DateTime.Now - w.NearSince).TotalSeconds:F0} s{(w.DavidKnows ? ", David talks with them" : "")}): \"{line}\"");
                }
                catch (Exception ex) { RoamLog("hello error: " + ex.GetBaseException().Message); }
                finally { Interlocked.Exchange(ref roamSocialBusy, 0); }
            });
        }
        catch { }
    }

    static void RoamNoteStop() => Interlocked.Increment(ref roamStopsSinceComment);

    /// <summary>Maybe one remark about what she is looking at (from the stop's first look).</summary>
    static void RoamMaybeComment(RoamPoi target, string kind)
    {
        try
        {
            if (target.IsAvatar || target.Id == UUID.Zero) return;
            lock (roamCommentedOn) if (roamCommentedOn.Contains(target.Id)) return;
            int near = ChatNearbyPeople(RoamChatRangeM).Count;
            var block = RoamCommentBlock(near, DateTime.Now, roamLastComment, roamCommentGap, roamStopsSinceComment, RoamSocialQuiet());
            if (block != null) { RoamLog($"remark: none ({block})"); return; }
            if (roamRnd.NextDouble() < 0.4) { RoamLog("remark: not this time (variety)"); return; }
            if (Interlocked.Exchange(ref roamSocialBusy, 1) == 1) return;
            lock (roamCommentedOn) roamCommentedOn.Add(target.Id);
            _ = Task.Run(async () =>
            {
                try
                {
                    List<string> said; lock (roamCommentsSaid) said = roamCommentsSaid.ToList();
                    string line = await RoamCommentFromModel(target.Name, kind, said);
                    if (line != null && said.Any(u => FastNearIdentical(u, line))) line = null;
                    line ??= RoamCommentTemplate(kind, target.Name, roamRnd, said);
                    if (line == null) { RoamLog("remark: nothing new to say"); return; }
                    line = ChatFixSelfName(line);
                    if (RoamSocialQuiet() is string q) { RoamLog($"remark skipped: {q}"); return; }
                    var (sent, skip) = ChatGuardedSay(ChatType.Normal, line, false, Array.Empty<long>());
                    if (!sent) { RoamLog($"remark not sent: {skip}"); return; }
                    NoteSpokeToNearby(ChatType.Normal);
                    Log("me-chat", line + " (roam remark)");
                    lock (roamCommentsSaid) { roamCommentsSaid.Add(line); if (roamCommentsSaid.Count > 60) roamCommentsSaid.RemoveAt(0); }
                    roamLastComment = DateTime.Now; roamCommentGap = Jitter.Of(RoamCommentGapS); Interlocked.Exchange(ref roamStopsSinceComment, 0);
                    RoamLog($"remark about '{target.Name}': \"{line}\" (next not before {roamCommentGap / 60:F0} min and {RoamCommentMinStops} stops)");
                }
                catch (Exception ex) { RoamLog("remark error: " + ex.GetBaseException().Message); }
                finally { Interlocked.Exchange(ref roamSocialBusy, 0); }
            });
        }
        catch { }
    }

    /// <summary>Pure (tested): the request for a model-written remark (persona + identity rules + the object + what not to repeat).</summary>
    internal static string RoamCommentRequest(FastCfg cfg, string objectName, string kind, string region, IReadOnlyList<string> said)
    {
        var avoid = said == null || said.Count == 0 ? "(none yet)" : string.Join(" | ", said.TakeLast(12));
        var user = $"You are roaming around {region ?? "the region"} and stopped to look at '{objectName}' (a {kind}). Write ONE short, casual, natural remark " +
                   "for nearby chat about it (under 90 characters), as if thinking aloud to whoever is near. Make it specific and fresh, not generic. " +
                   "No questions to strangers, no names, no @mentions, at most one emoji. Never repeat or closely echo any of these earlier remarks: " + avoid +
                   ". Answer ONLY with JSON {\"reply\": \"<the remark, or empty if nothing natural comes to mind>\"}.";
        var body = new JsonObject
        {
            ["model"] = cfg.Model, ["max_tokens"] = cfg.MaxTokens, ["temperature"] = Math.Max(cfg.Temperature, 0.9), ["stream"] = false,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = cfg.Persona },
                new JsonObject { ["role"] = "system", ["content"] = FastIdentityRules },
                new JsonObject { ["role"] = "user", ["content"] = user },
            },
        };
        if (cfg.ReasoningEffort != null) body["reasoning_effort"] = cfg.ReasoningEffort;
        return body.ToJsonString();
    }

    static async Task<string> RoamCommentFromModel(string objectName, string kind, IReadOnlyList<string> said)
    {
        try
        {
            var cfg = LoadFastCfg(); if (cfg == null || !cfg.Enabled) return null;
            var key = FastKey(); if (string.IsNullOrEmpty(key) && FastPostOverride == null) return null;
            var (r, _) = await FastCall(cfg, RoamCommentRequest(cfg, objectName, kind, client?.Network?.CurrentSim?.Name, said), key);
            var line = r?.Reply?.Trim();
            if (string.IsNullOrEmpty(line) || r.Error != null || line.Length > 140 || line.Contains('@')) return null;
            return line;
        }
        catch { return null; }
    }
}
