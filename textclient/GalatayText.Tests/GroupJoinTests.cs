using System.Collections.Generic;
using System.Linq;
using GalatayText;
using LibreMetaverse;
using Xunit;

// 2026-11-30 (David): connector group_join / group_invites / group_accept / group_decline (Xaara Community land group f67ddcaa-...).
// Profile first; a fee up to L$99 is paid, L$100+ refused with the fee; hidden from my profile; the saved active group is kept.
public class GroupJoinTests
{
    static readonly UUID Xaara = new("f67ddcaa-f402-63ac-d603-bdbf14cb4a1b");
    static readonly UUID MyActive = UUID.Random();

    [Fact]
    public void Join_target_is_a_uuid_or_the_parcel_group()
    {
        Assert.Equal(Xaara, Program.GroupJoinTarget("f67ddcaa-f402-63ac-d603-bdbf14cb4a1b", UUID.Zero).id);
        Assert.Equal(Xaara, Program.GroupJoinTarget("parcel", Xaara).id);
        Assert.Equal(Xaara, Program.GroupJoinTarget("", Xaara).id);
        Assert.Null(Program.GroupJoinTarget("parcel", UUID.Zero).id);        // parcel without a group
        Assert.Null(Program.GroupJoinTarget("Xaara Community", Xaara).id);   // names are not guessed
    }

    [Fact]
    public void By_default_a_fee_up_to_99_is_paid_and_100_or_more_is_refused_with_the_fee()
    {
        Assert.Null(Program.GroupJoinBlock(false, true, 0));
        Assert.Null(Program.GroupJoinBlock(false, true, 50));               // pays L$50 (David: any group, up to L$99)
        Assert.Null(Program.GroupJoinBlock(false, true, 99));
        var big = Program.GroupJoinBlock(false, true, 100);
        Assert.Contains("L$100", big); Assert.Contains("needs David", big);
        Assert.Contains("not open", Program.GroupJoinBlock(false, false, 0));
        Assert.Contains("already", Program.GroupJoinBlock(true, true, 0));
    }

    [Fact]
    public void A_lower_max_fee_refuses_above_it_and_over_99_is_rejected()
    {
        Assert.Null(Program.GroupJoinBlock(false, true, 10, maxFee: 10));
        var over = Program.GroupJoinBlock(false, true, 60, maxFee: 50);
        Assert.Contains("L$60", over); Assert.Contains("max_fee L$50", over);
        Assert.Contains("L$5", Program.GroupJoinBlock(false, true, 5, maxFee: 0));
        Assert.Contains("hard cap", Program.GroupJoinBlock(false, true, 0, maxFee: 100));
        Assert.NotNull(Program.GroupJoinBlock(false, true, 0, maxFee: -1));
    }

    [Fact]
    public void Join_arguments_parse_max_fee_with_its_cap()
    {
        Assert.Equal(("parcel", 99, (string)null), Program.GroupJoinArgs(new[] { "parcel" }));
        Assert.Equal((Xaara.ToString(), 25, (string)null), Program.GroupJoinArgs(new[] { Xaara.ToString(), "max_fee=25" }));
        Assert.NotNull(Program.GroupJoinArgs(new[] { "parcel", "max_fee=100" }).err);
        Assert.NotNull(Program.GroupJoinArgs(new[] { "parcel", "max_fee=lots" }).err);
    }

    [Fact]
    public void The_saved_active_group_wins_after_a_join_else_the_one_before()
    {
        var groups = new Dictionary<UUID, string> { [Xaara] = "Xaara Community", [MyActive] = "Peronaut Residents" };
        Assert.Equal(UUID.Zero, Program.GroupActiveWanted("none", groups, MyActive));          // _active-group.json: none (no tag)
        Assert.Equal(MyActive, Program.GroupActiveWanted(MyActive.ToString(), groups, UUID.Zero));
        Assert.Equal(MyActive, Program.GroupActiveWanted(null, groups, MyActive));            // no saved file
        Assert.Equal(MyActive, Program.GroupActiveWanted("Gone Group", groups, MyActive));    // unresolvable: as before
        // saved 'none', the server made Xaara active on join: restore none
        Assert.Equal((true, true), Program.GroupAfterJoinPlan(true, true, true, Program.GroupActiveWanted("none", groups, UUID.Zero), Xaara));
    }

    [Fact]
    public void After_joining_it_is_hidden_from_my_profile_and_my_active_group_is_kept()
    {
        // joined, shown in profile, active unchanged: hide, do not touch the active group
        Assert.Equal((true, false), Program.GroupAfterJoinPlan(true, true, true, MyActive, MyActive));
        // already hidden: nothing to send
        Assert.Equal((false, false), Program.GroupAfterJoinPlan(true, true, false, MyActive, MyActive));
        // the server made Xaara my active group: restore the previous one
        Assert.Equal((true, true), Program.GroupAfterJoinPlan(true, true, true, MyActive, Xaara));
        Assert.Equal((false, true), Program.GroupAfterJoinPlan(true, true, false, UUID.Zero, Xaara));   // back to none
        // not a member: nothing to hide
        Assert.Equal((false, false), Program.GroupAfterJoinPlan(false, true, true, MyActive, MyActive));
    }

    [Fact]
    public void Join_code_never_activates_the_new_group()
    {
        var src = System.IO.File.ReadAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "../../../../", "galatay-text/GroupPicks.cs"));
        var join = src[src.IndexOf("// ---- group join (2026-11-30")..src.IndexOf("// ---- picks")];
        var calls = System.Text.RegularExpressions.Regex.Matches(join, @"ActivateGroup\(([^)]*)\)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(new[] { "want" }, calls);                            // only the restore of the saved / previous group
        Assert.Contains("SetGroupAcceptNotices(id, notices, false)", join);
        var mcp = System.IO.File.ReadAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "../../../../", "galatay-mcp/McpProgram.cs"));
        Assert.Contains("Name = \"group_join\"", mcp);
        foreach (var t in new[] { "group_invites", "group_accept", "group_decline" }) Assert.Contains($"Name = \"{t}\"", mcp);
    }
}

public class GroupInvitesSelfTestRun
{
    [Fact]
    public void The_group_invites_selftest_passes_offline()
    {
        var m = typeof(Program).GetMethod("GroupInvitesSelfTest", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var r = (string)m.Invoke(null, null)!;
        Assert.Contains(" 0 FAIL", r);
        Assert.Contains("L$100 fee: refused with the fee reported", r);
    }
}
