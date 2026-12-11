// galatay-mcp: Second Life client (LibreMetaverse) exposed as an MCP server over stdio.
// stdout carries only MCP JSON-RPC; all logs go to stderr and /workspace/secondlife/textclient.log.
using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Core = GalatayText.Program;

namespace GalatayMcp;

public static class McpProgram
{
    public static async Task<int> Main(string[] args)
    {
        Core.StderrLog = true;
        if (args.Contains("--webhook-selftest")) return await Webhook.SelfTest();
        Core.ExitOnLogout = false;
        Core.InstallCrashHandlers(); Core.GhostSessionAtStart();   // CrashGuard.cs: log unhandled exceptions; a dead predecessor's ghost session
        Core.EnsureRmemMaxAtStart();   // HostTuning.cs: net.core.rmem_max back to 16 MB after a box reboot (warning only on failure)
        LibreMetaverse.Settings.LogLevel = LogLevel.Warning;
        // library logs -> stderr only
        LibreMetaverse.Logger.SetLoggerFactory(LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Warning);
            b.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        }), "LibreMetaverse");

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<SlTools>();
        var app = builder.Build();
        Core.LoadOfferStoreForMcp(); // saved pending offers / group invites survive a connector restart (OfferStore.cs)
        Webhook.Init();
        // GT_AUTOLOGIN honours the deliberate-stop marker like the boot autostart (2026-10-13); the login tool stays explicit
        if (Environment.GetEnvironmentVariable("GT_AUTOLOGIN") == "1" && !AutoLoginBlocked(Environment.GetEnvironmentVariable("GT_STOP_MARKER") ?? "/home/box/viewers/textclient/run/deliberate-stop"))
            _ = Task.Run(async () => await Core.LoginAsync());
        await app.RunAsync();
        if (Core.LoggedIn) await Core.Shutdown("MCP host closed stdin");
        return 0;
    }

    internal static bool AutoLoginBlocked(string marker) => File.Exists(marker);
}

