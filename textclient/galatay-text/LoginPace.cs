// LoginPace.cs (2026-11-30, David after the 17:31 login: "you look ok now but it was slow. you should be able to handle slow servers").
// Evidence (textclient.log 17:32:03-17:33:25 PT, Xaara): login OK in 3.7 s, then the sim rezzed only 3 of the 14 attachments it was restoring
// itself (+3, +7, +9 s) and then NOTHING for ~44 s: the real head sent at +0.9 s, the 11 cover pieces sent at +5 s, the library's outfit send at
// +14 s and the re-send at +30 s all came back only from +53 s, in one burst (head +64 s); an attach sent at +55 s took 4 s. Packets
// kept flowing (net-stats rx 0.0 s), the caps queue was not involved, the server bake POST took 4.1 s (1.8 s at the 16:56 login) and the pilot saw
// time dilation 1.00 / 45 fps two minutes later: a server-side stall of the attachment rez, not our link. What was ours:
//  - the re-sends ran on fixed clocks (+30 s, +50 s), blind to the stall; when the sim answered again the two pieces it skipped (Kay Bare Foot R,
//    HandL) waited for the +73.6 s outfit re-wear (on at +78 s);
//  - the real head (attached early) was never in the re-send watch, though the veil waits for it;
//  - the EvoX prep's 60 s token was exactly as long as its head wait (240 x 250 ms), so at +60 s, 4 s before the head, it threw "A task was
//    canceled" instead of waiting with the veil.
// Now the login measures the sim's attach pace (send -> seen of what WE attached, from the latest send) and stretches its fixed waits by it, and
// re-sends whatever is still missing as soon as the sim answers again after a stall (nothing rezzed for 8 s, then a burst that has settled).
using System;
using System.Collections.Generic;
using System.Linq;

namespace GalatayText;

internal static class LoginPace
{
    internal const double NominalAttachSec = 6, MaxScale = 4, QuietSec = 3, ResendGapSec = 8, StallSec = 8;
    internal const int MaxRecoveryResends = 3, Recent = 5;

    /// <summary>Pure (tested): the sim's attach pace this login: the median send -> seen time of the last few things we attached that came back,
    /// counted from the LATEST send of each (a re-send restarts it), never below nominal. Nothing back yet: nominal.</summary>
    internal static double AttachSec(IEnumerable<(DateTime sent, DateTime seen)> answered)
    {
        var l = (answered ?? Enumerable.Empty<(DateTime, DateTime)>()).Where(x => x.seen >= x.sent).OrderBy(x => x.seen).TakeLast(Recent)
                .Select(x => (x.seen - x.sent).TotalSeconds).OrderBy(x => x).ToList();
        if (l.Count == 0) return NominalAttachSec;
        var med = l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2;
        return Math.Max(NominalAttachSec, med);
    }

    /// <summary>Pure (tested): how much to stretch the login's fixed waits: pace / nominal, between 1 and MaxScale.</summary>
    internal static double Scale(double attachSec) => double.IsNaN(attachSec) ? 1 : Math.Clamp(attachSec / NominalAttachSec, 1, MaxScale);

    /// <summary>Pure (tested): a wait (ms) stretched by the pace scale.</summary>
    internal static int Scaled(int ms, double scale) => (int)Math.Round(ms * Clamp(scale));

    /// <summary>Pure (tested): a stall: pieces we sent are missing and none of our attachments has rezzed for StallSec x scale (counted from
    /// the later of the last arrival and <paramref name="watchStart"/>). 17:32 login: noticed at ~+17 s (last arrival +9 s).</summary>
    internal static bool StallNoticed(int missing, DateTime? lastArrival, DateTime watchStart, DateTime now, double scale = 1)
    {
        var from = lastArrival is DateTime a && a > watchStart ? a : watchStart;
        return missing > 0 && (now - from).TotalSeconds >= StallSec * Clamp(scale);
    }

    /// <summary>Pure (tested): send the missing pieces again NOW: after a stall the sim delivered one of our attachments again (it is answering),
    /// the burst has settled (nothing new for QuietSec), our last send is at least QuietSec old, and recovery re-sends are left.
    /// 17:32 login: stall noticed ~+17 s, burst +53..+59 s, so this fires at ~+62 s instead of the +73.6 s outfit re-wear.</summary>
    internal static bool RecoveryResendDue(int missing, DateTime? stallSeenAt, DateTime? lastArrival, DateTime lastSend, DateTime now, int recoveryResends)
        => missing > 0 && recoveryResends < MaxRecoveryResends && stallSeenAt is DateTime st && lastArrival is DateTime a && a > st
           && (now - a).TotalSeconds >= QuietSec && (now - lastSend).TotalSeconds >= QuietSec;

    static double Clamp(double scale) => double.IsNaN(scale) ? 1 : Math.Clamp(scale, 1, MaxScale);

    /// <summary>Pure (tested): the log text for the pace.</summary>
    internal static string Describe(double attachSec, int answered, DateTime? lastArrival, DateTime now)
        => $"sim attach pace {attachSec:F1} s ({(answered == 0 ? "nothing back yet, nominal" : $"{answered} back")}, waits x{Scale(attachSec):F1}), "
           + (lastArrival is DateTime a ? $"last attachment arrived {(now - a).TotalSeconds:F1} s ago" : "no attachment arrived yet");
}
