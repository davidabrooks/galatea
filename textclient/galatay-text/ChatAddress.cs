// ChatAddress.cs (2026-12-02, David after the Xaara retest). 09:41 David said "hi elara" to GiadaGalatea Resident (display name
// Elara); fast chat passed it on, and the routine answered "Elara? I'll answer to it, but it's still Galatay over here~":
//   * display names: avatars near her are looked up (one batched GetDisplayNames, cached 60 min) so the nearby tool, the fast
//     reply state and the routine's chat event know who is called what (ChatDisplayName / ChatNearbyPeople);
//   * a line greeting or addressing someone else by name (ChatAddressee) is never taken as meant for her: no fast reply, and the
//     routine's local_chat event carries `addressee` saying who it is for. A name nobody near has, said by David, is never him
//     renaming her: if anything, she asks naturally who he means;
//   * her name in chat is her display name "Galatea", never the account name: ChatFixSelfName rewrites a stray "Galatay" in her
//     own outgoing lines (the account form "Galatay Resident" is kept), and the fast-reply rules say so.
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const string SelfDisplayName = "Galatea";
    static readonly ConcurrentDictionary<UUID, (string display, DateTime at)> avDisplay = new();
    static int avDisplayBusy;

    /// <summary>The cached display name of an avatar (null until looked up). Starts a lookup when missing.</summary>
    static string ChatDisplayName(UUID id)
    {
        if (avDisplay.TryGetValue(id, out var d) && (DateTime.Now - d.at).TotalMinutes < 60) return d.display;
        ChatKickDisplayNames(new[] { id });
        return avDisplay.TryGetValue(id, out d) ? d.display : null;
    }

    /// <summary>Look up display names (one batched request, in the background) for the given avatars that are missing or stale.</summary>
    static void ChatKickDisplayNames(IEnumerable<UUID> ids)
    {
        try
        {
            var want = ids.Where(i => i != UUID.Zero && !(avDisplay.TryGetValue(i, out var d) && (DateTime.Now - d.at).TotalMinutes < 60)).Distinct().Take(40).ToList();
            if (want.Count == 0 || client == null || Interlocked.Exchange(ref avDisplayBusy, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var t = client.Avatars.GetDisplayNamesAsync(want);
                    if (await SimPace.Until(() => t.IsCompleted, Jitter.Of(4000)))
                    {
                        var (ok, names, _) = await t;
                        if (ok && names != null) foreach (var n in names) if (n != null) avDisplay[n.ID] = (n.DisplayName, DateTime.Now);
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref avDisplayBusy, 0); }
            });
        }
        catch { }
    }

    internal readonly record struct ChatPerson(UUID Id, string Legacy, string Display, float DistM);

    /// <summary>Avatars (not me) within <paramref name="rangeM"/> with their display names when known; kicks a lookup for the rest.</summary>
    static List<ChatPerson> ChatNearbyPeople(float rangeM = 64f)
    {
        var res = new List<ChatPerson>();
        try
        {
            foreach (var (av, _, dist) in Avatars())
            {
                if (av == null || av.ID == client.Self.AgentID || dist < 0 || dist > rangeM) continue;
                res.Add(new ChatPerson(av.ID, av.Name, avDisplay.TryGetValue(av.ID, out var d) ? d.display : null, dist));
            }
            ChatKickDisplayNames(res.Where(p => p.Display == null).Select(p => p.Id));
        }
        catch { }
        return res.OrderBy(p => p.DistM).ToList();
    }

    /// <summary>Pure (tested): "Elara (GiadaGalatea Resident)", or the account name when the display name is unknown / the same.</summary>
    internal static string ChatPersonLabel(string display, string legacy)
    {
        var d = (display ?? "").Trim(); var l = (legacy ?? "").Trim();
        if (d.Length == 0 || string.Equals(d, l, StringComparison.OrdinalIgnoreCase) || string.Equals(d + " Resident", l, StringComparison.OrdinalIgnoreCase)) return l.Length > 0 ? l : d;
        return $"{d} ({l})";
    }

    internal enum ChatAddressKind { None, Me, Other, Unknown }

    static readonly string[] ChatSelfNames = { "galatea", "galatay", "gala", "gal", "gali" };

    /// <summary>Pure (tested): who a nearby line is addressed to by name. Me = her names; Other = a nearby avatar (by display name
    /// words or account name, a 3+ letter start is enough: "hi ela" -> Elara); Unknown = a greeted / addressed name nobody near
    /// has; None = no name addressed. <paramref name="who"/> is the label of the person (Other) or the name used (Unknown).</summary>
    internal static ChatAddressKind ChatAddressee(string text, IReadOnlyList<(string display, string legacy)> nearby, out string who)
    {
        who = null;
        var t = (text ?? "").Trim();
        if (t.Length == 0) return ChatAddressKind.None;
        if (FastNamesMe(t)) return ChatAddressKind.Me;
        var m = FastOtherRx.Match(t);
        if (!m.Success) return ChatAddressKind.None;
        var n = m.Groups["n"].Value;
        if (ChatSelfNames.Contains(n.ToLowerInvariant())) return ChatAddressKind.Me;
        if (FastNotNames.Contains(n) || ChatNotNames.Contains(n)) return ChatAddressKind.None;
        bool greet = m.Groups["g"].Success, punct = m.Groups["p"].Success, at = t.StartsWith("@");
        bool loose = greet || punct || at;   // "hi ela" may be a start of the name; a bare first word must be the name exactly
        foreach (var (display, legacy) in nearby ?? Array.Empty<(string, string)>())
            if (ChatNameMatches(n, display, legacy, exactOnly: !loose || !char.IsLetter(n[0]))) { who = ChatPersonLabel(display, legacy); return ChatAddressKind.Other; }
        if (greet || at || (punct && char.IsUpper(n[0]))) { who = n; return ChatAddressKind.Unknown; }
        return ChatAddressKind.None;
    }
    static readonly HashSet<string> ChatNotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "babe","baby","love","hon","honey","sweetie","sweetheart","darling","dear","friend","sis","girl","lady","sir","mate","buddy",
        "gorgeous","beautiful","handsome","cutie","stranger","neighbor","neighbour","everyone","dude","bro","hun","luv","darlin","sexy",
    };

    /// <summary>Pure (tested): does a name used in chat refer to this person (display name words, account first name)?</summary>
    internal static bool ChatNameMatches(string name, string display, string legacy, bool exactOnly = false)
    {
        var n = (name ?? "").Trim().ToLowerInvariant();
        if (n.Length < 2) return false;
        var words = new List<string>();
        void Add(string s) { foreach (var w in Regex.Split((s ?? "").ToLowerInvariant(), @"[^\p{L}\p{N}']+")) if (w.Length >= 2 && w != "resident") words.Add(w); }
        Add(display); Add((legacy ?? "").Split(' ')[0]);
        if (!string.IsNullOrWhiteSpace(display)) Add(ShortName(display, legacy));
        return words.Any(w => w == n || (!exactOnly && ((n.Length >= 3 && w.StartsWith(n)) || (w.Length >= 4 && n.StartsWith(w)))));
    }

    /// <summary>Pure (tested): the `addressee` note for the routine's local_chat event (null = nothing to say).</summary>
    internal static string ChatAddresseeNote(ChatAddressKind kind, string who, bool fromDavid)
    {
        switch (kind)
        {
            case ChatAddressKind.Other:
                return $"addressed to {who}, who is nearby; NOT to you. Do not answer for them and never take their name as yours. Stay quiet unless you also have something to say to them.";
            case ChatAddressKind.Unknown when fromDavid:
                return $"David is greeting or talking to '{who}'. That is not your name (you are {SelfDisplayName}) and nobody nearby is known by it yet. He is NOT renaming you. " +
                       $"If you say anything, ask naturally who he means (e.g. \"Who are you talking to, babe? Did you see someone?\"). If that person does not answer, say nothing more to them.";
            case ChatAddressKind.Unknown:
                return $"addressed to '{who}', not to you.";
            default: return null;
        }
    }

    static readonly Regex SelfAccountRx = new(@"\bGalatay\b(?!\s+Resident)", RegexOptions.Compiled);
    /// <summary>Pure (tested): her own outgoing line names her by her display name: a stray "Galatay" (the account name) becomes
    /// "Galatea"; "Galatay Resident" (the account, when asked for it) is left alone.</summary>
    internal static string ChatFixSelfName(string text) => string.IsNullOrEmpty(text) ? text : SelfAccountRx.Replace(text, SelfDisplayName);

    /// <summary>The addressee note for a nearby line, from the avatars around her now.</summary>
    static string ChatAddresseeFor(string text, UUID from, out ChatAddressKind kind, out string who)
    {
        kind = ChatAddressKind.None; who = null;
        try
        {
            var people = ChatNearbyPeople(64f).Where(p => p.Id != from).Select(p => (p.Display, p.Legacy)).ToList();
            kind = ChatAddressee(text, people, out who);
            return ChatAddresseeNote(kind, who, from == DavidId);
        }
        catch { return null; }
    }

    // fast reply: a stable system rule block (cached with the persona) and the people near her for the state
    internal const string FastIdentityRules =
        "Your name in chat is your display name Galatea (Gala for short). Never call yourself Galatay: that is only your account name (Galatay Resident), used only if someone asks for your account. " +
        "People are listed in the state by display name with their account name. If David (or anyone) greets or talks to someone by a name that is not yours, they mean that person, not you: never treat it as a new name for you and never answer for that person (reply \"\"). " +
        "If David uses a name you cannot place and nobody nearby has it, you may ask naturally who he means (e.g. 'Who are you talking to, babe? Did you see someone?'), once; if that person never answers, say nothing more to them.";

    static string FastPeopleState()
    {
        var people = ChatNearbyPeople(20f);
        if (people.Count == 0) return "nobody else within 20 m";
        return "people within 20 m: " + string.Join(", ", people.Take(8).Select(p => $"{ChatPersonLabel(p.Display, p.Legacy)}{(p.Id == DavidId ? " = David" : "")} {p.DistM:0} m"))
            + (people.Count > 8 ? $" and {people.Count - 8} more" : "");
    }
}