[McpServerToolType]
public sealed class SlTools
{
    static readonly JsonSerializerOptions J = new() { WriteIndented = false };
    static string Json(object o) => JsonSerializer.Serialize(o, J);
    static async Task<string> R(string line)
    {
        var txt = await Core.Run(line);
        var ok = !(txt.StartsWith("not logged in") || txt.StartsWith("usage") || txt.StartsWith("error") || txt.StartsWith("rate limit")
                   || txt.StartsWith("could not") || txt.StartsWith("unknown") || txt.StartsWith("FAILED") || txt.StartsWith("REFUSED") || txt.Contains("failed"));
        if (txt.StartsWith("skipped: ")) return Json(new { ok = true, skipped = true, result = txt.TrimEnd() }); // im guard: a normal skip, not an error
        return Json(new { ok, result = txt.TrimEnd() });
    }
    // gesture play switches: null = the client's default (GT_GESTURE_SOUND / GT_GESTURE_CHAT, both off)
    internal static string GestureFlags(bool? sound, bool? chat) => (sound is bool s ? (s ? "--sound " : "--no-sound ") : "") + (chat is bool c ? (c ? "--chat " : "--no-chat ") : "");
    static string Clean(string s) => (s ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();

    // login / logout finish their set-up on their own task: a cancelled or dropped MCP call (the host's notifications/cancelled) never stops them half way
    static Task<string> Detached(string line) => Core.RunDetached(() => R(line), line, m => Json(new { ok = false, result = m }));

    [McpServerTool(Name = "login"), Description("Log Galatay Resident into Second Life (start location 'last'). Leave outfit empty for a normal login: I come back in exactly what I wore at logout (an android outfit is never swapped at login). Only pass outfit when David names an outfit for this login (exact My Outfits name); it skips the daily pick and leaves it pending. A manual outfit_wear after login starts wins over the daily pass. Refuses if Firestorm or another Galatay client is logged in. Password is read internally from the box secret store.")]
    public static Task<string> Login([Description("only when David names an outfit for this login: its exact My Outfits name; empty = keep what was worn at logout")] string outfit = "")
        => Detached(string.IsNullOrWhiteSpace(outfit) ? "login" : "login outfit " + ((char)34).ToString() + Clean(outfit).Replace(((char)34).ToString(), "") + ((char)34).ToString());

    [McpServerTool(Name = "logout"), Description("Log out of Second Life cleanly (the MCP server keeps running). quick_relog=true: a quick relog, she is not re-dressed by the stand on the way out (cleared at the next login).")]
    public static Task<string> Logout([Description("true for a quick relog: keep her outfit as it is (no automatic re-dress after the logout stand)")] bool quick_relog = false) => Detached(quick_relog ? "logout quick" : "logout");

    [McpServerTool(Name = "status"), Description("Connection state, region, position, seat, follow target, pending teleport offer, memory use, and scripts_allowed (true / false / \"unknown\": do my attachments' scripts run on the parcel I stand on) with scripts_detail.")]
    public static string Status() => Json(Core.StatusObj());

    [McpServerTool(Name = "poll_events"), Description("Drain queued incoming events (local chat, IMs, teleport offers, dialogs, alerts, sit/teleport results) since the last poll. Returns a JSON array oldest-first.")]
    public static string PollEvents([Description("Maximum events to return (default 100)")] int max = 100) => Json(Core.DrainEvents(Math.Clamp(max, 1, 1000)));

    [McpServerTool(Name = "say"), Description("Say text in local chat (20 m). Speak deliberately; rate-limited to 8/min.")]
    public static Task<string> Say(string text) => R("say " + Clean(text));

    [McpServerTool(Name = "im"), Description("Send an instant message to an avatar by legacy name ('First Last'), username, or UUID. Rate-limited. Duplicate guard: returns ok=true, skipped=true if I IMed them < 5 s ago or already answered their latest IM. headsup=true: ONE short 'give me a bit, I need to check with David' note per their latest IM (still the 5 s window).")]
    public static Task<string> Im([Description("Avatar name or UUID")] string to, string text,
                                  [Description("true = one heads-up note allowed after an answered IM, at most once until they write again")] bool headsup = false,
                                  [Description("comma-separated msg_id(s) of the incoming IMs this reply answers (claim-and-send: skipped if any was already answered)")] string re = "")
        => R($"im {(string.IsNullOrWhiteSpace(re) ? "" : $"--re {new string(re.Where(c => char.IsDigit(c) || c == ',').ToArray())} ")}{(headsup ? "--headsup " : "")}\"{Clean(to).Replace("\"", "")}\" {Clean(text)}");

    [McpServerTool(Name = "nearby"), Description("List avatars in view (account name, display_name when known, uuid, distance, position) and nearby objects (name, uuid, distance, position, owner, who is sitting on it) as JSON. People are called by their display name in chat.")]
    public static async Task<string> Nearby([Description("Object search radius in metres (default 20)")] float radius = 20,
                                            [Description("Optional case-insensitive object-name filter")] string filter = "",
                                            [Description("Max objects returned (default 60)")] int max = 60)
    {
        if (!Core.LoggedIn) return Json(new { ok = false, result = "not logged in" });
        return Json(await Core.NearbyObj(radius, filter ?? "", Math.Clamp(max, 1, 500)));
    }

    [McpServerTool(Name = "object_info"), Description("Details for one object UUID: name, description, owner, position, distance, occupancy.")]
    public static Task<string> ObjectInfo(string uuid) => R("objinfo " + Clean(uuid));

    [McpServerTool(Name = "walk_to"), Description("Walk (server autopilot) to region-local coordinates. Straight line; may stop at obstacles. Where a nav grid covers both ends (e.g. home in Peronaut) and the straight line is blocked, she walks the planned route around walls and through doors instead (never flies). Check status afterwards.")]
    public static Task<string> WalkTo(float x, float y, float z) => R(FormattableString.Invariant($"moveto {x} {y} {z}"));

    [McpServerTool(Name = "walk"), Description("Walk forward the given number of metres in the current facing direction.")]
    public static Task<string> Walk(float meters) => R(FormattableString.Invariant($"walk {meters}"));

    [McpServerTool(Name = "turn"), Description("Turn in place by degrees (positive = left / counter-clockwise).")]
    public static Task<string> Turn(float degrees) => R(FormattableString.Invariant($"turn {degrees}"));

    [McpServerTool(Name = "stop"), Description("Stop walking/following.")]
    public static Task<string> Stop() => R("stop");

    [McpServerTool(Name = "teleport"), Description("Teleport to a region by name and local coordinates.")]
    public static Task<string> Teleport(string region, float x, float y, float z) => R(FormattableString.Invariant($"teleport {Clean(region)} {x} {y} {z}"));

    [McpServerTool(Name = "sit"), Description("Sit on an object by UUID (AgentRequestSit + AgentSit). Use nearby to find an unoccupied object.")]
    public static Task<string> Sit(string uuid) => R("sit " + Clean(uuid));

    [McpServerTool(Name = "stand"), Description("Stand up.")]
    public static Task<string> Stand() => R("stand");

    [McpServerTool(Name = "accept_teleport"), Description("Accept the pending teleport offer. Only offers from allow-listed avatars (David Nightingale) are ever held as pending.")]
    public static Task<string> AcceptTeleport() => R("accept");

    [McpServerTool(Name = "decline_teleport"), Description("Decline the pending (allow-listed) teleport offer.")]
    public static Task<string> DeclineTeleport() => R("decline");

    [McpServerTool(Name = "auto_accept_teleports"), Description("Turn automatic acceptance of teleport offers from the allow-list (David Nightingale) on or off.")]
    public static Task<string> AutoAccept(bool on) => R("autolure " + (on ? "on" : "off"));

    [McpServerTool(Name = "tp_offer"), Description("Send a teleport offer (lure) so the other avatar can teleport to where I am. Default allow-list is David Nightingale only (legacy name, username, or UUID); anyone else is refused unless confirm=true, which means David approved that exact offer in chat. Never a teleport request (asking to be teleported to them). Optional message, default 'Join me here!'. Duplicate guard: skipped if I offered the same person in the last 10 s.")]
    public static Task<string> TpOffer([Description("legacy name ('First Last'), username, or UUID")] string to,
                                       [Description("invitation message")] string message = "Join me here!",
                                       [Description("required to offer anyone other than David Nightingale; means David approved this exact offer in chat")] bool confirm = false)
    {
        var who = Clean(to).Replace("\"", "");
        var msg = Clean(message);
        if (string.IsNullOrWhiteSpace(who)) return Task.FromResult(Json(new { ok = false, result = "usage: tp_offer requires 'to' (name, username, or UUID)" }));
        var flag = confirm ? "--confirm " : "";
        var rest = string.IsNullOrWhiteSpace(msg) ? "" : " " + msg;
        return R("tp_offer " + flag + "\"" + who + "\"" + rest);
    }

    [McpServerTool(Name = "roam"), Description("Roam on a non-home sim (Peronaut home wander is unchanged): walk between open, walkable spots within radius_m (default 40) of the start, including directly adjacent connected regions of the same estate/owner or a Linden/public area. Uses map tiles plus terrain and prim floors for the support-surface height. Pauses 20-60 s between legs and for nearby chat within 5 m (never for IMs or far chat). Stops on teleport, sit, leash/follow, come here, or logout. Walked border crossings continue; a failed crossing is treated as stuck. Actions: on, off, status.")]
    public static Task<string> Roam([Description("on | off | status")] string action = "status",
                                    [Description("roam radius in metres from the start point (default 40)")] float radius_m = 40)
    {
        var a = Clean(action).ToLowerInvariant();
        if (a is "on" or "start") return R(FormattableString.Invariant($"roam on {radius_m}"));
        if (a is "off" or "stop") return R("roam off");
        return R("roam status");
    }

    [McpServerTool(Name = "parcel_info", ReadOnly = true), Description("READ-ONLY: the current parcel (or a region-local x,y) from ParcelProperties: name, owner, area, and flags — scripts (other / group / no-scripts), build, fly, push restrict, damage, voice, access/ban, and whether music or media URLs are set.")]
    public static async Task<string> ParcelInfo([Description("optional region-local X")] float? x = null,
                                               [Description("optional region-local Y")] float? y = null)
        => Json(await Core.ParcelInfoObj(x, y));

    [McpServerTool(Name = "follow"), Description("Follow an avatar in view by name, keeping ~1.5 m behind them (stops at ~1.9 m, resumes past 2.5 m, routes around furniture, handles doors); pass 'off' to stop. Optional distance_m (1-8) applies to this follow only.")]
    public static Task<string> Follow(string name, [Description("Optional follow distance in metres (1-8) for this follow; default is the persisted 'follow dist' (1.5 m).")] double? distance_m = null)
        => R("follow " + Clean(name) + (distance_m is double d && !Clean(name).Equals("off", StringComparison.OrdinalIgnoreCase) ? " " + d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : ""));

    [McpServerTool(Name = "get_profile"), Description("Read Galatay's own profile (About text, first-life text, image ids, URL, publish flags). Uses the AgentProfile capability, else legacy UDP.")]
    public static async Task<string> GetProfile() => Json(await Core.GetProfileObj());

    [McpServerTool(Name = "set_profile"), Description("Set ONLY the profile About (Second Life) text. Reads the current profile first (backup saved to /workspace/secondlife/profile-backup-*.json), updates just the About text (AgentProfile capability partial PUT, or legacy AvatarPropertiesUpdate resending all other fields unchanged), then reads it back and reports whether it matches and whether any other field changed.")]
    public static async Task<string> SetProfile([Description("New About text (max 4000 chars)")] string about_text) => Json(await Core.SetAboutObj(about_text));

    [McpServerTool(Name = "upload_texture"), Description("PAID (L$) upload of ONE texture (.j2c JPEG2000 codestream, power-of-two sides <= 2048) into Textures via NewFileAgentInventory. ONLY with David's explicit OK for this exact image and fee; confirm=true required. Price checked first (2K tier) and must be <= max_price; one upload per approval marker (Program.PaidMarker). Logs and returns balance before/after, upload_price, new_asset (texture id) and new_inventory_item.")]
    public static async Task<string> UploadTexture([Description(".j2c file path on the box")] string path, [Description("inventory name")] string name, [Description("highest L$ fee David approved")] int max_price, [Description("must be true")] bool confirm = false)
    {
        var why = Core.UploadTextureRefusal(confirm, max_price, Clean(path));
        if (why != null) return Json(new { ok = false, result = why });
        return Json(await Core.PaidTextureUploadObj(max_price, Clean(path), Clean(name)));
    }

    [McpServerTool(Name = "set_profile_image"), Description("Set my profile (Second Life tab) picture to an existing texture asset id (e.g. new_asset from upload_texture): backs up the profile to /workspace/secondlife/profile-backup-*.json, partial PUT of sl_image_id only via AgentProfile, reads back and reports any other field that changed.")]
    public static async Task<string> SetProfileImage([Description("texture asset uuid")] string texture_id) => Json(await Core.SetProfileImageIdObj(Clean(texture_id)));

    [McpServerTool(Name = "list_picks", ReadOnly = true), Description("READ-ONLY: my profile Picks with id, name and details (description, region, parcel, snapshot).")]
    public static async Task<string> ListPicks() => Json(await Core.ListPicksObj());

    [McpServerTool(Name = "delete_pick"), Description("Delete ONE of my profile Picks by exact pick id (from list_picks). Saves that pick's full details to /workspace/secondlife/picks-backup-*.json first (refuses if it cannot), then reads the list back.")]
    public static async Task<string> DeletePick([Description("pick uuid")] string pick_id) => Json(await Core.DeletePickObj(Clean(pick_id)));

    [McpServerTool(Name = "webhook_test"), Description("Send one test POST {kind:'test'} to the configured chat webhook and return the HTTP status, or 'not configured' if the URL file or key is missing. Counts toward the 15 s / 120-per-day webhook limits.")]
    public static Task<string> WebhookTest() => Webhook.Test();

    [McpServerTool(Name = "webhook_status"), Description("Show whether the chat webhook URL and key are configured (never shows the key), POSTs sent today, and pending batch size.")]
    public static string WebhookStatus() => Webhook.ConfigSummary();

    [McpServerTool(Name = "voice"), Description("LISTEN-ONLY Second Life voice (WebRTC; the parcel/region voice channel where I stand) with local speech-to-text: 'on' joins and transcribes to /workspace/secondlife/voice/transcript-<date>.md with speaker names (my mic is never sent), 'off' leaves, 'status' shows connection/wake mode/who is speaking, 'tail' returns transcript lines, 'wake off|name|all' controls chat-webhook wakes on voice (default name = only when a line mentions Galatea; replies go in local text chat). Off after every login; only turn it on when David asks.")]
    public static Task<string> Voice([Description("on | off | status | tail | wake")] string action = "status",
                                     [Description("tail: line count (default 15). wake: off|name|all|test|selftest")] string arg = "",
                                     [Description("tail only: number of lines (default 15, max 200)")] int lines = 15)
    {
        var a = Clean(action).ToLowerInvariant();
        var rest = Clean(arg);
        if (a == "wake") return R(string.IsNullOrEmpty(rest) ? "voice wake" : "voice wake " + rest);
        if (a is not ("on" or "off" or "status" or "tail")) return Task.FromResult(Json(new { ok = false, result = "action must be on, off, status, tail or wake" }));
        return R(a == "tail" ? $"voice tail {Math.Clamp(lines, 1, 200)}" : "voice " + a);
    }

    [McpServerTool(Name = "pay_object"), Description("Pay an in-world object (vendor) an exact L$ amount (MoneyTransferRequest, PayObject 5008). ONLY with David's explicit OK in chat for this exact object and amount. Refused above the GT_PAY_MAX cap (default L$2500), over the balance, or for an object not in view. Returns balance before/after, the MoneyBalanceReply and any new inventory offer. Never retry without checking 'balance' first. The 'Xaara Donations Kiosk' gets at most L$100 once per PT day (a second same-day payment is refused).")]
    public static Task<string> PayObject([Description("object UUID")] string object_uuid, [Description("exact L$ amount")] int amount)
    {
        if (!LibreMetaverse.UUID.TryParse(Clean(object_uuid), out var u) || u == LibreMetaverse.UUID.Zero) return Task.FromResult(Json(new { ok = false, result = "refused: explicit object uuid required" }));
        if (amount < 1 || amount > Core.PayMax) return Task.FromResult(Json(new { ok = false, result = $"refused: amount must be 1..L${Core.PayMax} (GT_PAY_MAX)" }));
        return R($"pay object {u} {amount} confirm");
    }

    [McpServerTool(Name = "balance"), Description("Current L$ balance (read-only).")]
    public static Task<string> Balance() => R("balance");

    [McpServerTool(Name = "stop_animations"), Description("Stop every animation playing on me and pause the wander. A worn AO in dance mode restarts dances: toggle it on the HUD with touch_attachment first.")]
    public static Task<string> StopAnimations() => R("stopanims");

    [McpServerTool(Name = "touch_attachment"), Description("Touch one prim/face of a worn attachment or HUD ('ao' = the Vista AO HUD). link = link number or prim name; omit link to list the attachment's child prims (names, link numbers). Note: multi-page HUDs (e.g. Maitreya) only react to buttons on the page they are showing: open the page (tab bar) first; for Maitreya alpha use maitreya_show_all. Never for anything involving payment.")]
    public static Task<string> TouchAttachment([Description("attachment name, or 'ao'")] string attachment, [Description("link number or prim name; empty = list prims")] string link = "", int face = -1, [Description("optional touch UV 'u,v'")] string st = "")
    {
        var at = Clean(attachment).Replace("\"", ""); var l = Clean(link).Replace("\"", "");
        if (l.Length == 0) return R($"worn links \"{(at == "ao" ? "MARTHA STS BENTO AO" : at)}\"");
        return R($"touch-attachment \"{at}\" \"{l}\"{(face >= 0 ? " " + face : "")}{(Clean(st).Length > 0 ? " st=" + Clean(st) : "")}");
    }

    [McpServerTool(Name = "anim_list"), Description("List animations currently playing on me with their source.")]
    public static Task<string> AnimList() => R("anim list");

    [McpServerTool(Name = "gesture"), Description("My SL gestures (Gestures.cs). action list = every gesture I own (* = active, [trigger], steps); show = one gesture's steps; play = play one by name or trigger (e.g. '/wave'): its animation and wait steps; by default its sound steps and chat-text steps are SKIPPED (nobody hears or reads anything): sound=true plays sounds, chat=true says its chat lines in nearby chat (defaults: GT_GESTURE_SOUND / GT_GESTURE_CHAT, off); then back to my normal AO stand (an idle sit/kneel is cleared first); stop = stop the one playing. Waits up to 40 s for the result.")]
    public static Task<string> Gesture([Description("list | show | play | stop")] string action = "list", [Description("gesture name or trigger (show / play)")] string name = "", [Description("play only: true = also play its sound steps (default: off)")] bool? sound = null, [Description("play only: true = also say its chat-text steps in nearby chat (default: off)")] bool? chat = null)
    {
        var a = Clean(action).ToLowerInvariant(); var n = Clean(name);
        if (a is not ("list" or "show" or "play" or "stop")) return Task.FromResult(Json(new { ok = false, result = "action must be list, show, play or stop" }));
        if (a is "show" or "play" && n.Length == 0) return Task.FromResult(Json(new { ok = false, result = $"{a} needs a gesture name or trigger" }));
        return R(a is "list" or "stop" ? $"gesture {a}" : a == "play" ? $"gesture play {GestureFlags(sound, chat)}{n}" : $"gesture {a} {n}");
    }

    [McpServerTool(Name = "offers"), Description("List pending inventory/friendship offers (id, sender, item, allow-listed or not). Read-only.")]
    public static Task<string> Offers([Description("pending (default) or all")] string which = "pending") => R(Clean(which) == "all" ? "offers all" : "offers list");

    [McpServerTool(Name = "accept_offer"), Description("Accept or decline ONE pending offer by id (from 'offers'). Accepting an offer from a sender that is not allow-listed needs confirm=true, i.e. David's explicit OK for that exact offer.")]
    public static Task<string> AcceptOffer([Description("offer id (#n from offers)")] int id, [Description("accept | decline")] string action = "accept", bool confirm = false)
    {
        var a = Clean(action).ToLowerInvariant();
        if (a is not ("accept" or "decline")) return Task.FromResult(Json(new { ok = false, result = "action must be accept or decline" }));
        return R($"offers {a} {id}{(a == "accept" && confirm ? " confirm" : "")}");
    }

    [McpServerTool(Name = "touch_object"), Description("Touch an in-world object by UUID (e.g. a vendor's redelivery menu); any menu arrives as a dialog event. Never use to buy or pay.")]
    public static Task<string> TouchObject([Description("object UUID")] string object_uuid)
    {
        if (!LibreMetaverse.UUID.TryParse(Clean(object_uuid), out var u) || u == LibreMetaverse.UUID.Zero) return Task.FromResult(Json(new { ok = false, result = "explicit object uuid required" }));
        return R($"touch {u}");
    }

    [McpServerTool(Name = "display_name"), Description("Read my SL display name (no args), or set it with new_name (SetDisplayName capability; SL allows one change per week, the reply gives the next allowed time). Changes nothing else.")]
    public static async Task<string> DisplayName([Description("empty = read only; else the exact new display name")] string new_name = "")
    {
        var n = (new_name ?? "").Trim();
        if (n.Length == 0) return Json(await Core.DisplayNameObj());
        if (n.IndexOfAny(new[] { '"', '\'', '\u2018', '\u2019', '\u201C', '\u201D', '`' }) >= 0) return Json(new { ok = false, result = "refused: quote characters in the name" });
        return Json(await Core.SetDisplayNameObj(n));
    }

    [McpServerTool(Name = "inv_find"), Description("READ-ONLY recursive inventory search (path, type, item id).")]
    public static Task<string> InvFind(string text) => R("inv find " + Clean(text));

    [McpServerTool(Name = "inv_ls"), Description("READ-ONLY direct contents of one inventory folder by uuid.")]
    public static Task<string> InvLs(string folder_uuid) => R("inv ls " + Clean(folder_uuid));

    [McpServerTool(Name = "rez_item"), Description("Rez one of MY Object items (e.g. a delivery box) 1.5 m in front of me. Never wears anything.")]
    public static Task<string> RezItem(string item_uuid) => R("rez " + Clean(item_uuid));

    [McpServerTool(Name = "take_object"), Description("Take back an object I own (action take = to Objects, delete = to Trash). Refused for objects I don't own.")]
    public static Task<string> TakeObject(string object_uuid, [Description("take | delete")] string action = "take")
        => R((Clean(action) == "delete" ? "delete " : "take ") + Clean(object_uuid));

    [McpServerTool(Name = "offer_allow"), Description("Accept, for N minutes (max 15), ONE inventory give from my own rezzed object with exactly this name (an unpacker box). Everything else stays pending.")]
    public static Task<string> OfferAllow(string object_name, int minutes = 5) => R($"offer allow {Clean(object_name)} {Math.Clamp(minutes, 1, 15)}");

    [McpServerTool(Name = "inv_dump"), Description("READ-ONLY: list every item in an inventory folder (recursive) with owner/next-owner perms; saves readable scripts (owner mod) and notecards as text under /workspace/secondlife/scripts/thirdparty/. No-mod scripts are reported as not readable.")]
    public static Task<string> InvDump(string folder_uuid) => R("invdump " + Clean(folder_uuid));

    [McpServerTool(Name = "rlv_status"), Description("RLV (Rlv.cs): version advertised, active restrictions per worn source object (e.g. the N° 9 collar). Commands are only accepted from my own worn attachments; relay for world objects is off.")]
    public static Task<string> RlvStatus() => R("rlv status");

    [McpServerTool(Name = "rlv_clear"), Description("EMERGENCY OVERRIDE: clear every RLV restriction locally right now (saying MAYDAY in chat does this too).")]
    public static Task<string> RlvClear() => R("rlv clear");

    [McpServerTool(Name = "rlv_log"), Description("Last n lines of the RLV log (/workspace/secondlife/rlv/rlv-log.md): every @ command my worn items sent and what I did.")]
    public static Task<string> RlvLogTail(int n = 30) => R("rlv log " + Math.Clamp(n, 1, 200));

    [McpServerTool(Name = "outfit_wear"), Description("START a change into a saved outfit from My Outfits by name and return at once (the bedroom walk + swap can take a minute). The always-wear collar stays on; Android* outfits also turn the collar's Stealth on and hide the EvoX ears; a human outfit shows the ears again. During login, this wins over the daily pick. Progress and result: status -> outfit_change {name, state: starting|walking|swapping|post-steps|done|failed, started, finished, summary}, plus [outfit-job] events in poll_events. A second call while a change runs is refused (ok=false) and names the running one.")]
    public static async Task<string> OutfitWear(string name)
    {
        var t = (await Core.Run("outfit start " + Clean(name))).TrimEnd();
        bool started = t.StartsWith("started outfit change");
        return Json(new { ok = started, started, result = t, outfit_change = Core.OutfitJobStatus() });
    }

    [McpServerTool(Name = "idle_pose"), Description("Idle pose (IdlePose.cs): action status | on | off | now [collar|groundsit] | stop | idle <seconds> | rotate on|off (pause automatic pose switching) | aomap <face> <u,v> (map the Martha AO 'force sitg' button). Collar visible or a visible leash -> a random collar pose (cutie/coy/kneel/nadu/pretty/shy/tower), cleared with the Pose menu's STOP before any movement; collar hidden and no visible leash -> AO ground sit.")]
    public static Task<string> IdlePose([Description("status | on | off | now [collar|groundsit] | stop | idle <s> | aomap <face> <u,v>")] string action = "status") => R("idlepose " + Clean(action));
    [McpServerTool(Name = "wander"), Description("Wander at home (the text client's wander command, WanderCmds): action on | off | status. The state persists in wander-state.json.")]
    public static Task<string> Wander([Description("on | off | status")] string action = "status") => R("wander " + Clean(action));
    [McpServerTool(Name = "wander_sit"), Description("ONE home wander visit to a chosen seat from the seat list, the full wander way (walk, special undress/toilet flow, pose pick, body check, stay, stand, redress). seat = place (tub, sofa, bed, toilet...), uuid or name substring. Adult seats only when David is near and no one else is. The bath (tub) sent here stays until told otherwise (stand; capped at 4 h), with the pose rotating; a wander bath soaks 15-25 min. Works with wander off; a running wander resumes after.")]
    public static Task<string> WanderSit([Description("place, uuid or name substring")] string seat) => R("wander sit " + Clean(seat));
    [McpServerTool(Name = "groups_list"), Description("READ-ONLY: my current Second Life groups (uuid, name, title, flags) and the active group.")]
    public static Task<string> GroupsList() => R("group list");
    [McpServerTool(Name = "group_leave"), Description("Leave ONE group I am in, by its exact name or uuid (see groups_list). Logged; verified by a fresh group list. Ambiguous or unknown names send nothing.")]
    public static Task<string> GroupLeave([Description("exact group name or uuid")] string group) => R("group leave " + Clean(group));
    [McpServerTool(Name = "group_join"), Description("Join ONE Second Life group by uuid, or 'parcel' for the group of the parcel I stand on. Group profile first: REFUSED (nothing sent) unless enrollment is open and the membership fee is at most max_fee (default = hard cap L$99); a fee of L$100+ is refused with the fee reported (ask David). A fee paid is logged. Then the membership is hidden from my profile (list in profile off) and checked on a fresh group list. Never makes it my active group: if the server switches it, the saved active group (_active-group.json, else the previous one) is re-applied. Logged.")]
    public static Task<string> GroupJoin([Description("group uuid, or 'parcel' for the current parcel's group")] string group = "parcel",
        [Description("most L$ I may pay as the membership fee (default and hard cap 99; more is rejected)")] int max_fee = 99) =>
        R("group join " + Clean(group) + " max_fee=" + max_fee);
    [McpServerTool(Name = "group_invites", ReadOnly = true), Description("READ-ONLY: my pending Second Life group invitations (number, group, inviter, fee, state). all=true lists every invite this session, accepted/declined too.")]
    public static Task<string> GroupInvites(bool all = false) => R("group invites" + (all ? " all" : ""));
    [McpServerTool(Name = "group_accept"), Description("Accept ONE pending group invitation (number or group name from group_invites), restored-after-restart invites included. Group profile first: a fee up to L$99 is paid; L$100+ or an unknown fee is REFUSED with the fee reported (ask David). Inviters other than David / Sophie need confirm=true (David's OK). Afterwards the group is hidden from my profile (list in profile off) and my active group is kept as saved (re-applied if the server switched it); verified on a fresh group list. Logged.")]
    public static Task<string> GroupAccept([Description("invite number or group name")] string invite, [Description("true only with David's OK for an inviter not on the allow-list")] bool confirm = false) =>
        R("group accept " + Clean(invite) + (confirm ? " confirm" : ""));
    [McpServerTool(Name = "group_decline"), Description("Decline ONE pending group invitation (number or group name from group_invites). Logged.")]
    public static Task<string> GroupDecline([Description("invite number or group name")] string invite) => R("group decline " + Clean(invite));
    [McpServerTool(Name = "texture_save"), Description("READ-ONLY: download one texture by uuid and save it as a PNG under /workspace/secondlife/textures/ (e.g. to read a HUD's button labels).")]
    public static Task<string> TextureSave(string uuid) => R("texture save " + Clean(uuid));
    [McpServerTool(Name = "hud_render", ReadOnly = true), Description("READ-ONLY: take a live picture of one of my worn HUDs and return the saved PNG path (open it with the image viewer to read button state, lit indicators and open/closed flyouts). selector = 'ao', 'maitreya', 'lelutka', an attachment name, or an item/object uuid. Faces whose texture will not download appear as labelled placeholders (link, face, texture uuid) — match them against touch_attachment's prim list. debug=true adds link/face labels, a UV grid and the attachment-point marker. Never touches the HUD or changes its state.")]
    public static Task<string> HudRender([Description("worn HUD selector: ao | maitreya | lelutka | name | uuid")] string selector, [Description("debug overlay: link/face labels + UV grid")] bool debug = false) => R("hudrender " + Clean(selector) + (debug ? " debug" : ""));
    [McpServerTool(Name = "collar_stealth"), Description("Make my N° 9 collar invisible: its own menu About -> Stealth, pressed only if not already on. Changes nothing else. Skipped (collar untouched) on a parcel where my scripts cannot run; see collar_scripts.")]
    public static Task<string> CollarStealth() => R("collar stealth");

    [McpServerTool(Name = "collar_scripts", ReadOnly = true), Description("READ-ONLY: can my worn collar's scripts run on the parcel I stand on? Uses the parcel's script flags (no-scripts / group-only needs my active group to be the parcel group), the region's disable-scripts flag and parcel ownership. Every collar Stealth step skips the collar when they cannot.")]
    public static Task<string> CollarScripts() => R("collar scripts");

    [McpServerTool(Name = "leash_status"), Description("Am I leashed (N° 9 collar chain) or following someone on the collar's follow mode? Who holds it, strict or not, distance, walk distance.")]
    public static Task<string> LeashStatus() => R("leash status");

    [McpServerTool(Name = "leash_walk"), Description("Option (default OFF, persisted): while leashed, gently walk toward the holder when he is a few metres away. Off = the collar's pull leads me and I just chat.")]
    public static Task<string> LeashWalk(bool on) => R("leash walk " + (on ? "on" : "off"));

    [McpServerTool(Name = "leash_wander_off"), Description("Option (default ON, persisted): while leashed, every 10-20 min I 'forget' and stroll ~2 m past the leash so the collar tugs me back, then say a cute oops line.")]
    public static Task<string> LeashWanderOff(bool on) => R("leash wanderoff " + (on ? "on" : "off"));

    [McpServerTool(Name = "cof_purge"), Description("Remove Current Outfit alpha-layer links that the saved outfit (default: the current one) does not contain, then rebake. Fixes body parts invisible from stale alphas.")]
    public static Task<string> CofPurge(string outfit = "") => R("cof purge " + Clean(outfit ?? ""));

    [McpServerTool(Name = "rlv_layers"), Description("List worn tattoo/alpha layers and whether each is a removable clothing layer or protected (skin/makeup/body).")]
    public static Task<string> RlvLayers() => R("rlv layers");

    [McpServerTool(Name = "rlv_force"), Description("LOCAL TEST: run one RLV force on myself through the same code as the collar, e.g. 'remoutfit:tattoo' or 'detach:<item name>'. Logged.")]
    public static Task<string> RlvForceTest(string command) => R("rlv force " + Clean(command).Replace(" ", "_SP_"));

    [McpServerTool(Name = "redress"), Description("Get dressed again: put back the outfit I wore before being stripped (takes The V off, brings that outfit's alphas back).")]
    public static Task<string> Redress() => R("redress");

    [McpServerTool(Name = "wear_item"), Description("ADD-attach one object item from my inventory by uuid (never replaces). Refuses anything named like the NX Remote (David's controller HUD: never wear it).")]
    public static async Task<string> WearItem(string item_uuid, [Description("item name as listed (checked against the NX Remote ban)")] string item_name)
    {
        var n = Clean(item_name);
        if (n.Contains("NX", StringComparison.OrdinalIgnoreCase) || n.Contains("Remote", StringComparison.OrdinalIgnoreCase)) return Json(new { ok = false, result = "refused: the NX Remote is never worn" });
        return await R("wear add " + Clean(item_uuid));
    }

    [McpServerTool(Name = "detach_item"), Description("Detach one worn attachment (HUDs included) by its inventory item uuid (see 'worn'). The COF link is removed too, so it stays off at the next login.")]
    public static Task<string> DetachItem(string item_uuid) => R("detach " + Clean(item_uuid));

    [McpServerTool(Name = "chan_say"), Description("Say text on a NON-zero chat channel (e.g. 95 for Maitreya auto-hide commands like 'jeans menu'). Channel 0 is refused: use say.")]
    public static Task<string> ChanSay(int channel, string text)
        => channel == 0 ? Task.FromResult(Json(new { ok = false, result = "refused: channel 0 is local chat; use say" })) : R($"chan {channel} {Clean(text)}");

    [McpServerTool(Name = "body_reattach"), Description("Reset the Maitreya body's alpha segments: detach the body and re-attach it immediately at the same point (HUD/add-ons untouched).")]
    public static Task<string> BodyReattach() => R("body reattach");
    [McpServerTool(Name = "cof_unlink"), Description("Remove ONE Current Outfit link by exact name or link uuid (e.g. a stray folder link) and rebake. Protected items (collar, body, AO...) are refused.")]
    public static Task<string> CofUnlink(string name_or_uuid) => R("cof unlink " + Clean(name_or_uuid));

    [McpServerTool(Name = "shape_get", ReadOnly = true), Description("READ-ONLY: the worn shape's sliders (0-100) as saved in its asset, and 'live' = what the sim baked on me now; filter = slider label, name or param id (e.g. 'Breast', 'Neck Length', '105'). Saved and live differ = the sim is drawing another shape (e.g. a second shape link in the Current Outfit).")]
    public static Task<string> ShapeGet(string filter = "") => R(("shape get " + Clean(filter)).TrimEnd());

    [McpServerTool(Name = "v_pause"), Description("on = stop auto re-attaching The V (persists across relogs), off = resume, empty = show state.")]
    public static Task<string> VPause(string state = "") => R("v pause " + Clean(state));

    [McpServerTool(Name = "force_rebake"), Description("Firestorm 'Rebake Textures' equivalent, forced: bump the COF version, POST cof_version to UpdateAvatarAppearance (retry with the server's expected version), return the raw response and bake texture ids.")]
    public static Task<string> ForceRebake() => R("force rebake");
    [McpServerTool(Name = "attachment_faces"), Description("READ-ONLY: per-face TextureEntry (color alpha, rgb, texture) of every prim in a worn attachment; filter = prim name substring.")]
    public static Task<string> AttachmentFaces(string attachment, string filter = "") => R($"att faces {Clean(attachment).Replace("|", "")}|{Clean(filter).Replace("|", "")}");

    [McpServerTool(Name = "outfits_collar"), Description("Make sure EVERY saved outfit in My Outfits has a link to the N° 9 collar (adds missing ones); check=true only reports. Returns each outfit: yes/added/NO.")]
    public static Task<string> OutfitsCollar(bool check = false) => R("outfits collar" + (check ? " check" : ""));

    [McpServerTool(Name = "outfit_save"), Description("Save what I wear now as a new outfit in My Outfits (links; the N° 9 collar link is always included).")]
    public static Task<string> OutfitSave(string name) => R("outfit create " + Clean(name));

    [McpServerTool(Name = "maitreya_show_all"), Description("Unhide every Maitreya body segment: opens the HUD's alpha page (tab bar), presses Show all, and reports hidden 'hide:N' buttons before/after.")]
    public static Task<string> MaitreyaShowAll() => R("maitreya show all");

    [McpServerTool(Name = "look", ReadOnly = true), Description("READ-ONLY render of what I (or something near me) look like, via the client's own `look` (no new renderer): returns the saved JPEG paths (open them with the image viewer). target = self (default: her whole body on the real floor, a red floor-height line, low level camera), view, around, or an avatar/object name. views (self only) = comma list of front,back,left,right,side(=left),feet,all or degrees; use side/left to judge height on furniture or the floor; feet = a tight (~0.6 m) close-up from the side on my LOWEST FLOOR CONTACT (feet when standing, hips when ground sitting, shins when kneeling) - the best view to judge hover. zoom = feet makes every view that tight. fast=true (default) is the quick render (exposure -1.5 stops, 8 samples); far adds the backdrop; env=true includes the region's full shared environment in the scene export (for Photographer HD renders). Default env is false: quick looks, including far, stay noenv and do no environment work. Render options for self (all optional; docs/render-presets.md says which to use): preset = hover-ground | hover-seat | photo-fast | outfit | photo-hd(=4K `photo hd`, minutes, returns when started); scope = full|nearby|seat|none (what else is drawn: seat = only the object I sit on, none = only me; self-only/seat-only accepted); floor = auto|on|off; avatars = auto|off; hide_attach = attachment points to skip e.g. 'skull'; textures = on|off; materials = on|off; small = true (half-size, 4 samples); scale 0.1-2; size WxH; samples; jpeg quality 1-100; exposure stops; cam_margin (distance, 0.1-4), cam_lens mm, cam_fov deg, cam_height m (numbers may be sent as JSON numbers or strings). Takes ~3-15 s; one render at a time.")]
    public static async Task<string> Look([Description("self (default) | view | around | an avatar or object name")] string target = "self",
                                          [Description("self only: front,back,left,right,side,feet,all or degrees, comma list (default front). feet = her left side, TIGHT on her lowest floor contact (feet standing, hips sitting, shins kneeling)")] string views = "",
                                          [Description("quick render (default true)")] JsonElement? fast = null,
                                          [Description("also draw the backdrop to 96 m")] JsonElement? far = null,
                                          [Description("include the region's full shared EEP environment in the scene export (for Photographer HD renders); default false, so quick looks stay noenv")] JsonElement? env = null,
                                          string preset = "", string scope = "", string floor = "", string avatars = "", string hide_attach = "", string textures = "", string materials = "",
                                          JsonElement? small = null, JsonElement? scale = null, string size = "", JsonElement? samples = null, JsonElement? jpeg = null, JsonElement? exposure = null,
                                          JsonElement? cam_margin = null, JsonElement? cam_lens = null, JsonElement? cam_fov = null, JsonElement? cam_height = null,
                                          [Description("feet = every view is a tight close-up (about 0.6 m wide) on her lowest floor contact; off (default)")] string zoom = "")
    {
        // numbers may arrive as JSON numbers or strings (a number for a string parameter was refused by the SDK before this ran: "An error occurred invoking look")
        var o = new List<(string, string)> { ("preset", preset), ("scope", scope), ("floor", floor), ("avatars", avatars), ("hide-attach", hide_attach), ("textures", textures), ("materials", materials),
            ("small", Core.McpFlag(small, false) ? "true" : ""), ("scale", Core.McpOpt(scale)), ("size", size), ("samples", Core.McpOpt(samples)), ("jpeg", Core.McpOpt(jpeg)), ("exposure", Core.McpOpt(exposure)),
            ("cam-margin", Core.McpOpt(cam_margin)), ("cam-lens", Core.McpOpt(cam_lens)), ("cam-fov", Core.McpOpt(cam_fov)), ("cam-height", Core.McpOpt(cam_height)), ("zoom", zoom) };
        if (!(Clean(target).Length == 0 || Clean(target).Equals("self", StringComparison.OrdinalIgnoreCase)) && o.Any(x => !string.IsNullOrWhiteSpace(x.Item2)))
            return Json(new { ok = false, result = "render options only apply to target=self" });
        try { return Json(await Core.LookObj(Clean(target), Clean(views), Core.McpFlag(fast, true), Core.McpFlag(far, false), o.Select(x => (x.Item1, Clean(x.Item2))), Core.McpFlag(env, false))); }
        catch (Exception e) { return Json(new { ok = false, result = "look failed: " + e.GetBaseException().Message }); }
    }

    [McpServerTool(Name = "seat_info", ReadOnly = true), Description("READ-ONLY: the object I am sitting on (uuid, name, owner), its position and rotation, my avatar position and my offset from the seat (world and in the seat's own axes; z = my height relative to the seat prim). Read it before and after an AVsitter adjust (Z+/Z-) to compare, and `look` with views=side to see it.")]
    public static async Task<string> SeatInfo() => Json(await Core.SeatInfoObj());

    [McpServerTool(Name = "client_cmd", ReadOnly = true), Description("Run ONE read-only text-client command (the old daemon socket's diagnostics), allow-list only: `look ...` (same options as the look tool, e.g. `look self side preset=hover-seat`, `look around far env`), `hover` / `hover get` (hover in force = what the viewers draw) / `hover check` (visual hover check: 3 contact close-up renders whose agreeing median drives it, one more only to verify a fix or confirm a large one; waits and returns the verdict, the render count and the close-up image path) / `hover apply <m>` (my own hover, within +-0.5 m, applied now and NOT saved) / `hover repin` (back to the normal pinned hover), `height` / `diag`, `posehover status` (hover + last posehover log lines) / `posehover check` / `seatadjust z <m>` (one manual move of my seat height through the furniture's own AVsitter adjust, e.g. `seatadjust z -0.08`; the presses are planned from the metres asked, never a saved offset, and it does NOT save) / `seatadjust status` (the last seat-adjust result), `anim info <uuid>` / `anim check` (animation priority, length, loop and arm-joint priorities of one asset / of everything playing on me). Everything else is refused (no say, im, pay, logout, hover set (it pins hover.txt: use hover apply), seatadjust restore/default ...).")]
    public static async Task<string> ClientCmd([Description("the command line, e.g. 'look self left' or 'hover check'")] string command)
    {
        var txt = await Core.ClientCmd(command);
        return Json(new { ok = !(txt.StartsWith("refused") || txt.StartsWith("not logged in") || txt.StartsWith("usage")), result = txt.TrimEnd() });
    }

    [McpServerTool(Name = "login_veil_create"), Description("Create (free, L$0: a viewer-style 'New Alpha' wearable) the body-only system alpha 'Galatea login veil (body alpha)' in Clothing (upper + lower body invisible; head, eyes, hair unmasked), NOT worn, and write its item id to routes/_login-veil.txt. Refuses if a veil is already set unless force=true.")]
    public static Task<string> LoginVeilCreate(bool force = false) => R(force ? "veil create force" : "veil create");

    [McpServerTool(Name = "dialog_reply"), Description("Press a button on the most recent script dialog (e.g. an AVsitter pose menu). Never use for anything involving payment.")]
    public static Task<string> DialogReply(string button)
    {
        var b = Clean(button);
        if (b.Contains("L$") || b.Contains("pay", StringComparison.OrdinalIgnoreCase) || b.Contains("buy", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(Json(new { ok = false, result = "refused: money-related button (spending is never allowed)" }));
        return R("dialog " + b);
    }
}
