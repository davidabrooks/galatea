// SeatAdjustRun.cs: the live side of SeatAdjust.cs (render -> AVsitter Z nudge -> re-render -> [SAVE] for every nudge that was applied).
// 2026-11-04 David ("just save your adjustments anyway ... you will always be checking them"): the old save only on a measurably better, in-band,
// same-kind re-render left nudges UNSAVED and pinged him to look. An applied nudge is now saved and the old confidence verdict is only in the log
// line; what still stops a save is losing the furniture (stood up / seat changed / menu lost) or pressing nothing, reported honestly.
// 2026-11-22: ...but only on a re-render that passes the gate: a nudge whose confirming render fails it is undone, never saved (Nov 11 Mirage
// 'texting': -0.24 saved on a 91 % dark re-render left her sunk). A huge gap from the render alone is unmeasurable, not a denylist.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;
namespace GalatayText;

public static partial class Program
{
    internal const int SeatAdjustSettleMs = 8000;
    static int seatAdjustGen;
    // wander holds the sit and its pose change while an adjust run is in progress (David, 2026-11-04); a counter, because runs can overlap
    static int seatAdjustBusyCount;
    internal static bool SeatAdjustBusy => Volatile.Read(ref seatAdjustBusyCount) > 0;
    internal static volatile string seatAdjustLast = "none yet";
    static void SALog(string m) { seatAdjustLast = $"{DateTime.Now:HH:mm:ss} {m}"; Log("seatadjust", m); }

    // called (fire and forget) when SeatPose chose a leaf pose; a newer pose cancels an older pending adjust
    static void SeatAdjustAfterPoseAsync(Primitive seat, string seatName, string pose)
    {
        if (Env("GT_SEAT_ADJUST", "on") == "off") return;
        int gen = Interlocked.Increment(ref seatAdjustGen); seatAdjustCheckedSeat = seat.LocalID;
        _ = Task.Run(async () =>
        {
            Interlocked.Increment(ref seatAdjustBusyCount);   // from the settle: wander must not stand her up or change pose mid-adjust
            try
            {
                await Task.Delay(Jitter.Of(SeatAdjustSettleMs));
                for (int w = 0; w < 60 && Volatile.Read(ref seatPosePicking) > 0; w++) await Task.Delay(Jitter.Of(1000));   // a pose pick in progress: its own choice re-starts the check
                if (gen != Volatile.Read(ref seatAdjustGen) || Volatile.Read(ref seatPosePicking) > 0) return;
                await SeatAdjustRun(seat, seatName, pose, gen);
            }
            catch (Exception ex) { SALog($"'{seatName}' {pose}: error {ex.GetBaseException().Message}"); }
            finally { Interlocked.Decrement(ref seatAdjustBusyCount); }
        });
    }
    static bool SeatAdjustStill(Primitive seat, int gen) => gen == Volatile.Read(ref seatAdjustGen) && client.Self.SittingOn == seat.LocalID && !(WanderOn && wanderPause != null);
    // the save's own test (David 2026-11-04): may the [SAVE] button still reach the pose this nudge was measured on? She must still be on the SAME
    // seat, and no newer pose pick may have taken the menu (its own personal offset is a different one). A wander pause (David starts chatting
    // mid-run) does NOT block it: the menu is still open on the same pose, so the nudge is still saved.
    static bool SeatAdjustOnSeat(Primitive seat, int gen) => gen == Volatile.Read(ref seatAdjustGen) && seat != null && client.Self.SittingOn == seat.LocalID;

