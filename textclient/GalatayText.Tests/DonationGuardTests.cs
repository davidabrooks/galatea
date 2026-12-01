using System;
using GalatayText;
using Xunit;

// 2026-11-30 17:24 PT (David): the Xaara Donations Kiosk gets L$100 at most once per Pacific calendar day.
public class DonationGuardTests
{
    const string Kiosk = "Xaara Donations Kiosk";

    [Fact]
    public void A_second_donation_the_same_Pacific_day_is_refused()
    {
        var r = Program.DonationRefusal(Kiosk, 100, "2026-11-30", "2026-11-30");
        Assert.Contains("already donated", r);
        Assert.Contains("2026-11-30", r);
        // the seed: no store file yet still knows about today's 17:23 PT donation
        Assert.Equal("2026-11-30", Program.ParseLastDonationDay(null));
        Assert.Equal("2026-11-30", Program.ParseLastDonationDay("not json"));
        Assert.NotNull(Program.DonationRefusal(Kiosk, 100, Program.PacificDay(new DateTime(2026, 12, 1, 7, 59, 0, DateTimeKind.Utc)), Program.ParseLastDonationDay(null)));  // 23:59 PT
    }

    [Fact]
    public void The_next_Pacific_day_one_L100_donation_is_allowed()
    {
        Assert.Equal("2026-12-01", Program.PacificDay(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc)));     // 00:00 PT
        Assert.Null(Program.DonationRefusal(Kiosk, 100, "2026-12-01", "2026-11-30"));
        Assert.Contains("at most L$100", Program.DonationRefusal(Kiosk, 101, "2026-12-01", "2026-11-30"));
        // the store round-trips the day it records
        var json = Program.DonationJson("2026-12-01", "2026-12-01 09:10", 100, "30e3a7f4-e0f9-5847-5e7b-858560966990");
        Assert.Equal("2026-12-01", Program.ParseLastDonationDay(json));
        Assert.NotNull(Program.DonationRefusal(Kiosk, 100, "2026-12-01", Program.ParseLastDonationDay(json)));
        Assert.Equal("- 2026-12-01 09:10 PT: Xaara Donations Kiosk 30e3a7f4-e0f9-5847-5e7b-858560966990, L$100, balance 2406 -> 2306",
            Program.DonationMdLine("2026-12-01 09:10", "30e3a7f4-e0f9-5847-5e7b-858560966990", 100, 2406, 2306));
    }

    [Fact]
    public void Other_objects_are_not_limited_by_the_guard()
    {
        Assert.Null(Program.DonationRefusal("Casper rent meter", 500, "2026-11-30", "2026-11-30"));
        Assert.True(Program.IsDonationKiosk(" xaara donations kiosk "));
    }
}
