// 2026-10-28: `Hover` (this file, HoverCalibrate.cs, AutoHover.cs) is its own class; everything it uses from the rest of the client goes through IHoverHost (HoverHost.cs).
// PoseHover.cs (2026-10-26 David: "I don't think you should try to save the hover heights for each pose, because the ground can
// change based on your location. When you sit, stand, or enter a new region you should visually check your hover height and fix
// it at that time.")
// NOTHING is saved or applied per pose or per AO stand any more. After a sit, a stand (judged from the AO's own anim_list, never the
// sim) and an arrival in a new region, ONE visual hover check is requested (HoverCheckRequest): a few seconds after the pose has
// settled it exports the scene, renders her side view over the real floor (look.py hovercheck) and, if her lowest vertex is not on
// the floor, POSTs a corrected hover (the problem fix) and re-renders to confirm. The value is only ever applied right then, never
// remembered. Pose first, hover after: a request waits while she is moving, leashed/following, mid pose-entry/exit or just changed
// posture. Only ever POSTs the hover: never sits or re-sits, and never presses the AO. The one exception: an implausible render gap while on / next to a furniture
// footprint (HoverGapOnFurniture) stands her up (idle stop path, ground sit only), steps to clear floor and re-checks; the hover is never changed from an implausible render.
// pose-hover.json is no longer read (2026-10-31: the per-posture render bias is gone; Firestorm placement only).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;
using FurnitureBox = GalatayText.Program.FurnitureBox;
using HomeSeatInfo = GalatayText.Program.HomeSeatInfo;
using NavGrid = GalatayText.Program.NavGrid;
namespace GalatayText;
internal sealed partial class Hover
{
    readonly IHoverHost h;
    internal Hover(IHoverHost host) { h = host; }
    internal const double PoseHoverTol = 0.01;
    internal static bool PoseGapSane(double gap) => Math.Abs(gap) <= 0.25;
    // 2026-10-29 21:38 (David's own screenshot): VAMOSITG12 on clear Peronaut floor really floated +0.28 m; the 0.25 m cap rejected a correct render as
    // "implausible" and nothing was fixed. A ground sit on clear floor (not on / within HoverFurnitureNearM of a footprint) may apply up to GroundSitGapMax;
    // fixes above HoverFixMax still need the second consistent render (HoverFixConfirmed). Stands and sits on furniture keep the 0.25 m cap.
    internal const double GroundSitGapMax = 0.45;
    internal static bool PoseGapSane(double gap, string kind, bool nearFurniture) =>
        PoseGapSane(gap) || (kind == "sit" && !nearFurniture && Math.Abs(gap) <= GroundSitGapMax);
    // ---- the floor contact (2026-10-31 David: "don't use hardcoded adjustments"; "an average height across all possible contact points") ----
    // No pose names, part lists or aims here: the renderer's `hover check gap` is the AVERAGE of the lowest points of her contact regions, the regions
    // reaching down to the height where the points under her surround her pelvis (render_mesh.py, the contact average). The hover puts that average on the floor.
    internal static readonly string[] BodyParts = { "hips", "chest", "hands", "forearms", "thighs", "shins", "feet" };
    // pure (tested): "GT: hover check parts: hips +0.012, hands -0.040, chest +0.150" -> part -> gap above the floor (m); parts the render could not see are absent
    internal static Dictionary<string, double> HoverCheckPartGaps(string stdout)
    {
        var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var line = (stdout ?? "").Split('\n').LastOrDefault(l => l.Contains("hover check parts:"));
        if (line == null) return d;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(line[(line.IndexOf("hover check parts:") + 18)..], @"([a-z]+) ([+-]\d+\.\d+)"))
            d[m.Groups[1].Value] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return d;
    }
    // pure (tested): the gap that drives the fix: the LOWEST gap among the supporting parts the render measured (every part on or above the floor once it is zero); null = none measured
    internal static double? SupportGap(IEnumerable<string> parts, IReadOnlyDictionary<string, double> gaps)
    {
        var g = (parts ?? Enumerable.Empty<string>()).Where(p => gaps != null && gaps.ContainsKey(p)).Select(p => gaps[p]).ToList();
        return g.Count == 0 ? null : g.Min();
    }
    // pure (tested): is the lowest supporting part where it is aimed? (effective gap = support gap - aim)
    internal static bool SupportConfirmed(double effGap, double aim) => Math.Abs(effGap) <= (aim > 0 ? aim : PoseHoverTol);
    // pure (tested): "hips +0.012, hands -0.040" for the log, in the order of the supporting parts
    internal static string SupportGapsText(IEnumerable<string> parts, IReadOnlyDictionary<string, double> gaps) =>
        string.Join(", ", (parts ?? Enumerable.Empty<string>()).Select(p => gaps != null && gaps.TryGetValue(p, out var v) ? $"{p} {v:+0.000;-0.000;+0.000}" : $"{p} not seen"));
    // pure (tested): the pose changed since the last finished check (an automatic rotation): the hover in force may be one set for the OTHER pose, by hand or by its check.
    // It is never trusted: this check measures the new pose against its own target (the render at the hover in force) and corrects, it does not inherit "contact" from the old value
    internal static bool PoseChangedSinceCheck(string lastPose, string pose) => lastPose != null && !string.Equals(lastPose.Trim(), (pose ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    string hoverLastCheckedPose;
    volatile Dictionary<string, double> hoverLastPartGaps = new();   // the part gaps of the last HoverCheckRender (every body part the render saw)
    internal static double PoseHoverFromGap(double hov, double gap) => Math.Round(Math.Clamp(hov - gap, -0.4, 0.4), 3);
    // pure (tested): the env that makes the quick render a hover check (hover offset applied, real placement, floor drawn)
    // parts = the body parts that support her in this pose (SupportParts): the renderer frames them in the close-up; it reports every part's gap either way
    // simHover = the hover in her own AvatarAppearance (AppearanceHover.Z): the sim moves her agent z by it, so the renderer takes it back out of agent z.
    // 2026-10-31 18:26: after a relog the sim's appearance hover became the login POST -0.08 and her agent z dropped 28.953 -> 28.873 at the same spot;
    // the render (z - size/2 + hover in force) drew her 8 cm sunk, read -0.062 at the right 0.012, and set 0.074 (David: floating).
    internal static Dictionary<string, string> HoverCheckEnv(double size, double hover, string[] parts = null, double simHover = 0)
    {
        var env = new Dictionary<string, string>
        {
            ["GT_HOVER_CHECK"] = "1", ["GT_AGENT_SIZE"] = size.ToString("0.000", CultureInfo.InvariantCulture),
            ["GT_HOVER"] = hover.ToString("0.000", CultureInfo.InvariantCulture),
            ["GT_SIM_HOVER"] = simHover.ToString("0.000", CultureInfo.InvariantCulture),
        };
        if (parts is { Length: > 0 }) env["GT_HC_PARTS"] = string.Join(",", parts);
        return env;
    }
    // pure (tested): render_mesh found no floor under her in the export (scene still loading, 2026-10-31 14:34): no reading, retry
    internal static bool HoverFloorMissing(string stdout) => (stdout ?? "").Contains("hover check: no reading: the floor under her is not in the export", StringComparison.Ordinal);
    volatile bool hoverLastFloorMissing;
    volatile string hoverLastRenderFail;   // why the last HoverCheckRender's process failed (exit != 0), else null; read by the check that made the render (under poseGate)
    volatile SeatAdjust.SupportReading hoverLastSupport;
    volatile string hoverLastSeatText;
    internal static double? HoverCheckGap(string stdout)
    {
        var m = System.Text.RegularExpressions.Regex.Match(stdout ?? "", @"hover check gap ([+-]?\d+\.\d+) m");
        return m.Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }
    // pure (tested): what the close-up is framed on, for the log: the lowest body contact of the posture
    internal static string HoverContactLabel(string kind) => kind switch { "stand" => "feet (soles)", "sit" => "hips and any thighs / heels in contact", "seat" => "hips against the seat", "kneel" => "knees / shins / feet (lowest contact)", _ => "lowest contact" };
    // pure (tested): on furniture (sitting on an object) the contact close-up frames her HIPS against the SEAT, never her feet over the terrain, and the render uses the
    // sim's own seated placement (no hover model: hover is not the fix on furniture, the furniture's adjust is). Env for look.py / render_mesh.py
    // pure (tested): what tells the renderer which close-up to draw: the label for the log and the posture kind (stand | sit = AO ground sit | seat | other).
    // 2026-10-26: a ground sit is framed on the hips-to-floor contact around her pelvis (render_mesh ground_sit_contact), not on the lowest 10 cm of her whole body
    internal static Dictionary<string, string> ContactEnv(string kind) => new() { ["GT_HC_POSTURE"] = HoverContactLabel(kind), ["GT_HC_KIND"] = kind ?? "" };
    // seatHover = the hover in force: the viewer draws it on a seated avatar too (LLVOAvatar: pos += hover * seat rotation), so the render must (2026-11-03 Lalou sofa: 8 cm too high without it)
    internal static Dictionary<string, string> SeatLookEnv(double seatHover) => new(ContactEnv("seat")) { ["GT_SEATED"] = "1", ["GT_SEAT_CHECK"] = "1", ["GT_SEAT_HOVER"] = seatHover.ToString("0.000", CultureInfo.InvariantCulture) };
    // 2026-10-26 live test on a slatted rocking chair: the render said -0.038 m and David's eye said "looks good": her butt sinks a few cm into slats and cushions in every
    // sit pose, so down to -0.06 m is ON the seat; floating more than 2 cm is not. The gap itself is the render's measurement (about +-2 cm: slat tops are uneven), David's eye decides
    internal const double SeatSinkTol = 0.06, SeatFloatTol = 0.02;
    internal static double? SeatContactGap(string stdout)
    {
        var m = System.Text.RegularExpressions.Regex.Match(stdout ?? "", @"seat contact gap ([+-]?\d+\.\d+) m");
        return m.Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }
    // pure (tested): the one-line verdict of a seated check; it never changes the hover
    internal static string SeatCheckVerdict(double? gap, bool seatVisible = true) =>
        !seatVisible ? "the seat is invisible (a sit-target or fully transparent prim, not a surface people can see); hover left alone"
        : gap is not double g ? "seat surface not found in the render: framed the hips only, gap unknown"
        : g >= -SeatSinkTol && g <= SeatFloatTol ? $"hips on the seat (gap {g:+0.000;-0.000} m; a few cm of sink into slats or cushions is normal, down to {-SeatSinkTol:0.00} m)"
        : g > 0 ? $"hips {g * 100:0.#} cm ABOVE the seat (gap {g:+0.000} m): lower her with the furniture's own adjust (AVsitter Z-, then SAVE)"
        : $"hips {-g * 100:0.#} cm sunk INTO the seat (gap {g:+0.000;-0.000} m): lift her with the furniture's own adjust (AVsitter Z+, then SAVE)";
    // ---- the render must show the pose the client believes (2026-10-26 13:20 live test: the client said `sit VAMOSITG12`, the export held a STAND, the check posted -0.229) ----
    internal const double HoverFixMax = 0.12, HoverConfirmTol = 0.01, SitPelvisMaxFrac = 0.45, StandPelvisMinFrac = 0.55;
    // pure (tested): the animation ids of the export's me.anims ("id@seconds,id@seconds")
    internal static List<UUID> ExportAnimIds(string anims) => (anims ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(a => UUID.TryParse(a.Split('@')[0], out var u) ? u : UUID.Zero).Where(u => u != UUID.Zero).ToList();
    // pure (tested): null when the export / render shows the posture the check is about, else why not. kind = sit (AO ground sit) | stand. The export must hold (sit) or lack (stand) an AO sit
    // animation, and the posed pelvis (mesh.json, metres above her feet level) must be low (sit: <= 0.45 x her height) or high (stand: >= 0.55 x her height). Unknown pelvis: only the animations count
    internal static string PoseRenderMismatch(string kind, double size, double? pelvisZ, IEnumerable<UUID> exportAnims, IEnumerable<UUID> sitIds)
    {
        bool sitInExport = Program.AoSitPlaying(exportAnims, false, sitIds);
        if (kind == "sit")
        {
            if (!sitInExport) return "the export holds no AO sit animation (the sit has not started playing, or it is not the one I think)";
            if (pelvisZ is double pz && size > 0 && pz > SitPelvisMaxFrac * size) return $"the render shows her pelvis {pz:0.00} m high: standing, not sitting";
        }
        else if (kind == "stand")
        {
            if (sitInExport) return "the export holds an AO sit animation but I think she stands";
            if (pelvisZ is double pz && size > 0 && pz < StandPelvisMinFrac * size) return $"the render shows her pelvis only {pz:0.00} m high: sitting, not standing";
        }
        return null;
    }
    // pure (tested): the pelvis height of the export's mesh.json (metres), null when unreadable
    internal static double? MeshPelvisZ(string meshJson)
    {
        try { var p = JsonDocument.Parse(meshJson).RootElement.GetProperty("pelvis"); return p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 3 ? p[2].GetDouble() : null; } catch { return null; }
    }
    // pure (tested): a hover fix this large (metres) needs a second, consistent render before it is posted
    internal static bool HoverFixNeedsConfirm(double gap) => Math.Abs(gap) > HoverFixMax;
    internal static bool HoverFixConfirmed(double gap1, double gap2) => Math.Abs(gap1 - gap2) <= HoverConfirmTol;
    // pure (tested): renders one hover check costs. Each HoverCheckRender call is ONE blender run of ONE image (the contact close-up, which REPLACES the wide
    // side view: look_scope.hovercheck_view). samples = the readings the check took (HoverSamples: stand, sit, kneel and seat all sample now); plus 1 when a
    // fix was applied (the re-render at the hover really in force is the verification) and 1 more for the confirm render of a large fix
    internal static int HoverCheckRenderCount(bool fixApplied, bool confirmRender = false, int samples = 1) => samples + (fixApplied ? 1 : 0) + (confirmRender ? 1 : 0);
    // ---- 2026-10-27 09:12 / 09:15 (David): she stood / sat at 217.8,74.5 INSIDE the Mirage bed's footprint (the bed's collision hull held her ~0.6 m above the floor);
    // the check saw gaps of +0.712 / +0.479 ("implausible") and did nothing. An implausible gap with her XY inside (or within HoverFurnitureNearM of) a known footprint
    // now means "get off the furniture": stand up if ground sitting, step to the nearest clear floor spot, re-run the check there. The hover is NEVER changed from an implausible render.
    internal enum HoverGapVerdict { Plausible, MoveClear, Unresolved }
    internal const float HoverFurnitureNearM = 0.5f;
    internal const double HoverClearAgainSec = 180;
    // pure (tested): what an implausible render gap means. movedRecently = she already stepped clear for this reason a moment ago (never loop)
    internal static HoverGapVerdict HoverGapDecision(double gap, Vector3 me, IReadOnlyList<FurnitureBox> boxes, bool movedRecently) =>
        PoseGapSane(gap) ? HoverGapVerdict.Plausible
        : !movedRecently && Program.InFurnitureMargin(me, boxes, HoverFurnitureNearM) != null ? HoverGapVerdict.MoveClear : HoverGapVerdict.Unresolved;
    // pure (tested): the clear floor spot to step to: the footprint helpers of the outfit-change flow (ClearStepPlan: inside a footprint, the seat's own stand_spot else a
    // computed spot, never across other furniture), else, within 0.5 m of one, the login walk's LoginJoinGoal ring (outside every footprint + body margin, straight line crosses no furniture)
    internal static (Vector3? to, string why) HoverClearTarget(Vector3 me, IReadOnlyList<FurnitureBox> boxes, IEnumerable<HomeSeatInfo> seats, Func<float, float, bool> blocked)
    {
        var plan = Program.ClearStepPlan(me, Program.NearestHomeSeat(me, seats), boxes, blocked);
        if (plan.Needed) return (plan.To, plan.Why);
        var g = Program.LoginJoinGoal(me, me, true, UUID.Zero, seats, boxes, blocked);
        return g.Kind == "spot" ? (g.To, "within 0.5 m of furniture; " + g.Why) : (null, g.Why);
    }
    DateTime hoverClearAt = DateTime.MinValue;
    // runs with poseGate held. Returns the retry reason when she moved (the request loop re-checks), null when unresolved (logged, hover unchanged)
    async Task<string> HoverGapOnFurniture(string kind, string key, double gap, string img)
    {
        var boxes = h.InPeronaut ? h.HomeFootprints() : new List<FurnitureBox>(); var me = h.Client.Self.SimPosition;
        bool recent = (DateTime.Now - hoverClearAt).TotalSeconds < HoverClearAgainSec;
        var v = HoverGapDecision(gap, me, boxes, recent);
        string Unres(string why) { var m = $"{key}: render gap {gap:+0.000;-0.000} is implausible (the calibration may be off for this pose, see PoseBiasFromPhoto): left UNRESOLVED, hover unchanged: {why} ({img})"; h.Log("posehover", m); hoverCheckResult = m; return null; }
        if (v == HoverGapVerdict.Plausible) return null;
        if (v == HoverGapVerdict.Unresolved) return Unres(recent ? "I already stepped to clear floor a moment ago and the gap is still implausible" : h.InPeronaut ? $"not on or within {HoverFurnitureNearM:0.0} m of a known furniture footprint (at {Program.P3(me)})" : "not in the mapped home region");
        var g = h.NavGridHere();
        Func<float, float, bool> blocked = g == null ? null : (x, y) => { if (!g.Contains(x, y)) return false; var (i, j) = g.IJ(x, y); return g.At(i, j) != 0; };
        var (to, why) = HoverClearTarget(me, boxes, h.LoadHomeSeats(), blocked);
        if (to is not Vector3 dest) return Unres($"at {Program.P3(me)} on / next to furniture but no clear floor spot found ({why})");
        h.Log("posehover", $"{key}: render gap {gap:+0.000;-0.000} is implausible and I am at {Program.P3(me)} on / next to '{Program.InFurnitureMargin(me, boxes, HoverFurnitureNearM)?.Name}': stepping to clear floor {Program.P3(dest)} ({why}) and re-checking there; hover unchanged");
        if (kind == "sit")
        {
            await h.IdleExplicitStand("hover clear floor");
            h.SuppressAutoSit(Program.IdleStandCooldownSec);   // she stays standing: no automatic re-sit
            if (h.AoSitReallyOn()) return Unres("could not stand up from the ground sit to step off the furniture");
        }
        using var cts = new CancellationTokenSource(Jitter.Of(TimeSpan.FromSeconds(40)));
        await h.StandOutLock.WaitAsync(cts.Token);
        try { await h.StandOutMoveTo("hover clear floor", h.Client.Self.SimPosition, dest, false, Program.InFurniture(me, boxes), cts.Token); }
        catch (OperationCanceledException) { h.Log("posehover", "hover clear floor: walk timed out"); }
        finally { h.StandOutLock.Release(); }
        hoverClearAt = DateTime.Now;
        h.Log("posehover", $"{key}: now at {Program.P3(h.Client.Self.SimPosition)} after stepping off the furniture; re-checking");
        return "stepped to clear floor after an implausible gap: re-checking";
    }

    // pure (tested): why a hovercheck render failed: the exit code + the last stderr line (a traceback's own summary line,
    // e.g. "TypeError: unsupported operand type(s) for -: 'NoneType' and 'float'"); no stderr -> the exit code alone
    internal static string HoverRenderFailReason(int exitCode, string stderr)
    {
        var last = (stderr ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return last == null ? $"render failed (exit {exitCode})" : $"render failed (exit {exitCode}): {last}";
    }
    // ONE render, ONE image. kind (stand|sit) only labels what the close-up frames
    async Task<(double? gap, string img)> HoverCheckRender(string exportDir, double size, double hover, string kind = null, bool seat = false, string[] parts = null, IReadOnlyDictionary<string, string> extraEnv = null)
    {
        var psi = new ProcessStartInfo(h.LookPython) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(h.LookPy); psi.ArgumentList.Add(exportDir); psi.ArgumentList.Add("hovercheck");
        foreach (var kv in seat ? SeatLookEnv(hover) : HoverCheckEnv(size, hover, parts, Program.SimHoverNow())) psi.Environment[kv.Key] = kv.Value;   // seat: her real seated placement plus the hover in force
        foreach (var kv in ContactEnv(seat ? "seat" : kind)) psi.Environment[kv.Key] = kv.Value;
        if (extraEnv != null) foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;
        using var pr = Process.Start(psi)!; var o = pr.StandardOutput.ReadToEndAsync(); var e = pr.StandardError.ReadToEndAsync();
        hoverLastRenderFail = null;
        if (!await Task.Run(() => pr.WaitForExit(180000))) { try { pr.Kill(); } catch { } return (null, "timed out"); }
        var text = await o; var err = await e;
        // 2026-12-11 (task 4): a crashed renderer (exit != 0) used to read as "no gap line": every sample null, "not settled:
        // 0 of 3 readings", and the request loop retried the identical deterministic crash on all 6 tries. It is loud now,
        // and the checks stop on hoverLastRenderFail instead of spending their remaining samples / tries on it.
        hoverLastRenderFail = pr.ExitCode != 0 ? HoverRenderFailReason(pr.ExitCode, err) : null;
        if (hoverLastRenderFail != null) h.Log("posehover", "hovercheck " + hoverLastRenderFail);
        hoverLastFloorMissing = !seat && HoverFloorMissing(text);
        hoverLastSupport = seat ? SeatAdjust.Parse(text) : null; hoverLastSeatText = seat ? text : null;   // what bears her weight on the furniture (SeatAdjust.cs)
        hoverLastPartGaps = seat ? new() : HoverCheckPartGaps(text);   // read by the check that made this render (under poseGate)
        return (seat ? SeatContactGap(text) : HoverCheckGap(text), text.Split('\n').FirstOrDefault(l => l.EndsWith(".jpg"))?.Trim() ?? "no image");
    }
    // pure (tested): is the form (android/human) known for certain? 2026-10-23 15:19: right after login the worn prims had no
    // names yet, AndroidWorn() read false and an android stand was saved as human|stand (and seeded ref|human|stand).
    // Certain = the outfit name says android, or every worn attachment's name has arrived (then AndroidWorn is real).
    internal static bool FormCertain(bool outfitSaysAndroid, int wornCount, int wornNamed) => outfitSaysAndroid || (wornCount > 0 && wornNamed == wornCount);
    internal bool FormCertainNow()
    {
        if (Program.IsAndroidOutfit(h.CurrentOutfit)) return true;
        try
        {
            var w = h.WornPrims().Where(p => h.Client.Self.IsSelfIn(h.Client.Network.CurrentSim, p.ParentID)).ToList();
            var unnamed = UnnamedWornToAsk(w.Select(p => (p.LocalID, p.Properties?.Name)), DateTime.Now, formAskedAt);
            if (unnamed.Length > 0) { foreach (var id in unnamed) formAskedAt[id] = DateTime.Now; try { h.Client.Objects.SelectObjects(h.Client.Network.CurrentSim, unnamed, true); } catch { } }
            return FormCertain(false, w.Count, w.Count(p => !string.IsNullOrEmpty(p.Properties?.Name)));
        }
        catch { return false; }
    }
    // 2026-10-31 14:34 login (#372): every stand check try said "form not known yet" for 40 s although all 12 attachments were on by +15 s: a worn
    // root whose properties (name) the sim never sent unasked stayed unnamed, and nothing asked for it. Now the check asks (ObjectSelect -> ObjectProperties)
    // for each unnamed worn root, at most once per FormAskEverySec, so the name arrives within a try or two.
    internal const double FormAskEverySec = 5;
    readonly Dictionary<uint, DateTime> formAskedAt = new();
    // pure (tested): the worn roots that have no name yet and were not asked for in the last FormAskEverySec
    internal static uint[] UnnamedWornToAsk(IEnumerable<(uint id, string name)> worn, DateTime now, IReadOnlyDictionary<uint, DateTime> askedAt) =>
        worn.Where(p => string.IsNullOrEmpty(p.name) && !(askedAt.TryGetValue(p.id, out var t) && (now - t).TotalSeconds < FormAskEverySec)).Select(p => p.id).ToArray();
    readonly SemaphoreSlim poseGate = new(1, 1);

    // ---- 2026-10-28: the render's pelvis height is evidence of sit vs stand (PoseEvidence.cs). Every scene export a check makes records it; `idle_pose verify` / status make one on purpose ----
    internal sealed record RenderPose(DateTime At, double? PelvisZ, double Size);
    volatile RenderPose lastRender;
    internal DateTime PostureChangedAt => hoverPostureAt;
    internal void NoteRender(double? pelvisZ, double size) => lastRender = new RenderPose(DateTime.Now, pelvisZ, size);
    // the fresh, decisive render call (sitting / standing) with a one-line description, else (null, why not)
    internal (PoseCall? call, string detail) RenderEvidenceNow()
    {
        var r = lastRender;
        if (r == null) return (null, "no render yet");
        if (!PoseEvidence.RenderFresh(r.At, DateTime.Now, hoverPostureAt)) return (null, $"last render {(DateTime.Now - r.At).TotalSeconds:F0} s ago is stale");
        var c = PoseEvidence.FromRender(r.PelvisZ, r.Size);
        return (c, r.PelvisZ is double pz ? $"render: pelvis {pz:0.00} m of {r.Size:0.00} m, {(DateTime.Now - r.At).TotalSeconds:F0} s ago" : "render: pelvis unreadable");
    }
    // one scene export (the mesher; no Blender run) just to read the posed pelvis; skipped when a hover check holds the gate (its export records the pelvis too)
    internal async Task<string> PoseProbe()
    {
        if (!h.LoggedIn) return "not logged in";
        if (!await poseGate.WaitAsync(0)) return "a hover check is running (it records the pelvis too)";
        try
        {
            var ex = await h.SceneExport(new[] { "export", "4", "noenv" });
            var scene = ex.Split('\n').Last();
            if (!scene.EndsWith("scene.json")) { h.Log("posehover", "pose probe: export failed: " + ex); return "export failed"; }
            double size = h.SelfAv()?.Scale.Z ?? 0; double? pz = null;
            try { pz = MeshPelvisZ(File.ReadAllText(Path.Combine(Path.GetDirectoryName(scene)!, "mesh.json"))); } catch { }
            NoteRender(pz, size);
            return $"pelvis {(pz is double v ? v.ToString("0.00") : "?")} m";
        }
        catch (Exception ex) { return "probe error: " + ex.GetBaseException().Message; }
        finally { poseGate.Release(); }
    }
    // pure (tested): the loud line when a hover check gives up; a pose that is not rendered as expected must never end as a silent stop
    internal static string HoverGiveUpText(string why, int attempts, string lastRetry) =>
        lastRetry != null && lastRetry.StartsWith("pose not rendered", StringComparison.Ordinal)
            ? $"HOVER CHECK GAVE UP, hover NOT verified: {why}: after {attempts} tries the render does not show the pose I think she is in ({lastRetry}); nothing was changed; look at her and say what you see"
            : $"{why}: gave up after {attempts} tries ({lastRetry})";
    internal volatile string HoverGaveUp = null; internal DateTime HoverGaveUpAt = DateTime.MinValue;

    internal static string PoseHoverKey(bool android, string anim) => (android ? "android|" : "human|") + (anim ?? "").Trim();

    // ---- when a visual hover check is requested ----
    // pure (tested): the posture from the AO's own anim_list: "seat" (on an object), "sit" (an AO/built-in ground sit playing), else "stand"
    // 2026-10-26: "unknown" = an AO animation that is in neither the sit nor the stand list plays (2941ee1d kept her kneeling while the status said standing):
    // never treated as a stand, so no hover check runs on it
    internal static string HoverPostureKind(bool aoSitPlaying, bool seatedOnObject, bool unclassifiedAoAnim = false) => seatedOnObject ? "seat" : aoSitPlaying ? "sit" : unclassifiedAoAnim ? "unknown" : "stand";
    // pure (tested): a sit or a stand that follows a different posture (login = unknown) wants a check; a stand->stand AO rotation, or sitting on an object, does not
    /// <summary>Pure (tested): did this check attempt really measure (so it starts the cooldown)? Not when it stopped on a precondition before any render.
    /// 2026-10-31 12:52 login: try 1 stopped on "form not known yet" yet set the cooldown, so tries 3-5 waited on "another check ran a moment ago" and it gave up.</summary>
    /// <summary>Pure (tested): an automatic request is covered when a check FINISHED on this same pose within the cooldown (12:52 / 13:13 logins: the stand request
    /// retried "another check ran a moment ago" until it gave up, though the region check had just measured that stand).</summary>
    internal static bool HoverCovered(bool manual, string pose, string lastCheckedPose, double sinceDoneSec) =>
        !manual && pose != null && string.Equals(pose, lastCheckedPose, StringComparison.OrdinalIgnoreCase) && sinceDoneSec < HoverCheckCooldownSec;
    internal static bool HoverRunCounts(string retry) => retry == null
        || !(retry.StartsWith("not in that pose", StringComparison.Ordinal) || retry.StartsWith("form not known", StringComparison.Ordinal) || retry.StartsWith("floor not loaded", StringComparison.Ordinal) || retry.StartsWith("a check is already running", StringComparison.Ordinal));
    internal static bool HoverCheckWantedOnPosture(string prev, string now) => now is "sit" or "stand" && prev != now;
    internal const int HoverCheckMaxTries = 6, HoverCheckRetryMs = 8000, HoverCheckSettleSec = 3, HoverCheckCooldownSec = 30;
    // pure (tested): may the check run now? (true, null) = go; (false, reason) = wait and retry; (false, "skip: ...") = never for this request
    internal static (bool go, string why) HoverCheckReady(string nowKind, float speed, bool leashed, bool following, bool poseBusy, double settledSec, double sinceLastRunSec, bool manual, bool poseChanged = false)
    {
        if (nowKind == "seat") return (false, "skip: sitting on an object (the normal hover is restored there)");
        if (nowKind == "unknown") return (false, "unclassified AO animation playing (may be a sit): not a stand, no check");
        if (leashed) return (false, "leashed");
        if (following || speed >= 0.1f) return (false, "moving");
        if (poseBusy) return (false, "a pose is being entered or left");
        if (settledSec < HoverCheckSettleSec) return (false, "posture changed a moment ago");
        if (!manual && !poseChanged && sinceLastRunSec < HoverCheckCooldownSec) return (false, "another check ran a moment ago");   // an automatic pose change is always remeasured, never held back by the cooldown   // an automatic pose change is always remeasured, never held back by the cooldown
        return (true, null);
    }
    // 2026-10-31 20:17 (David's photo): she sat (cutie -> VAMOSITG23) still at the kneel's 0.087 and floated ~20 cm for the 10 s the
    // visual check took. The hover each pose's check VERIFIED this session (contact confirmed in a render) is kept here, in memory
    // (pose-hover-verified.json, measurements only, never a bias) and applied the moment that pose starts; a pose never verified starts
    // from the last verified hover of the same kind (sit / kneel / stand); the check then refines it. Nothing is hardcoded.
    internal static readonly string VerifiedPoseHoverFile = Program.Env("GT_POSE_HOVER_VERIFIED", "/workspace/secondlife/pose-hover-verified.json");
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> VerifiedPoseHover = LoadVerifiedPoseHover(VerifiedPoseHoverFile);
    static System.Collections.Concurrent.ConcurrentDictionary<string, double> LoadVerifiedPoseHover(string f)
    {
        try { return new(JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(f)) ?? new()); } catch { return new(); }
    }
    void NoteVerifiedPoseHover(string key, string kind, double v)
    {
        VerifiedPoseHover[key] = v; VerifiedPoseHover["kind|" + key.Split('|')[0] + "|" + kind] = v;
        try { var tmp = VerifiedPoseHoverFile + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(new SortedDictionary<string, double>(VerifiedPoseHover), new JsonSerializerOptions { WriteIndented = true })); File.Move(tmp, VerifiedPoseHoverFile, true); }
        catch (Exception ex) { h.Log("posehover", "verified pose hover not saved: " + ex.GetBaseException().Message); }
    }
    // 2026-11-11 11:02 (David watched, android|VAMOSITG25): the visual check measured a +0.288 m render gap at hover -0.063,
    // posted -0.351 (clamped to ±0.4, under GroundSitGapMax 0.45) and "confirmed" contact at gap -0.002 from a nearly black
    // 5 KB close-up. His Firestorm view already had her on / sunk into the floor. The renderer's ground-sit placement sits
    // ~0.29 m higher than the viewer; agreeing samples only prove the renderer is consistent with itself. pose-hover.json
    // still holds the last accepted value android|VAMOSITG25 = 0.022 (ignored since the bias removal). The check also wrote
    // -0.351 into pose-hover-verified.json (and kind|android|sit), which must not be re-applied.
    internal const double VerifiedSitHoverMin = -0.20, VerifiedSitHoverMax = 0.15;
    internal const double VerifiedPoseHoverDeltaMax = 0.12;   // same threshold as HoverFixMax: larger jumps need David, not a self-consistent render
    internal static readonly string LegacyPoseHoverFile = Program.Env("GT_POSE_HOVER", "/workspace/secondlife/pose-hover.json");
    // pure (tested): a stored or proposed hover a sit / kneel may keep. -0.351 is outside; the previously accepted android sits live around -0.10..0.02
    internal static bool VerifiedHoverPlausible(string kind, double v) =>
        kind is "sit" or "kneel" ? v >= VerifiedSitHoverMin && v <= VerifiedSitHoverMax : Math.Abs(v) <= 0.25;
    // pure (tested): trusted hover for this pose: a plausible per-pose verified value, else a plausible same-form kind value, else a legacy pose-hover.json entry (non-bias keys)
    internal static double? TrustedPoseHover(string key, string kind, IReadOnlyDictionary<string, double> verified, IReadOnlyDictionary<string, double> legacy = null)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (verified != null && verified.TryGetValue(key, out var v) && VerifiedHoverPlausible(kind, v)) return v;
        var kindKey = "kind|" + key.Split('|')[0] + "|" + kind;
        if (verified != null && verified.TryGetValue(kindKey, out v) && VerifiedHoverPlausible(kind, v)) return v;
        if (legacy != null && legacy.TryGetValue(key, out v) && VerifiedHoverPlausible(kind, v)) return v;
        return null;
    }
    // pure (tested): drop bias| / ref| calibration keys left in pose-hover.json
    internal static Dictionary<string, double> LegacyPoseHoverValues(IReadOnlyDictionary<string, double> nums)
    {
        var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (nums == null) return d;
        foreach (var kv in nums)
            if (!kv.Key.StartsWith("bias|", StringComparison.OrdinalIgnoreCase) && !kv.Key.StartsWith("ref|", StringComparison.OrdinalIgnoreCase))
                d[kv.Key] = kv.Value;
        return d;
    }
    internal static Dictionary<string, double> LoadLegacyPoseHover()
    {
        try { return File.Exists(LegacyPoseHoverFile) ? LegacyPoseHoverValues(JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(LegacyPoseHoverFile))) : new(); }
        catch { return new(); }
    }
    // pure (tested): do not apply a visual-check result that disagrees strongly with the stored value, or that is itself implausible, without David
    internal static string VerifiedPoseHoverBlock(string key, string kind, double target, IReadOnlyDictionary<string, double> verified, IReadOnlyDictionary<string, double> legacy = null)
    {
        if (TrustedPoseHover(key, kind, verified, legacy) is double sv)
            return Math.Abs(target - sv) > VerifiedPoseHoverDeltaMax
                ? $"the render asks for {target:+0.000;-0.000} but {key}'s verified hover is {sv:+0.000;-0.000} ({Math.Abs(target - sv) * 100:0.0} cm apart, over {VerifiedPoseHoverDeltaMax * 100:0} cm): the render is not trusted (a ground-sit close-up can agree with itself while Firestorm already has her on the floor); kept {sv:+0.000;-0.000}, nothing applied; needs a visual check from David before a new value is saved"
                : null;
        return VerifiedHoverPlausible(kind, target) ? null
            : $"the render asks for {target:+0.000;-0.000} which is implausible for a {kind} (outside {VerifiedSitHoverMin:+0.00;-0.00}..{VerifiedSitHoverMax:+0.00;-0.00}): nothing applied; needs a visual check from David";
    }
    // pure (tested): the hover to apply at once on a switch to `key` (its own verified value, else the kind's, else a legacy accepted value); implausible stored values (e.g. a bad -0.351 written today) are skipped
    internal static double? EarlyPoseHover(string key, string kind, IReadOnlyDictionary<string, double> verified, double? inForce, IReadOnlyDictionary<string, double> legacy = null)
    {
        if (TrustedPoseHover(key, kind, verified, legacy) is not double v) return null;
        return inForce is double f && Math.Abs(f - v) <= 0.002 ? null : v;
    }
    // on a pose switch: wait (up to waitMs) for the new pose to show, then post its verified hover before the visual check runs
    async Task EarlyHoverOnSwitch(string why, int waitMs)
    {
        try
        {
            var t0 = DateTime.Now;
            while ((DateTime.Now - t0).TotalMilliseconds < waitMs)
            {
                var (kind, pose) = PoseNow();
                if (kind is "stand" or "sit" or "kneel" && PoseChangedSinceCheck(hoverLastCheckedPose, pose) && FormCertainNow())
                {
                    var key = PoseHoverKey(h.AndroidFormNow(), pose);
                    var (eff, _) = await h.EffectiveHoverFresh();
                    if (EarlyPoseHover(key, kind, VerifiedPoseHover, eff, LoadLegacyPoseHover()) is double v)
                    { var (_, info) = await h.PostHover(v, $"pose switch ({why}): {key} verified hover applied before the check"); h.Log("posehover", $"{key}: switch: verified hover {v:0.000} applied at once (was {(eff is double e ? e.ToString("0.000") : "?")}): {info}"); }
                    return;
                }
                await Task.Delay(Jitter.Of(250));
            }
        }
        catch (Exception ex) { h.Log("posehover", "early hover on switch: " + ex.GetBaseException().Message); }
    }
    long hoverReqSeq; string hoverPosture; DateTime hoverPostureAt = DateTime.MinValue, hoverCheckLastRun = DateTime.MinValue;
    // from every own-animation packet and the idle tick: note the posture; a sit or stand after another posture requests ONE check
    internal void HoverPostureNote(IEnumerable<UUID> playing, bool seatedOnObject)
    {
        playing = playing.ToList();
        var now = HoverPostureKind(h.AoForceSitOn(playing, seatedOnObject), seatedOnObject, !seatedOnObject && h.AoUnclassifiedNow(playing).Count > 0);
        var prev = Interlocked.Exchange(ref hoverPosture, now);
        if (prev == now) return;
        hoverPostureAt = DateTime.Now;
        if (HoverCheckWantedOnPosture(prev, now)) _ = HoverCheckRequest(now, 4000);
    }
    // schedule ONE check (why: sit, stand, region or manual). A newer request replaces an older pending one; blocked states retry a few times, then give up.
    // returns the task that ends with the check's one-line result (what a manual `hover check` waits for and returns)
    internal volatile string hoverCheckResult = "";
    // when a check last FINISHED (measured and fixed / confirmed, or ended with its own final "nothing to do" result); the login walk waits for one after login (LoginJoin.cs)
    internal DateTime hoverCheckDoneAt = DateTime.MinValue;
    internal Task<string> HoverCheckRequest(string why, int delayMs = 4000)
    {
        if (Program.Env("GT_POSE_HOVER_CHECK", "on") == "off") return Task.FromResult("hover check is off (GT_POSE_HOVER_CHECK=off)");
        if (Program.HoverCheckSkippedForIdleSit(why))
        { h.Log("posehover", $"visual hover check skipped ({why}): idle sit, hover not auto-adjusted"); return Task.FromResult("skipped: idle sit"); }
        long id = Interlocked.Increment(ref hoverReqSeq);
        h.Log("posehover", $"visual hover check requested ({why}), in {delayMs / 1000.0:0.#} s");
        if (why != "manual") _ = EarlyHoverOnSwitch(why, Math.Max(delayMs, 3000));
        return Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Jitter.Of(delayMs));
                if (why == "manual" && h.Client.Self.SittingOn != 0) return await SeatContactCheck();   // on furniture: report the hips-to-seat gap, leave the hover alone
                for (int attempt = 1; ; attempt++)
                {
                    if (Interlocked.Read(ref hoverReqSeq) != id) return "replaced by a newer hover check request";   // a newer request replaced this one
                    if (!h.LoggedIn) return "not logged in";
                    var (kind, pose) = PoseNow(); var sitting = h.Client.Self.SittingOn != 0;
                    if (!sitting && HoverCovered(why == "manual", pose, hoverLastCheckedPose, (DateTime.Now - hoverCheckDoneAt).TotalSeconds))
                    { var cv = $"{why}: covered: {pose} was checked {(DateTime.Now - hoverCheckDoneAt).TotalSeconds:F0} s ago"; h.Log("posehover", cv); return cv; }
                    var (go, block) = HoverCheckReady(sitting ? "seat" : kind, h.Client.Self.Velocity.Length(), h.IdleLeashedNow(), h.Following, h.IdleBusy,
                                                      (DateTime.Now - hoverPostureAt).TotalSeconds, (DateTime.Now - hoverCheckLastRun).TotalSeconds, why == "manual", PoseChangedSinceCheck(hoverLastCheckedPose, pose));
                    string retry = block;
                    if (go)
                    {
                        var prevRun = hoverCheckLastRun; hoverCheckLastRun = DateTime.Now;   // cooldown stamp before the run: a failed check cannot loop (undone below when nothing was measured)
                        retry = await PoseHoverCheck(kind, pose, why);
                        if (!HoverRunCounts(retry)) hoverCheckLastRun = prevRun;   // a check that never measured (form unknown, wrong pose) must not start the cooldown
                        if (retry == null) { hoverCheckDoneAt = DateTime.Now; HoverGaveUp = null; return hoverCheckResult; }
                    }
                    else if (block.StartsWith("skip:")) { h.Log("posehover", $"{why}: {block}"); return $"{why}: {block}"; }
                    if (attempt >= HoverCheckMaxTries)
                    {
                        var gu = HoverGiveUpText(why, attempt, retry); h.Log("posehover", gu);
                        if (retry != null && retry.StartsWith("pose not rendered", StringComparison.Ordinal)) { hoverCheckResult = gu; HoverGaveUp = gu; HoverGaveUpAt = DateTime.Now; }
                        return gu;
                    }
                    h.Log("posehover", $"{why}: waiting ({retry}); try {attempt + 1}/{HoverCheckMaxTries} in {HoverCheckRetryMs / 1000} s");
                    await Task.Delay(Jitter.Of(HoverCheckRetryMs));
                }
            }
            catch (Exception ex) { h.Log("posehover", $"{why}: {ex.GetBaseException().Message}"); return $"{why}: error {ex.GetBaseException().Message}"; }
        });
    }
    // is she still in that pose? (a check must never act on a pose she has left). The AO's anim_list decides sit vs stand, never the sim.
    bool PoseStill(string kind, string pose) => h.Client.Self.SittingOn == 0 && (kind == "kneel"
        ? KneelStill(h.IdlePosed, pose, h.Client.Self.Velocity.Length())
        : kind == "sit"
        ? h.AoSitReallyOn() && (pose == "sit" || string.Equals(h.AoSitCurrentName, pose, StringComparison.OrdinalIgnoreCase))
        : kind == "stand" && h.IdlePosed == null && h.Client.Self.Velocity.Length() < 0.1f && !h.LeashActive && !h.AoForceSitOn(h.SelfAnims(), false) && h.AoUnclassifiedNow().Count == 0);
    // the pose she is really in (the AO decides sit vs stand, not the sim): (kind, pose name)
    // 2026-10-31 (David: "your automatic hover height check when you sit or change sits is not working"): the collar kneel / sit poses (nadu, kneel, tower...)
    // are not AO animations, so PoseNow said "stand" and no visual check was ever requested for them (only AutoHover's capsule estimate, observe-only).
    // A collar pose is now its own kind "kneel" (pose = the collar pose name): checked on entry and on every change, never mistaken for a stand.
    internal (string kind, string pose) PoseNow() => PoseKindNow(h.IdlePosed, h.Client.Self.SittingOn != 0, h.AoSitReallyOn(), h.AoSitCurrentName, h.AoUnclassifiedNow().Count > 0);
    /// <summary>Pure (tested): the pose she is in: a collar pose = ("kneel", its name); an AO sit = ("sit", name); an unclassified AO animation = unknown; else stand.</summary>
    internal static (string kind, string pose) PoseKindNow(Program.IdlePoseState posed, bool seated, bool aoSit, string aoSitName, bool unclassified)
        => posed is { kind: "collar" } && !seated ? ("kneel", posed.pose) : aoSit ? ("sit", aoSitName ?? "sit") : unclassified ? ("unknown", "unknown") : ("stand", "stand");
    /// <summary>Pure (tested): still in the collar pose the check was started for?</summary>
    internal static bool KneelStill(Program.IdlePoseState posed, string pose, float speed) => posed is { kind: "collar" } && string.Equals(posed.pose, pose, StringComparison.OrdinalIgnoreCase) && speed < 0.1f;

    // SeatAdjust.cs: ONE seated render; the weight-bearing reading (null = export failed / not seated / a check is running) and the close-up path
    // retake after a failed quality gate: 0 = the close-up; 1 = GT_SUPPORT_WIDE=1 (the bearing parts AND the surface under them in frame, level from the
    // side, camera at most 1 m from her); 2 = the same from the opposite side (GT_RETAKE_TURN=180), for a retake that was still too dark
    internal async Task<(SeatAdjust.SupportReading r, string img, string why, SeatAdjust.Quality q)> SupportRender(int retake = 0)
    {
        if (!h.LoggedIn || h.Client.Self.SittingOn == 0) return (null, null, "not sitting on an object", null);
        if (!await poseGate.WaitAsync(0)) return (null, null, "a check is already running", null);
        try
        {
            // 2026-11-03 (David): a seat nudge and its SAVE rode on ONE reading, and one fixed position on the Lalou sofa read +0.043, +0.021 and +0.019 m
            // with nothing moving. Now HoverSamples fresh exports + renders and the reading nearest their median is the one acted on (SeatAdjust.SampleMedian,
            // the stand check's outlier rule); readings that do not agree give no reading at all, so nothing is pressed. The returned image and quality are
            // that same reading's own render: the gate must judge the frame the gap came from.
            var readings = new List<SeatAdjust.SupportReading>(); var qs = new List<SeatAdjust.Quality>(); var imgs = new List<string>(); string bad = null;
            var hover = await Program.HoverForSeatRender();
            for (int si = 0; si < HoverSamples; si++)
            {
                if (si > 0) await Task.Delay(Jitter.Of(HoverSampleGapMs));
                var ex = await h.SceneExport(new[] { "export", "4", "noenv" });
                var scene = ex.Split('\n').Last();
                if (!scene.EndsWith("scene.json")) { bad ??= $"sample {si + 1}: export failed"; continue; }
                if (h.Client.Self.SittingOn == 0) return (null, null, "no longer sitting", null);
                hoverLastSupport = null; hoverLastSeatText = null;
                var (_, img) = await HoverCheckRender(Path.GetDirectoryName(scene)!, 0, hover, "seat", seat: true, extraEnv: SeatAdjust.RetakeEnv(retake));
                if (hoverLastRenderFail is string prf) return (null, img, prf, null);   // a crashed renderer will not heal by resampling
                var text = (hoverLastSeatText ?? "") + "\n" + await RenderQualityText(img);
                readings.Add(hoverLastSupport); qs.Add(SeatAdjust.ParseQuality(text)); imgs.Add(img);
                if (hoverLastSupport == null) bad ??= "the render printed no support line";
            }
            var (ri, med, whyNot) = SeatAdjust.SampleMedian(readings, HoverSamples);
            hoverLastSupport = ri >= 0 ? readings[ri] with { Gap = med } : null;   // the median drives the nudge; kind / parts / quality stay that sample's own
            if (ri >= 0) return (hoverLastSupport, imgs[ri], null, qs[ri]);
            return (null, imgs.LastOrDefault(), $"not settled: {whyNot}{(bad != null ? $"; {bad}" : "")}", qs.LastOrDefault());
        }
        finally { poseGate.Release(); }
    }
    // vision/render_quality.py: the exposure of the close-up (overexposed / dark share)
    async Task<string> RenderQualityText(string img)
    {
        try
        {
            if (img == null || !File.Exists(img)) return "";
            var psi = new ProcessStartInfo(h.LookPython) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(h.LookPy)!, "render_quality.py")); psi.ArgumentList.Add(img);
            using var pr = Process.Start(psi)!; var o = pr.StandardOutput.ReadToEndAsync(); var e = pr.StandardError.ReadToEndAsync();
            if (!await Task.Run(() => pr.WaitForExit(30000))) { try { pr.Kill(); } catch { } return ""; }
            await e; return await o;
        }
        catch { return ""; }
    }

    // seated on an object (2026-10-26, David: "when you're sitting, you should be checking your hips, not your feet"): HoverSamples renders of the hips
    // against the seat and the median of their agreeing gaps (2026-11-03: at one fixed position the same check read +0.043, +0.021 and +0.019 m with
    // nothing moving); reports the gap and the close-up path; changes nothing (the AO, the hover and the furniture stay as they are)
    async Task<string> SeatContactCheck()
    {
        if (!h.LoggedIn || h.Client.Self.SittingOn == 0) return "seat check: not sitting on an object";
        if (Program.SeatObjectVisible(h.Client) == false)
            return "seat check: " + SeatCheckVerdict(null, seatVisible: false);
        if (!await poseGate.WaitAsync(0)) return "seat check: a check is already running";
        try
        {
            // its own sampled loop rather than SupportRender: this check reads the hips-to-seat gap, which the renderer prints even on furniture where
            // the weight-bearing classification prints no support line at all (the BackBone sink) and SupportRender calls that "no reading"
            var gaps = new List<double?>(); var imgs = new List<string>(); string bad = null; var hover = await Program.HoverForSeatRender();
            for (int si = 0; si < HoverSamples; si++)
            {
                if (si > 0) await Task.Delay(Jitter.Of(HoverSampleGapMs));
                var ex = await h.SceneExport(new[] { "export", "4", "noenv" });
                var scene = ex.Split('\n').Last();
                if (!scene.EndsWith("scene.json")) { bad ??= $"sample {si + 1}: export failed"; h.Log("posehover", $"seat check: sample export {si + 1} failed: {ex}"); continue; }
                if (h.Client.Self.SittingOn == 0) return "seat check: she is no longer sitting on an object";
                var (gap, img) = await HoverCheckRender(Path.GetDirectoryName(scene)!, 0, hover, "seat", seat: true);
                if (hoverLastRenderFail is string srf) { var msg = $"seat: NOT measured: {srf}; nothing changed"; h.Log("posehover", msg); hoverCheckResult = msg; return msg; }
                gaps.Add(gap); imgs.Add(img);
            }
            var (med, sampleWhy) = HoverSampleMedian(gaps, HoverSamples);
            int bi = 0; if (med is double mv) for (int i = 0; i < gaps.Count; i++) if (gaps[i] is double gi && Math.Abs(gi - mv) < Math.Abs((gaps[bi] ?? double.MaxValue) - mv)) bi = i;
            var img1 = imgs.Count > 0 ? imgs[Math.Min(bi, imgs.Count - 1)] : "no image";
            var r = med is double m
                ? $"seat: {SeatCheckVerdict(m)}; hover left alone; renders {gaps.Count}; samples {HoverSamplesText(gaps)} -> median {m:+0.000;-0.000} ({sampleWhy}); close-up of {HoverContactLabel("seat")}: {img1}"
                : $"seat: NOT measured: {sampleWhy}{(bad != null ? $"; {bad}" : "")}; nothing changed, try again; renders {gaps.Count}; samples {HoverSamplesText(gaps)}; close-up of {HoverContactLabel("seat")}: {img1}";
            h.Log("posehover", r); hoverCheckResult = r; return r;
        }
        finally { poseGate.Release(); }
    }

    internal const int HoverSamples = 3, HoverSampleGapMs = 1500;
    internal const double HoverSampleSpreadMax = 0.03, StandSettleSec = 10;
    /// <summary>Pure (tested): a stand check waits StandSettleSec after the feet fit is verified (the export lagged the foot pose: 17:33 read -0.169 at -0.08).</summary>
    internal static string StandSettleBlock(double sinceFeetVerifiedSec)
        => sinceFeetVerifiedSec < StandSettleSec ? $"feet verified {Math.Max(0, sinceFeetVerifiedSec):0} s ago: waiting {StandSettleSec:0} s for the foot pose and bake to settle" : null;
    /// <summary>Pure (tested): the median gap of the samples, outliers (> HoverSampleSpreadMax from the median) dropped; null = not settled
    /// (fewer than `need` readings, or fewer than two that agree, or the agreeing ones still spread more than HoverSampleSpreadMax).</summary>
    internal static (double? median, string why) HoverSampleMedian(IReadOnlyList<double?> samples, int need)
    {
        var v = samples.Where(x => x.HasValue).Select(x => x!.Value).OrderBy(x => x).ToList();
        if (v.Count < need) return (null, $"{v.Count} of {need} readings");
        if (need <= 1) return (v[v.Count / 2], "one reading");
        double Med(List<double> a) => a.Count % 2 == 1 ? a[a.Count / 2] : (a[a.Count / 2 - 1] + a[a.Count / 2]) / 2;
        double m = Med(v); var keep = v.Where(x => Math.Abs(x - m) <= HoverSampleSpreadMax).ToList();
        if (keep.Count < 2) return (null, $"readings disagree ({string.Join(", ", v.Select(x => x.ToString("+0.000;-0.000", CultureInfo.InvariantCulture)))})");
        if (keep.Max() - keep.Min() > HoverSampleSpreadMax) return (null, $"agreeing readings still spread {keep.Max() - keep.Min():0.000} m");
        int dropped = v.Count - keep.Count;
        return (Math.Round(Med(keep), 4), dropped == 0 ? "all agree" : $"{dropped} outlier(s) dropped");
    }
    internal static string HoverSamplesText(IReadOnlyList<double?> s) => string.Join(", ", s.Select(x => x is double d ? d.ToString("+0.000;-0.000", CultureInfo.InvariantCulture) : "none"));

    /// <summary>Pure (tested): why a STAND hover check must not measure / fix / save now, or null. fwStart / fwNow = the foot pose the worn footwear
    /// calls for at the start of the check and now; verified = the foot pose whose fit FeetAuto verified since the last login or footwear change.</summary>
    internal static string StandFeetBlock(string fwStart, string fwNow, string verified)
        => fwStart == null || fwNow == null ? "footwear not known yet"
         : !string.Equals(fwStart, fwNow, StringComparison.OrdinalIgnoreCase) ? $"footwear changed during the check ({fwStart} -> {fwNow})"
         : !string.Equals(verified, fwNow, StringComparison.OrdinalIgnoreCase) ? $"feet pose {fwNow} not verified yet (verified: {verified ?? "none"})"
         : null;

    /// <summary>Pure (tested): may a manual `hover apply` change the hover now? Not while sitting, ground sitting or kneeling (the sit hover the
    /// check set for that pose stays) unless forced. 2026-10-31 17:19: a manual stand value 0.012 replaced her ground-sit hover -0.131.</summary>
    internal static string HoverApplyBlock(string kind, bool seated, bool force)
        => force || (!seated && kind == "stand") ? null : $"hover apply refused: she is {(seated ? "seated on an object" : kind == "sit" ? "sitting" : kind == "kneel" ? "kneeling" : "in an unknown pose")}, and a manual value would replace the sit hover; add 'force' to apply it anyway";

    // the visual check: null = finished (checked, or nothing to do); a string = not now, retry (the reason)
    async Task<string> PoseHoverCheck(string kind, string pose, string requestWhy = null)
    {
        if (!h.LoggedIn || !PoseStill(kind, pose)) return "not in that pose";
        if (!FormCertainNow()) return "form not known yet (attachments still loading)";
        bool android = h.AndroidFormNow(); var key = PoseHoverKey(android, pose);
        double pin = h.PinnedHover();
        // 2026-10-31 17:16 (David: "your hover check broke your good hover height"): the login stand check measured while the Moca boots' foot pose (f3) was
        // still unpressed (feet read f1, the f3 press landed 2 s later), fixed to -0.25 off that render and saved it for f3; she stood 0.25 m sunk.
        // A stand check now waits until the foot pose for the footwear worn is VERIFIED, and gives up if the footwear changes during the check.
        string fw0 = kind == "stand" ? Program.FootwearKeyNow() : null;
        if (kind == "stand" && StandFeetBlock(fw0, fw0, Program.feetSvc.VerifiedFeet) is string fb0) return fb0;
        if (kind == "stand" && StandSettleBlock((DateTime.Now - Program.feetSvc.VerifiedFeetAt).TotalSeconds) is string sb0) return sb0;
        if (!await poseGate.WaitAsync(0)) return "a check is already running";
        try
        {
            var sw = Stopwatch.StartNew();
            var ex = await h.SceneExport(new[] { "export", "4", "noenv" });
            var scene = ex.Split('\n').Last();
            if (!scene.EndsWith("scene.json")) { h.Log("posehover", $"{key}: export failed: {ex}"); return null; }
            var dir = Path.GetDirectoryName(scene)!;
            // 2026-10-23 17:15 (David "Fix it"): the check is the hover-check RENDER: look.py hovercheck = her real placement
            // (agent z - size/2 + hover - posture bias, never snapped to the floor) over the scene's own floor, seen level from
            // her side at the contact; it prints the gap of her lowest vertex above that floor. Nudge by the gap, then render
            // again to confirm. Private: the images are never sent to David. The result is applied now and NOT remembered.
            if (!PoseStill(kind, pose)) { h.Log("posehover", $"{key}: pose changed while exporting; skipped"); return null; }
            // 2026-10-26: the hover IN FORCE (AgentPreferences, what David's viewer applies), read fresh. Our own appearance value stayed 0 after a
            // POST, so every re-render drew her at 0 and "contact confirmed" was arithmetic (David: sunk below the ground at the "confirmed" -0.186)
            var (effHov, effSrc) = await h.EffectiveHoverFresh();
            double hov = effHov ?? pin, size = h.SelfAv()?.Scale.Z ?? 0;
            if (size < 1) { h.Log("posehover", $"{key}: agent size unknown; skipped"); return null; }
            string[] parts = null;   // which body parts support her in this pose (data: names only, never numbers); unlisted ground sit: hips + thighs (never the shoes)
            // 2026-10-31 (David: same boots, same floor, -0.25 / -0.001 / 0.089 / 0.091 vs the right 0.012): ONE render of ONE export drove each fix, and the
            // "verification" re-rendered the SAME export at the new hover, so it always read gap 0 (arithmetic). Now: HoverSamples fresh exports + renders,
            // the median of the agreeing ones drives the fix, a spread over HoverSampleSpreadMax = not settled (nothing changed, retry), and the verification
            // after a fix is a NEW export.
            var samples = new List<double?>(); (double? g, string img, Dictionary<string, double> pg, string dir)? rep = null; var all = new List<(double? g, string img, Dictionary<string, double> pg, string dir)>();
            for (int si = 0; si < HoverSamples; si++)
            {
                if (si > 0)
                {
                    await Task.Delay(Jitter.Of(HoverSampleGapMs));
                    if (!PoseStill(kind, pose)) { h.Log("posehover", $"{key}: pose changed between samples; skipped"); return null; }
                    var exn = await h.SceneExport(new[] { "export", "4", "noenv" }); var sn = exn.Split('\n').Last();
                    if (!sn.EndsWith("scene.json")) { h.Log("posehover", $"{key}: sample export {si + 1} failed: {exn}"); continue; }
                    dir = Path.GetDirectoryName(sn)!;
                }
                var (gs, imgs) = await HoverCheckRender(dir, size, hov, kind, parts: parts);
                if (hoverLastRenderFail is string rf) { var m = $"{key}: {rf}; nothing changed"; h.Log("posehover", m); hoverCheckResult = m; return null; }   // a crashed renderer will not heal by resampling or retrying: give up with its reason
                var pgs = hoverLastPartGaps; double? bs = gs is double gv ? (parts == null ? gv : SupportGap(parts, pgs) ?? gv) : null;
                samples.Add(bs); all.Add((gs, imgs, pgs, dir));
            }
            // 2026-11-03 (David: "seat checks need the same 3-sample median as the standing ones"): a seat / kneel check took ONE render and one
            // reading drove the fix; on the Lalou sofa one fixed position read +0.043, +0.021 and +0.019 m with nothing moving. Every posture now
            // takes HoverSamples fresh exports and uses the median of the agreeing ones (HoverSampleMedian drops an outlier; a spread over
            // HoverSampleSpreadMax is "not settled" and changes nothing)
            var (med, sampleWhy) = HoverSampleMedian(samples, HoverSamples);
            if (med is not double medv) { var m0 = $"{key}: not settled: {sampleWhy}; nothing changed, retry"; h.Log("posehover", m0); hoverCheckResult = m0; return "not settled: " + sampleWhy; }
            { int bi = 0; double bd = double.MaxValue; for (int i = 0; i < samples.Count; i++) if (samples[i] is double sv && Math.Abs(sv - medv) < bd) { bd = Math.Abs(sv - medv); bi = i; } rep = all[bi]; }
            h.Log("posehover", $"{key}: {samples.Count} samples at {hov:0.000}: {HoverSamplesText(samples)} -> median {medv:+0.000;-0.000} ({sampleWhy}; sim appearance hover {Program.SimHoverNow():0.000} taken out of agent z {h.Client.Self.SimPosition.Z:0.000})");
            hoverLastPartGaps = rep.Value.pg; dir = rep.Value.dir;
            var (g1, img1) = (rep.Value.g, rep.Value.img);   // render 1: the representative contact close-up (the sample nearest the median)
            string finalImg = img1;
            bool nearFurn = h.InPeronaut && Program.InFurnitureMargin(h.Client.Self.SimPosition, h.HomeFootprints(), HoverFurnitureNearM) != null;
            if (g1 is not double gap || !PoseGapSane(gap, kind, nearFurn))
            {
                if (g1 == null && hoverLastFloorMissing) { h.Log("posehover", $"{key}: the floor under her is not in the scene yet (still loading); no reading, retry ({img1})"); return "floor not loaded yet"; }
                if (g1 is double bg) return await HoverGapOnFurniture(kind, key, bg, img1);   // moved off the furniture (retry reason) or left unresolved (logged, null = finished)
                var bad = $"{key}: render gap {g1?.ToString("+0.000;-0.000") ?? "none"} is implausible: the render and the floor disagree; nothing changed ({img1})"; h.Log("posehover", bad); hoverCheckResult = bad; return null;
            }
            // the guard: a fix is only ever computed from a render that shows the pose the client believes (never post on a standing render for a "sit")
            {
                double? pz = null; try { pz = MeshPelvisZ(File.ReadAllText(Path.Combine(dir, "mesh.json"))); } catch { }
                List<UUID> exAnims = new(); try { using var sj = JsonDocument.Parse(File.ReadAllText(scene)); if (sj.RootElement.GetProperty("me").TryGetProperty("anims", out var an)) exAnims = ExportAnimIds(an.GetString()); } catch { }
                NoteRender(pz, size);   // the render's pelvis is evidence of sit vs stand for the status too (PoseEvidence.cs)
                var why = PoseRenderMismatch(kind, size, pz, exAnims, h.AoSitIdsNow());
                if (why != null)
                {
                    var msg = $"{key}: not verified: pose not rendered ({why}); render gap {gap:+0.000;-0.000} ignored, nothing changed, wait and retry ({img1})";
                    h.Log("posehover", msg); hoverCheckResult = msg;
                    // 2026-10-27 09:34: the AO came back from a relog holding its force sit while the client believed she stood: the check retried against a sitting render for
                    // minutes. Press the AO force sit ONCE (never repeatedly), wait, and let the request loop re-run the check; after that one press: log and give up.
                    if (Program.StuckSitReleaseOk(kind, why, requestWhy, (DateTime.Now - h.StuckSitLoginAt).TotalSeconds, h.StuckSitPresses))
                    { try { await h.StuckSitRelease(why); } catch (Exception rex) { h.Log("idlepose", "stuck AO sit release error " + rex.GetBaseException().Message); } }
                    else if (kind == "stand" && why.Contains("sitting, not standing") && h.StuckSitPresses > 0) h.Log("posehover", Program.StuckSitReleaseText(h.StuckSitPresses, true));
                    return "pose not rendered: " + why;
                }
            }
            string how; bool fixedHover = false, confirmRender = false;
            // the gap that drives the fix: the lowest SUPPORTING part's gap to the floor drawn in this render (hips, hands, chest, thighs ... as the pose lists them), else the whole-body lowest gap
            var partGaps1 = hoverLastPartGaps; double? sg1 = parts == null ? null : SupportGap(parts, partGaps1);
            double basis = kind == "stand" ? medv : sg1 ?? gap, aim = 0.0, eg = basis - aim;
            string liftTxt = parts == null ? "" : sg1 == null ? $"; supporting parts {string.Join("+", parts)} not seen in the render: whole-body lowest gap used"
                : $"; supporting parts {SupportGapsText(parts, partGaps1)}: hover aimed so the lowest is {aim:0.000} m above the floor{(aim > 0 ? " (hands never below it)" : "")}; no per-pose hover value, measured on this floor";
            if (PoseChangedSinceCheck(hoverLastCheckedPose, pose)) { liftTxt += $"; pose changed from {hoverLastCheckedPose}: the hover in force ({hov:0.000}) was set for that pose, remeasured here"; h.Log("posehover", $"{key}: pose changed since the last check ({hoverLastCheckedPose} -> {pose}): hover in force {hov:0.000} is not trusted, remeasuring on this pose"); }
            hoverLastCheckedPose = pose;
            string calTxt = "Firestorm placement, no per-pose bias";   // #392: render_mesh.py ignores GT_HOVER_BIAS
            if (SupportConfirmed(eg, aim))
            {
                var saveOk = VerifiedPoseHoverBlock(key, kind, hov, VerifiedPoseHover, LoadLegacyPoseHover()) == null;
                if (saveOk) NoteVerifiedPoseHover(key, kind, hov);
                if (saveOk && kind == "stand" && StandFeetBlock(fw0, Program.FootwearKeyNow(), Program.feetSvc.VerifiedFeet) == null) Program.SaveVerifiedStandHover(hov, key);
                how = saveOk
                    ? $"render confirms contact at {hov:0.000} ({effSrc}; gap {basis:+0.000}; {calTxt}{liftTxt}); hover left alone"
                    : $"render claims contact at {hov:0.000} ({effSrc}; gap {basis:+0.000}; {calTxt}{liftTxt}) but that hover is not trusted against a stored value; hover left alone, not saved";
            }
            else
            {
                var t = PoseHoverFromGap(hov, eg);
                if (HoverFixNeedsConfirm(eg))   // a large fix (> 0.12 m): only after a second render at the same hover agrees
                {
                    var (gc, imgc) = await HoverCheckRender(dir, size, hov, kind, parts: parts); confirmRender = true;
                    if (hoverLastRenderFail is string rfc) { var msgc = $"{key}: {rfc}; nothing changed ({img1})"; h.Log("posehover", msgc); hoverCheckResult = msgc; return null; }
                    double? gcBasis = gc is double gcr ? (parts == null ? gcr : SupportGap(parts, hoverLastPartGaps) ?? gcr) : null;
                    if (gcBasis is not double gc2 || !HoverFixConfirmed(basis, gc2))
                    {
                        var msg = $"{key}: not verified: the render gap {gap:+0.000;-0.000} (a fix of more than {HoverFixMax:0.00} m) was not confirmed by a second render ({(gc is double gq ? gq.ToString("+0.000;-0.000") : "none")}); nothing changed ({img1}, {imgc})";
                        h.Log("posehover", msg); hoverCheckResult = msg; return "large fix not confirmed by a second render";
                    }
                }
                if (kind == "stand" && Program.SavedHoverDeviationBlock(fw0, Program.LoadFootwearHovers(), t) is string dvb)
                { var dm = $"{key}: render gap {basis:+0.000;-0.000} at {hov:0.000}: {dvb} ({img1})"; h.Log("posehover", dm); hoverCheckResult = dm; return null; }
                if (VerifiedPoseHoverBlock(key, kind, t, VerifiedPoseHover, LoadLegacyPoseHover()) is string pvb)
                { var dm = $"{key}: render gap {basis:+0.000;-0.000} at {hov:0.000}: {pvb} ({img1})"; h.Log("posehover", dm); hoverCheckResult = dm; return null; }
                if (!PoseStill(kind, pose)) { h.Log("posehover", $"{key}: pose changed; skipped"); return null; }
                if (kind == "stand" && StandFeetBlock(fw0, Program.FootwearKeyNow(), Program.feetSvc.VerifiedFeet) is string fb1) { h.Log("posehover", $"{key}: {fb1}; render gap {gap:+0.000;-0.000} ignored, nothing changed"); return fb1; }
                var (ok, info) = await h.PostHover(t, $"visual hover fix: {key} (applied now, not saved)");
                // verify: the cap must now hold t (fresh GET), and the re-render is drawn at THAT value, not at the value we meant to set
                var (eff2, src2) = await h.EffectiveHoverFresh();
                bool applied = ok && eff2 is double e2 && Math.Abs(e2 - t) <= 0.002;
                await Task.Delay(Jitter.Of(HoverSampleGapMs));
                var exv = await h.SceneExport(new[] { "export", "4", "noenv" }); var sv2 = exv.Split('\n').Last();   // a FRESH export: the sim's placement at the new hover, not the old export re-drawn
                if (sv2.EndsWith("scene.json")) dir = Path.GetDirectoryName(sv2)!; else h.Log("posehover", $"{key}: verification export failed ({exv}); re-rendering the old export");
                var (g2, img2) = await HoverCheckRender(dir, size, eff2 ?? t, kind, parts: parts);   // render 2 (only after a fix): the verification at the hover really in force
                var rf2 = hoverLastRenderFail;   // the fix is already posted; a crashed verification render is named in the result, not read as a plain miss
                fixedHover = true; finalImg = img2;
                double? basis2 = g2 is double g2r ? (parts == null || sg1 == null ? g2r : SupportGap(parts, hoverLastPartGaps) ?? g2r) : null;
                bool good = applied && basis2 is double gg && SupportConfirmed(gg - aim, aim);
                if (good && eff2 is double evp) NoteVerifiedPoseHover(key, kind, evp);
                if (good && kind == "stand" && eff2 is double ev && StandFeetBlock(fw0, Program.FootwearKeyNow(), Program.feetSvc.VerifiedFeet) == null) Program.SaveVerifiedStandHover(ev, key);   // HoverFootwear.cs: the hover in force for this footwear
                string verdict = good ? "contact confirmed" : !applied ? $"NOT verified: the hover in force is {(eff2 is double q ? q.ToString("0.000") : "unknown")} ({src2}), not {t:0.000}" : "NOT confirmed";
                how = $"render gap {basis:+0.000} at {hov:0.000} -> {t:0.000}, re-render at {(eff2 ?? t):0.000} ({src2}) gap {(basis2 is double x ? x.ToString("+0.000;-0.000") : "?")} ({verdict}; {calTxt}{liftTxt}){(rf2 != null ? $"; verification {rf2}" : "")}: {info}; {img2}";
            }
            int renders = HoverCheckRenderCount(fixedHover, confirmRender, samples.Count);
            h.Log("posehover", $"{key}: {how} in {sw.Elapsed.TotalSeconds:F0} s ({img1}); renders {renders}; close-up of {HoverContactLabel(kind)}: {finalImg}");
            hoverCheckResult = $"{key}: {how}; renders {renders}; close-up of {HoverContactLabel(kind)}: {finalImg}" + (fixedHover ? $" (before the fix: {img1})" : "");
            return null;
        }
        finally { poseGate.Release(); }
    }
}
