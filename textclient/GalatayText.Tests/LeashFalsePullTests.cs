using Xunit;
using P = GalatayText.Program;
namespace GalatayText.Tests;

// 2026-11-02 15:48: her own wander leg toward the patio read as a collar pull toward David ("I did not leash you")
public class LeashFalsePullTests
{
    static readonly DateTime Now = new(2026, 11, 2, 15, 48, 9);
    [Fact] public void WanderLegCoastIsOwnMovement()
    {
        Assert.True(P.OwnMoveOrCoast(false, Now, Now.AddSeconds(-2)));    // a leg/stand just ended: still momentum
        Assert.False(P.OwnMoveOrCoast(false, Now, Now.AddSeconds(-10)));
        Assert.True(P.OwnMoveOrCoast(true, Now, DateTime.MinValue));
    }
    // 2026-12-06 17:03: the login placement walk (server autopilot, no control flags) read as "PULL toward David ... no own movement"
    [Fact] public void ClientDrivenWalkIsOwnMovement_AutopilotOrLoginPlacement()
    {
        Assert.True(P.OwnWalkRunning(true, false));
        Assert.True(P.OwnWalkRunning(false, true));
        Assert.False(P.OwnWalkRunning(false, false));
        var me = new LibreMetaverse.Vector3(220.6f, 74.4f, 28.9f); var david = new[] { (LibreMetaverse.UUID.Random(), new LibreMetaverse.Vector3(218.3f, 72.8f, 29.1f)) };
        var vel = new LibreMetaverse.Vector3(-2.6f, -1.8f, 0);                              // 3.2 m/s straight at him: a pull if it were not my own walk
        Assert.NotNull(P.LeashPullToward(me, vel, david, false));
        Assert.Null(P.LeashPullToward(me, vel, david, P.OwnMoveOrCoast(P.OwnWalkRunning(true, false), Now, DateTime.MinValue)));
    }
    [Fact] public void MyOwnWalkStopCoastsForAFewSeconds()
    {
        Assert.True(P.OwnMoveOrCoast(false, Now, Now.AddSeconds(-1)));                      // a walk leg/stop just now (NoteOwnWalk)
    }
    [Fact] public void PullWithoutCollarEvidenceIsNoLeash()
    {
        Assert.False(P.PullLeashHasEvidence(Now, DateTime.MinValue));      // the 15:48 case: no chain, no collar text
        Assert.True(P.PullLeashHasEvidence(Now, Now.AddSeconds(-30)));     // collar chain/leash text a moment ago
        Assert.False(P.PullLeashHasEvidence(Now, Now.AddMinutes(-10)));
    }
    [Fact] public void PullOnlyLeashGoesStale()
    {
        const string how = "collar pull (invisible leash?)";
        Assert.True(P.PullLeashStale(how, Now, Now.AddMinutes(-2), DateTime.MinValue));
        Assert.False(P.PullLeashStale(how, Now, Now.AddSeconds(-20), DateTime.MinValue));   // still being pulled
        Assert.False(P.PullLeashStale(how, Now, Now.AddMinutes(-2), Now.AddSeconds(-10)));  // collar evidence lately
        Assert.False(P.PullLeashStale("particle chain", Now, Now.AddMinutes(-2), DateTime.MinValue));
        Assert.True(P.PullLeashStale(how, Now, DateTime.MinValue, DateTime.MinValue));      // restored after a relog, no pull since
    }
}
