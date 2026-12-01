using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GalatayText;
using Xunit;
// 2026-11-30 David: "you shouldn't use fixed timers anywhere if possible". SimPace.cs: waits end on the state itself and their deadlines
// stretch with the measured server speed (time dilation, sim fps, round trip, attach pace).
[Collection("SimPace")]
public class SimPaceTests
{
    [Fact] public void Scale_IsOneOnAHealthySim_AndTheWorstSignalOtherwise()
    {
        Assert.Equal(1, SimPace.Scale(1.0f, 45, 120));
        Assert.Equal(1, SimPace.Scale(0, 0, 0));                         // nothing known yet: healthy
        Assert.Equal(1, SimPace.Scale(0.96f, 41, 400));                  // small dips are normal
        Assert.Equal(0.95 / 0.5, SimPace.Scale(0.5f, 45, 100), 3);       // half speed sim time
        Assert.Equal(2, SimPace.Scale(1f, 20, 100), 3);                  // 20 fps
        Assert.Equal(3, SimPace.Scale(1f, 45, 1200), 3);                 // 1.2 s round trip
        Assert.Equal(2.5, SimPace.Scale(1f, 45, 100, 2.5), 3);           // slow attaches
        Assert.Equal(SimPace.MaxScale, SimPace.Scale(0.1f, 2, 9000, 9)); // capped
        Assert.Equal(1, SimPace.Scale(float.NaN, 45, 100, double.NaN));
    }

    [Fact] public void Scaled_NeverShortensAWait()
    {
        Assert.Equal(1500, SimPace.Scaled(1500, 0.3));
        Assert.Equal(3000, SimPace.Scaled(1500, 2));
        Assert.Equal(6000, SimPace.Scaled(1500, 99));
        Assert.Equal(1500, SimPace.Scaled(1500, double.NaN));
    }

    [Fact] public void AttachScale_UsesOnlyRecentAnswers()
    {
        var now = new DateTime(2026, 11, 30, 18, 0, 0);
        Assert.Equal(1, SimPace.AttachScale(Array.Empty<(DateTime, DateTime)>(), now));
        var slow = new List<(DateTime, DateTime)> { (now.AddSeconds(-30), now.AddSeconds(-6)), (now.AddSeconds(-40), now.AddSeconds(-16)) };
        Assert.Equal(4, SimPace.AttachScale(slow, now), 3);                         // 24 s answers / 6 s nominal
        var old = new List<(DateTime, DateTime)> { (now.AddMinutes(-20), now.AddMinutes(-19)) };
        Assert.Equal(1, SimPace.AttachScale(old, now));                              // a stall 19 min ago says nothing now
    }

    [Fact] public async Task Until_ReturnsAsSoonAsTheStateChanges_NotAtTheDeadline()
    {
        SimPace.Live = null;
        bool flag = false; var sw = System.Diagnostics.Stopwatch.StartNew();
        _ = Task.Run(async () => { await Task.Delay(50); flag = true; SimPace.Pulse(); });
        Assert.True(await SimPace.Until(() => flag, 10000));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact] public async Task Until_GivesUpAtTheStretchedDeadline()
    {
        SimPace.Live = () => (0.475f, 45, 100, 1);    // time dilation 0.475: x2
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(await SimPace.Until(() => false, 300));
            Assert.InRange(sw.ElapsedMilliseconds, 550, 3000);
        }
        finally { SimPace.Live = null; }
    }

    [Fact] public async Task Until_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource(); cts.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SimPace.Until(() => false, 10000, cts.Token));
    }
}