    internal static volatile string seatAdjustUnsaved = null;   // the last UNSAVED line, shown in wander status until a later sit saves or needs nothing
    static uint seatAdjustCheckedSeat, seatWatchPrev;
    static Thread seatWatchThread;
    // every sit on anything gets a check, also sits with no pose choice (manual sit, default pose, no menu). A pose choice resets it (newest wins).
    static void StartSeatAdjustWatch()
    {
        if (Env("GT_SEAT_ADJUST", "on") == "off") return;
        lock (typeof(SeatAdjust)) { if (seatWatchThread != null) return; seatWatchThread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    Thread.Sleep(Jitter.Of(2000));
                    uint now = LoggedIn ? client.Self.SittingOn : 0, prev = seatWatchPrev; seatWatchPrev = now;
                    if (now == 0) { seatAdjustCheckedSeat = 0; lock (seatUnmeasNotified) seatUnmeasNotified.Clear(); continue; }   // stood up: the next sit may IM again
                    if (Volatile.Read(ref seatPosePicking) > 0) { seatWatchPrev = prev; continue; }   // mid-pick: wait, the pick starts its own check
                    if (!SeatAdjust.SitNeedsCheck(prev, now, seatAdjustCheckedSeat)) continue;
                    var seat = Sim?.ObjectsPrimitives.Values.FirstOrDefault(p => p != null && p.LocalID == now);
                    if (seat == null) { seatWatchPrev = 0; continue; }   // not in view yet: retry next tick
                    // a root's child prim: the sit is on the linkset; menus come from the root
                    SeatAdjustAfterPoseAsync(seat, seat.Properties?.Name ?? seat.ID.ToString(), SeatAdjust.PoseLabelFor(wLastPose, SeatRootOf(seat).ID.ToString()));
                }
                catch { }
            }
        }) { IsBackground = true, Name = "seatadjust-watch" }; }
        seatWatchThread.Start();
    }

    // David 2026-11-22: "You should tell me in world when you are unable to measure so we can troubleshoot." One short IM per sit and pose, only
    // while he is online; the set is cleared when she stands (seatadjust-watch). Logged either way.
    static readonly HashSet<string> seatUnmeasNotified = new();
    static void SeatUnmeasurable(Primitive seat, string seatName, string pose, string why)
    {
        try
        {
            var key = $"{seat?.LocalID}|{pose}";
            bool online; try { online = davidOnline || client.Friends.FriendList.TryGetValue(DavidAgent, out var f) && f.IsOnline; } catch { online = davidOnline; }
            string line; (bool send, string skip) dec;
            lock (seatUnmeasNotified) { dec = SeatAdjust.UnmeasurableNotifyDecision(seatUnmeasNotified, key, online, SeatAdjust.IsWaterSeat(seatName)); if (dec.send) seatUnmeasNotified.Add(key); }
            line = SeatAdjust.UnmeasurableIm(seatName, pose, why);
            if (!dec.send) { SALog($"'{seatName}' {pose}: unmeasurable, not IMed ({dec.skip}): {line}"); return; }
            var (sent, skip) = ImGuardedSend(DavidAgent.ToString(), DavidName, true, true, () => client.Self.InstantMessage(DavidAgent, line), null, false, null, line);
            SALog($"'{seatName}' {pose}: unmeasurable: IM to David {(sent ? "sent" : "skipped " + skip)}: {line}");
        }
        catch (Exception ex) { SALog($"'{seatName}' {pose}: unmeasurable IM failed: {ex.GetBaseException().Message}"); }
    }

    static void SAUnsaved(string seatName, string pose, double applied, string why)
    {
        var line = SeatAdjust.UnsavedLine(seatName, pose, applied, why);
        seatAdjustUnsaved = $"{DateTime.Now:HH:mm} {line}"; SALog(line);
        try { Notify("seatadjust_unsaved", "Galatay (seatadjust)", client.Self.AgentID, line, null); } catch { }
    }

    static Primitive SeatRootOf(Primitive p) => p != null && p.ParentID != 0 && Sim?.ObjectsPrimitives.TryGetValue(p.ParentID, out var r) == true && r != null ? r : p;
    // the seat linkset's vertical box from object data (root + children), in region coordinates
    static SeatAdjust.BoxZ SeatLinksetZ(Primitive seat)
    {
        var root = SeatRootOf(seat); if (root == null || Sim == null) return null;
        double H(Vector3 sc, Quaternion q) => SeatAdjust.HalfZ(sc.X, sc.Y, sc.Z, q.X, q.Y, q.Z, q.W);
        var l = new List<(double, double)> { (root.Position.Z, H(root.Scale, root.Rotation)) };
        foreach (var c in Sim.ObjectsPrimitives.Values.Where(q => q != null && q.ParentID == root.LocalID))
            l.Add(((root.Position + c.Position * root.Rotation).Z, H(c.Scale, c.Rotation * root.Rotation)));
        return SeatAdjust.LinksetZ(l);
    }
    static string SeatAdjustBugged(Primitive seat, SeatAdjust.SupportReading r)
    {
        var av = SelfAv(); bool? anim = null; try { anim = HasPoseAnim(SelfAnims()); } catch { }
        bool visible = RoamSeatPrimsVisible(SeatLinksetVisibility(client.Network.CurrentSim, seat));
        return SeatAdjust.BuggedReason(client.Self.SimPosition.Z, av != null ? av.Scale.Z : null, SeatLinksetZ(seat), r, anim, visible);
    }
    static int seatBuggedSwitches;
    // a broken pose: denylist it for THIS furniture, tell David, pick another pose on the same furniture (stay seated); stand only when none is left
    static async Task<string> SeatAdjustOnBugged(Primitive seat, string seatName, string pose, string reason, string img)
    {
        if (SeatAdjust.IsInvisibleSeatReason(reason))
        {
            var inv = $"INVISIBLE SEAT '{seatName}': {reason}; standing up (switching poses will not make it visible) ({img})";
            SALog(inv); try { Notify("bugged_pose", "Galatay (seatadjust)", client.Self.AgentID, inv, null); } catch { }
            seatBuggedSwitches = 0; if (client.Self.SittingOn != 0) StandFaceFirst();
            return seatAdjustLast;
        }
        var leaf = (pose ?? "").Split('>').Last().Trim();
        try { if (leaf.Length > 0 && !leaf.StartsWith("(")) PoseBugList.AddToFile(seatName, leaf, pose, reason); } catch (Exception ex) { SALog($"'{seatName}' {pose}: could not write the bugged-pose list: {ex.Message}"); }
        var line = $"BUGGED POSE '{seatName}' {pose}: {reason}; denylisted for this furniture ({img})";
        SALog(line); try { Notify("bugged_pose", "Galatay (seatadjust)", client.Self.AgentID, line, null); } catch { }
        if (++seatBuggedSwitches > 6) { seatBuggedSwitches = 0; StandFaceFirst(); SALog($"'{seatName}': too many bugged poses in a row; stood up"); return seatAdjustLast; }
        using var cts = new CancellationTokenSource(Jitter.Of(TimeSpan.FromSeconds(120)));
        var res = await SeatPose(seat, seatName, DateTime.Now, true, cts.Token);
        if (res == null || !res.Contains(" chose "))
        {
            SALog($"'{seatName}': no other solo pose left after denylisting {pose} ({res}); standing up");
            seatBuggedSwitches = 0; if (client.Self.SittingOn != 0) StandFaceFirst();
        }
        else SALog($"'{seatName}': switched away from bugged {pose}: {res}");
        return seatAdjustLast;
    }
    // one render, gated; a failed gate gets ONE wide retake (the bearing parts and the surface under them in frame, camera at most 1 m from her).
    // 2026-11-22 (David: "Cap every retake at 1 m, then rotate 180"): if that retake is still too dark, ONE more from the opposite side; then stop.
    static async Task<(SeatAdjust.SupportReading r, string img, string why, SeatAdjust.Quality q, string gate)> SeatAdjustGatedRender(bool waterSeat = false)
    {
        var (r, img, why, q) = await hoverSvc.SupportRender();
        var g = SeatAdjust.GateFail(r, q, waterSeat);
        if (g == null || r is not { Conclusive: true } && why != null && r == null) return (r, img, why, q, g);
        var best = (r, img, why, q, g); var trail = g;
        for (int retake = 1; retake > 0; )
        {
            var (r2, img2, why2, q2) = await hoverSvc.SupportRender(retake: retake);
            var g2 = SeatAdjust.GateFail(r2, q2, waterSeat);
            trail += $"; {SeatAdjust.RetakeLabel(retake)}: {g2 ?? "ok"}";
            if (g2 == null || r2 != null) best = (r2, img2, why2, q2, g2 == null ? null : trail);
            if (g2 == null) break;
            retake = SeatAdjust.NextRetake(retake, g2);
        }
        return best;
    }

    internal static async Task<string> SeatAdjustRun(Primitive seat, string seatName, string pose, int gen)
    {
        if (!SeatAdjustStill(seat, gen)) return "moved on";
        bool water = SeatAdjust.IsWaterSeat(seatName);
        var (r0, img0, w0, q0, g0) = await SeatAdjustGatedRender(water);
        if (!SeatAdjustStill(seat, gen)) return "moved on";
        var bug = SeatAdjustBugged(seat, r0);
        if (bug != null) return await SeatAdjustOnBugged(seat, seatName, pose, bug, img0);
        seatBuggedSwitches = 0;
        // 2026-11-22: a huge gap from the render alone is unmeasurable, never a denylist (the tub in water, the Mirage bed's bad saved offset)
        if (SeatAdjust.SuspectReason(r0, water) is string suspect) { SALog($"'{seatName}' {pose}: {suspect}: nothing pressed ({img0})"); SeatUnmeasurable(seat, seatName, pose, suspect); return seatAdjustLast; }
        if (r0 is not { Conclusive: true }) { SALog($"'{seatName}' {pose}: render inconclusive ({w0 ?? SeatAdjust.Describe(r0)}): nothing pressed ({img0})"); SeatUnmeasurable(seat, seatName, pose, g0 ?? w0 ?? "the render gave no usable reading"); return seatAdjustLast; }
        if (SeatAdjust.InBand(r0) && g0 == null) { SALog($"'{seatName}' {pose}: {SeatAdjust.Describe(r0)}: contact good, no adjust ({img0})"); return seatAdjustLast; }
        if (g0 != null) { SALog($"'{seatName}' {pose}: {SeatAdjust.Describe(r0)} but the render cannot be trusted ({g0}): nothing pressed ({img0})"); SeatUnmeasurable(seat, seatName, pose, g0); return seatAdjustLast; }
        // 2026-11-03: one seat READING is HoverSamples renders now (the median), so the backstop the run had for ONE reading's worth of
        // renders scales with it; it is a guard against a hung menu, never the normal end of a run
        using var cts = new CancellationTokenSource(Jitter.Of(TimeSpan.FromSeconds(150 * Hover.HoverSamples))); var ct = cts.Token;
        var d = await SeatAdjustOpenPersonal(seat, ct);
        if (d == null) { SALog($"'{seatName}' {pose}: {SeatAdjust.Describe(r0)} but this furniture's menus have no adjust controls I can find (no AVsitter personal adjust, no up/down or Z+/Z- buttons): nothing pressed ({img0})"); return seatAdjustLast; }
        if (SeatAdjust.Classify(d.Message, d.ButtonLabels) == SeatAdjust.Menu.Generic) return await SeatAdjustGeneric(seat, seatName, pose, gen, d, r0, q0, ct);
        double applied = 0; var before = r0; var cur = r0; var qcur = q0; SeatAdjust.Verdict v = SeatAdjust.Verdict.Continue;
        for (int it = 0; it < SeatAdjust.MaxIterations && v == SeatAdjust.Verdict.Continue; it++)
        {
            double dz = SeatAdjust.CorrectionZ(cur);
            if (dz == 0) break;
            d = await SeatAdjustPressZ(seat, d, dz, ct); if (d == null) { v = SeatAdjust.Verdict.Inconclusive; break; }
            applied += dz;
            await SimPace.Settle(2500, ct);
            if (!SeatAdjustStill(seat, gen)) { v = SeatAdjust.Verdict.Inconclusive; break; }
            var (r, img, _, q, g) = await SeatAdjustGatedRender(water);
            SALog($"'{seatName}' {pose}: nudged Z {dz:+0.00;-0.00} (total {applied:+0.00;-0.00}): {SeatAdjust.Describe(cur)} -> {SeatAdjust.Describe(r)}{(g != null ? $" [gate: {g}]" : "")} ({img})");
            v = g != null ? SeatAdjust.Verdict.Inconclusive : SeatAdjust.Decide(cur, r);
            cur = r; qcur = q;
            if (v is not (SeatAdjust.Verdict.Save or SeatAdjust.Verdict.Continue)) break;
        }
        // David 2026-11-04: an applied nudge is SAVED once a re-render that passes the gate confirms it (2026-11-22: a failed confirming render
        // undoes it instead, the Nov 11 Mirage save). What else stops it is the run losing its handle on the furniture (stood up, seat changed,
        // menu lost) or having pressed nothing at all; the confidence rule past the gate is read for the log, never for the decision to save.
        var (call, why) = SeatAdjust.SaveDecision(before, q0, cur, qcur,
            (int)Math.Round(Math.Abs(applied) / SeatAdjust.Step), SeatAdjustOnSeat(seat, gen), d != null, waterSeat: water);
        string outcome;
        if (call == SeatAdjust.SaveCall.Save)
        {
            int si = d.ButtonLabels.FindIndex(b => b.Trim() == "[SAVE]");
            var t = DateTime.Now; client.Self.ReplyToScriptDialog(d.Channel, si, d.ButtonLabels[si], d.ObjectID);
            var after = await WaitSeatDialog(seat, t, 5000, ct);   // AVsitter answers a save by re-showing its menu
            if (after == null) SAUnsaved(seatName, pose, applied, "the [SAVE] press got no answer from the furniture (save not confirmed)");
            else seatAdjustUnsaved = null;
            outcome = after != null ? $"saved ([SAVE]): {why}" : "pressed [SAVE], not confirmed";
        }
        else if (call == SeatAdjust.SaveCall.CannotSave)
        {
            // honest: no button left to press. Nothing claims an undo either: the run never had one to make on a save it could reach.
            if (applied != 0) SAUnsaved(seatName, pose, applied, why + ", so the nudge is still unsaved");
            outcome = applied != 0 ? $"could not save ({why}); the nudge is still on" : $"not saved ({why}); nothing moved";
        }
        else
        {
            // undo: nothing unproven stays. 2026-11-04: when she is off the seat (or the menu is gone) there is no handle to press on, and that
            // is NOT the presses failing: say which happened instead of claiming an undo that never reached the furniture
            bool pressed = false;
            if (applied != 0 && d != null) { d = await SeatAdjustPressZ(seat, d, -applied, ct); pressed = true; }
            bool undid = pressed && d != null;
            if (applied != 0 && !undid)
            {
                var noUndo = !pressed ? "she was stood up (or the menu was lost) before the undo, so nothing could be pressed" : "the undo presses failed";
                SAUnsaved(seatName, pose, applied, noUndo + ", so an unproven nudge may still be on");
                outcome = $"not saved ({why}); COULD NOT undo Z {-applied:+0.00;-0.00} ({noUndo})";
            }
            else outcome = $"not saved ({why}); {(applied != 0 ? $"undid Z {-applied:+0.00;-0.00}" : "nothing moved")}";
        }
        SALog($"'{seatName}' {pose}: {outcome}: before {SeatAdjust.Describe(before)}, after {SeatAdjust.Describe(cur)}");
        if (SeatAdjust.UnmeasurableFromSave(call, why) is string um) SeatUnmeasurable(seat, seatName, pose, um);
        return seatAdjustLast;
    }

    // non-AVsitter adjust (nPose and the like): the step per press is unknown, so it is MEASURED: one press, re-render, gap change = step
    static async Task<string> SeatAdjustGeneric(Primitive seat, string seatName, string pose, int gen, ScriptDialogEventArgs d, SeatAdjust.SupportReading r0, SeatAdjust.Quality q0, CancellationToken ct)
    {
        var (up, down, save) = SeatAdjust.GenericButtons(d.ButtonLabels); bool water = SeatAdjust.IsWaterSeat(seatName);
        int net = 0; var before = r0; var cur = r0; var qcur = q0; SeatAdjust.Verdict v = SeatAdjust.Verdict.Continue; double? step = null;
        async Task<bool> Press(int n)
        {
            for (int i = 0; i < Math.Abs(n); i++)
            {
                d = await SeatAdjustPress(seat, d, n > 0 ? up : down, ct); if (d == null) return false;
                net += Math.Sign(n);
            }
            return true;
        }
        for (int it = 0; it < SeatAdjust.MaxIterations + 1 && v == SeatAdjust.Verdict.Continue; it++)
        {
            double dz = SeatAdjust.CorrectionZ(cur); if (dz == 0) break;
            int n = step is double s ? SeatAdjust.GenericPresses(dz, s) : Math.Sign(dz);
            if (n == 0) break;
            if (!await Press(n)) { v = SeatAdjust.Verdict.Inconclusive; break; }
            await SimPace.Settle(2500, ct);
            if (!SeatAdjustStill(seat, gen)) { v = SeatAdjust.Verdict.Inconclusive; break; }
            var (r, img, _, q, g) = await SeatAdjustGatedRender(water);
            if (g != null) { v = SeatAdjust.Verdict.Inconclusive; cur = r; qcur = q; SALog($"'{seatName}' {pose}: pressed {(n > 0 ? up : down)} x{Math.Abs(n)}: re-render untrusted ({g}) ({img})"); break; }
            SALog($"'{seatName}' {pose}: pressed {(n > 0 ? up : down)} x{Math.Abs(n)} (net {net:+0;-0}): {SeatAdjust.Describe(cur)} -> {SeatAdjust.Describe(r)} ({img})");
            if (step == null && r is { Conclusive: true } && cur.Gap is double g0 && r.Gap is double g1) step = (g0 - g1) / n;   // gap shrinks as she moves toward the surface
            v = SeatAdjust.Decide(cur, r);
            if (step is double st && Math.Abs(st) < 0.003) v = SeatAdjust.Verdict.Inconclusive;   // presses do not move her measurably
            if (v is SeatAdjust.Verdict.Save or SeatAdjust.Verdict.Continue) { cur = r; qcur = q; }
        }
        // David 2026-11-04: an applied press sequence is always SAVED (its own save button); only losing the furniture stops it
        var (call, why) = SeatAdjust.SaveDecision(before, q0, cur, qcur, net, SeatAdjustOnSeat(seat, gen), d != null, save != null, water);
        double appliedM = before.Gap is double b && cur.Gap is double c ? b - c : 0;
        string outcome;
        if (call == SeatAdjust.SaveCall.Save)
        {
            d = await SeatAdjustPress(seat, d, save, ct);
            if (d == null) SAUnsaved(seatName, pose, appliedM, $"the '{save}' press got no answer (save not confirmed)"); else seatAdjustUnsaved = null;
            outcome = d != null ? $"saved ('{save}'): {why}" : $"pressed '{save}', not confirmed";
        }
        else if (call == SeatAdjust.SaveCall.CannotSave)
        {
            if (net != 0) SAUnsaved(seatName, pose, appliedM, why + ", so the nudge is still unsaved");
            outcome = net != 0 ? $"could not save ({why}); the nudge is still on" : $"not saved ({why}); nothing moved";
        }
        else
        {
            if (net != 0 && d != null && !await Press(-net)) d = null;
            if (net != 0 && d == null) SAUnsaved(seatName, pose, appliedM, "the undo presses failed, so an unproven nudge may still be on");
            outcome = $"not kept ({why}); {(net != 0 ? "undid the presses" : "nothing moved")}";
        }
        SALog($"'{seatName}' {pose}: {outcome}: before {SeatAdjust.Describe(before)}, after {SeatAdjust.Describe(cur)}");
        if (SeatAdjust.UnmeasurableFromSave(call, why) is string um) SeatUnmeasurable(seat, seatName, pose, um);
        return seatAdjustLast;
    }

    // `seatadjust` command: run the check now on the seat she is on (status: the last result)
    static async Task<string> SeatAdjustCmd(string[] a)
    {
        if (a.Length > 0 && a[0] == "status") return "seatadjust: " + seatAdjustLast + (seatAdjustUnsaved != null ? "; " + seatAdjustUnsaved : "");
        var seat = Sim?.ObjectsPrimitives.Values.FirstOrDefault(p => p != null && p.LocalID == client.Self.SittingOn);
        if (seat == null) return "seatadjust: not sitting on an object";
        // `seatadjust restore <dz>` (e.g. +0.08: undo a bad saved nudge) / `seatadjust default`: on the pose she is in NOW, through AVsitter's personal
        // adjust: move by dz (or press [DEFAULT]) and press [SAVE]. Only run when David / the parent asks for it; nothing calls it automatically.
        // `seatadjust z <dz>`: ONE narrow manual move of her seat height through the furniture's own AVsitter adjust, laid out by the tested PlanZ
        // (0.25 / 0.05 / 0.01 m presses, cycling the step button) instead of pressing buttons one at a time. It presses nothing else and never saves:
        // nothing is measured here, so the check's own Save rule stays the only thing that may save. No hardcoded per-sofa / per-pose numbers.
        if (a.Length > 0 && string.Equals(a[0], "z", StringComparison.OrdinalIgnoreCase))
        {
            var (zok, dz, zerr) = SeatAdjust.ParseZ(a);
            if (!zok) return "seatadjust: " + zerr;
            using var zcts = new CancellationTokenSource(Jitter.Of(TimeSpan.FromSeconds(90)));
            Interlocked.Increment(ref seatAdjustBusyCount);   // wander holds the sit and its pose change for the whole press sequence
            try
            {
                var zd = await SeatAdjustOpenPersonal(seat, zcts.Token);
                if (zd == null) return "seatadjust: no AVsitter personal adjust menu on this furniture (nothing pressed)";
                if (SeatAdjust.Classify(zd.Message, zd.ButtonLabels) != SeatAdjust.Menu.Personal) return "seatadjust: this furniture's adjust is not AVsitter's personal menu (nothing pressed)";
                var st0 = SeatAdjust.PersonalState(zd.ButtonLabels).step ?? 0.05;
                if (SeatAdjust.NextZPress(dz, st0) == null) return $"seatadjust: z {dz:+0.00;-0.00} m is under one {SeatAdjust.Step * 100:0} cm step: nothing pressed";
                var (zd2, moved, count) = await SeatAdjustDriveZ(seat, zd, dz, zcts.Token);
                if (zd2 == null) { SALog($"'{seat.Properties?.Name ?? seat.ID.ToString()}' z {dz:+0.00;-0.00}: the presses stopped early after {moved:+0.00;-0.00} m (no answer from the furniture)"); return $"seatadjust: the presses got no answer after {moved:+0.00;-0.00} m; nothing saved"; }
                var stepAfter = SeatAdjust.PersonalState(zd2.ButtonLabels).step ?? st0;
                var zm = $"'{seat.Properties?.Name}' {SeatAdjust.PoseLabelFor(wLastPose, SeatRootOf(seat).ID.ToString())}: pressed Z {moved:+0.00;-0.00} m in {count} press(es) (asked {dz:+0.00;-0.00}, step now {stepAfter:0.00} m): not measured, so the gap is unread; NOT saved";
                SALog(zm); return "seatadjust: " + zm;
            }
            finally { Interlocked.Decrement(ref seatAdjustBusyCount); }
        }
        if (a.Length > 0 && (a[0] == "restore" || a[0] == "default"))
        {
            var (ok, err) = SeatAdjust.ParseRestore(a);
            if (!ok) return "seatadjust: " + err;
            using var cts = new CancellationTokenSource(Jitter.Of(TimeSpan.FromSeconds(90)));
            Interlocked.Increment(ref seatAdjustBusyCount);   // wander holds the sit and its pose change for the whole press sequence
            try
            {
                var d = await SeatAdjustOpenPersonal(seat, cts.Token);
                if (d == null) return "seatadjust: no AVsitter personal adjust menu on this furniture";
                if (a[0] == "default") d = await SeatAdjustPress(seat, d, "[DEFAULT]", cts.Token);
                else d = await SeatAdjustPressZ(seat, d, double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture), cts.Token);
                if (d == null) return "seatadjust: the presses got no answer; nothing saved";
                d = await SeatAdjustPress(seat, d, "[SAVE]", cts.Token);
                var m = $"'{seat.Properties?.Name}' {SeatAdjust.PoseLabelFor(wLastPose, SeatRootOf(seat).ID.ToString())}: {a[0]} {(a.Length > 1 ? a[1] : "")} then [SAVE]: {(d != null ? "saved" : "save not confirmed")}";
                SALog(m); return "seatadjust: " + m;
            }
            finally { Interlocked.Decrement(ref seatAdjustBusyCount); }
        }
        int gen = Interlocked.Increment(ref seatAdjustGen);
        return "seatadjust: " + await SeatAdjustRun(seat, seat.Properties?.Name ?? seat.ID.ToString(), SeatAdjust.PoseLabelFor(wLastPose, SeatRootOf(seat).ID.ToString()), gen);
    }
    static async Task<ScriptDialogEventArgs> SeatAdjustPress(Primitive seat, ScriptDialogEventArgs d, string label, CancellationToken ct)
    {
        int i = d.ButtonLabels.FindIndex(b => b.Trim() == label); if (i < 0) return null;
        var t = DateTime.Now; client.Self.ReplyToScriptDialog(d.Channel, i, d.ButtonLabels[i], d.ObjectID);
        return await WaitSeatDialog(seat, t, 5000, ct);
    }
    // touch -> pose menu -> [ADJUST] -> (Adjust: [POSE]) -> Personal adjustment, in Position mode. null = not AVsitter's personal adjust
    static async Task<ScriptDialogEventArgs> SeatAdjustOpenPersonal(Primitive seat, CancellationToken ct)
    {
        var t0 = DateTime.Now; client.Self.Touch(seat.LocalID);
        var d = await WaitSeatDialog(seat, t0, 5000, ct);
        for (int hop = 0; d != null && hop < 7; hop++)
        {
            var kind = SeatAdjust.Classify(d.Message, d.ButtonLabels);
            if (kind == SeatAdjust.Menu.Personal)
            {
                if (!SeatAdjust.PersonalState(d.ButtonLabels).position)
                    d = SeatAdjust.ModeToggle(d.ButtonLabels) is { } tg ? await SeatAdjustPress(seat, d, tg, ct) : null;
                return d != null && SeatAdjust.PersonalState(d.ButtonLabels).position && SeatAdjust.PersonalState(d.ButtonLabels).step != null ? d : null;
            }
            if (kind == SeatAdjust.Menu.Generic) return d;
            var press = SeatAdjust.NavPress(d.Message, d.ButtonLabels);   // a touch re-shows the submenu she is in: [BACK] up to the page with [ADJUST]
            if (press == null) return null;
            d = await SeatAdjustPress(seat, d, press, ct);
        }
        return null;
    }
    static async Task<ScriptDialogEventArgs> SeatAdjustPressZ(Primitive seat, ScriptDialogEventArgs d, double dz, CancellationToken ct)
        => (await SeatAdjustDriveZ(seat, d, dz, ct)).d;
    // presses toward dz, re-reading the step in force after each step-button press (NextZPress). d = null when the furniture
    // stopped answering or left the personal menu; moved = metres actually pressed.
    static async Task<(ScriptDialogEventArgs d, double moved, int presses)> SeatAdjustDriveZ(Primitive seat, ScriptDialogEventArgs d, double dz, CancellationToken ct)
    {
        double moved = 0; int n = 0;
        var st = SeatAdjust.PersonalState(d.ButtonLabels).step ?? 0.05;
        for (string p; n < SeatAdjust.MaxZPresses && (p = SeatAdjust.NextZPress(dz - moved, st)) != null; n++)
        {
            d = await SeatAdjustPress(seat, d, p, ct);
            if (d == null || SeatAdjust.Classify(d.Message, d.ButtonLabels) != SeatAdjust.Menu.Personal) return (null, moved, n + 1);
            if (p is "Z+" or "Z-") moved += p == "Z+" ? st : -st;
            else if (SeatAdjust.PersonalState(d.ButtonLabels).step is double ns) st = ns;
            else return (null, moved, n + 1);   // the step label vanished: not a menu we understand
        }
        return (d, moved, n);
    }
}
