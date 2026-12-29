using System;
using LoudLock;
using Xunit;

namespace LoudLock.Tests;

public class GuardTests
{
    private static readonly DateTime Now = new(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc);
    private const float Threshold = 0.25f;

    private static Target Output(float accepted) => new(TargetKind.Output, "{0.0.0.00000000}.{abc}", "Headphones") { Accepted = accepted };

    [Fact]
    public void ProgramJumpTo100IsUndone()
    {
        var t = Output(0.20f);
        var d = Guard.OnChange(t, 1.0f, byUser: false, Threshold, Now);
        Assert.Equal(ActionKind.BlockedJump, d.Action);
        Assert.Equal(0.20f, d.To, 3);
        Assert.Equal(0.20f, t.Accepted!.Value, 3);
        Assert.Equal(1.0f, t.Blocked!.Value, 3);
    }

    [Fact]
    public void UserJumpIsAccepted()
    {
        var t = Output(0.20f);
        var d = Guard.OnChange(t, 1.0f, byUser: true, Threshold, Now);
        Assert.False(d.Acts);
        Assert.Equal(1.0f, t.Accepted!.Value, 3);
    }

    [Fact]
    public void SmallRiseByProgramIsAccepted()
    {
        var t = Output(0.20f);
        Assert.False(Guard.OnChange(t, 0.40f, byUser: false, Threshold, Now).Acts);
        Assert.Equal(0.40f, t.Accepted!.Value, 3);
    }

    [Fact]
    public void RiseOfExactlyTheThresholdIsAccepted()
    {
        var t = Output(0.50f);
        Assert.False(Guard.OnChange(t, 0.75f, byUser: false, Threshold, Now).Acts);
    }

    [Fact]
    public void DropsAreAlwaysAccepted()
    {
        var t = Output(0.80f);
        Assert.False(Guard.OnChange(t, 0.05f, byUser: false, Threshold, Now).Acts);
        Assert.Equal(0.05f, t.Accepted!.Value, 3);
    }

    [Fact]
    public void SeriesOfSmallStepsIsAcceptedAsTheUserDragging()
    {
        // A program can't sneak past the threshold in one go, but steps that each stay under it are allowed:
        // that's what dragging a slider looks like when the drag isn't recognised as the user's.
        var t = Output(0.20f);
        for (float l = 0.22f; l <= 1.0f; l += 0.02f) Assert.False(Guard.OnChange(t, l, false, Threshold, Now).Acts);
    }

    [Fact]
    public void JumpGuardOffLetsJumpsThrough()
    {
        var t = Output(0.20f);
        t.JumpGuard = false;
        Assert.False(Guard.OnChange(t, 1.0f, false, Threshold, Now).Acts);
    }

    [Fact]
    public void CapHoldsEvenTheUser()
    {
        var t = Output(0.40f);
        t.Cap = 0.60f;
        var d = Guard.OnChange(t, 0.70f, byUser: true, Threshold, Now);
        Assert.Equal(ActionKind.Capped, d.Action);
        Assert.Equal(0.60f, d.To, 3);
        Assert.Equal(0.60f, t.Accepted!.Value, 3);
    }

    [Fact]
    public void JumpUnderACapGoesBackToTheUsersLevelNotTheCap()
    {
        var t = Output(0.20f);
        t.Cap = 0.80f;
        var d = Guard.OnChange(t, 1.0f, false, Threshold, Now);
        Assert.Equal(ActionKind.BlockedJump, d.Action);
        Assert.Equal(0.20f, d.To, 3);
    }

    [Fact]
    public void LockPutsAnyChangeBack()
    {
        var mic = new Target(TargetKind.Input, "mic", "Microphone") { Lock = 0.80f };
        Assert.Equal(ActionKind.Locked, Guard.OnChange(mic, 0.45f, byUser: false, Threshold, Now).Action);
        Assert.Equal(ActionKind.Locked, Guard.OnChange(mic, 1.0f, byUser: true, Threshold, Now).Action);
        Assert.False(Guard.OnChange(mic, 0.802f, false, Threshold, Now).Acts);
    }

    [Fact]
    public void InputsDontUndoJumpsByDefault()
    {
        var mic = new Target(TargetKind.Input, "mic", "Microphone") { Accepted = 0.2f };
        Assert.False(Guard.OnChange(mic, 1.0f, false, Threshold, Now).Acts);
        Assert.False(mic.Restore);
    }

    [Fact]
    public void ReconnectedDeviceIsTurnedDownToItsLevel()
    {
        var t = Output(0.30f);
        var d = Guard.OnAppear(t, 1.0f);
        Assert.Equal(ActionKind.Restored, d.Action);
        Assert.Equal(0.30f, d.To, 3);
    }

    [Fact]
    public void ReconnectedDeviceIsNeverTurnedUp()
    {
        var t = Output(0.60f);
        Assert.False(Guard.OnAppear(t, 0.10f).Acts);
        Assert.Equal(0.10f, t.Accepted!.Value, 3);
    }

    [Fact]
    public void NewDeviceIsLeftAlone()
    {
        var t = new Target(TargetKind.Output, "new", "Speakers");
        Assert.False(Guard.OnAppear(t, 0.9f).Acts);
        Assert.Equal(0.9f, t.Accepted!.Value, 3);
    }

    [Fact]
    public void AppGoesBackToItsRememberedLevelEitherWay()
    {
        var app = new Target(TargetKind.App, "spotify.exe", "Spotify") { Accepted = 0.40f };
        Assert.Equal(0.40f, Guard.OnAppear(app, 1.0f).To, 3);
        Assert.Equal(ActionKind.Restored, Guard.OnAppear(app, 0.10f).Action);
        Assert.False(Guard.OnAppear(app, 0.40f).Acts);
    }

    [Fact]
    public void AppWithRestoreOffIsLeftAlone()
    {
        var app = new Target(TargetKind.App, "game.exe", "Game") { Accepted = 0.40f, Restore = false };
        Assert.False(Guard.OnAppear(app, 1.0f).Acts);
        Assert.Equal(1.0f, app.Accepted!.Value, 3);
    }

    [Fact]
    public void RestoredLevelRespectsTheCap()
    {
        var app = new Target(TargetKind.App, "game.exe", "Game") { Accepted = 0.90f, Cap = 0.50f };
        var d = Guard.OnAppear(app, 1.0f);
        Assert.Equal(0.50f, d.To, 3);
    }

    [Fact]
    public void AllowAcceptsTheBlockedLevel()
    {
        var t = Output(0.20f);
        Guard.OnChange(t, 0.90f, false, Threshold, Now);
        Assert.Equal(0.90f, Guard.Allow(t)!.Value, 3);
        Assert.Equal(0.90f, t.Accepted!.Value, 3);
        Assert.Null(t.Blocked);
        Assert.Null(Guard.Allow(t));
    }

    [Fact]
    public void EnforceAppliesNewRulesAtOnce()
    {
        var t = Output(0.90f);
        t.Cap = 0.5f;
        Assert.Equal(0.5f, Guard.Enforce(t, 0.90f)!.Value, 3);
        Assert.Null(Guard.Enforce(t, 0.30f));
        t.Lock = 0.7f;
        Assert.Equal(0.7f, Guard.Enforce(t, 0.30f)!.Value, 3);
    }

    [Fact]
    public void StormFilterSummarisesAFight()
    {
        var f = new StormFilter(TimeSpan.FromSeconds(10), 3);
        int reported = 0;
        for (int i = 0; i < 10; i++)
            if (f.ShouldReport("dev", Now.AddMilliseconds(i * 100))) reported++;
        Assert.Equal(3, reported);
        Assert.Equal(7, f.TakeSuppressed("dev"));
        Assert.Equal(0, f.TakeSuppressed("dev"));
        Assert.True(f.ShouldReport("dev", Now.AddSeconds(30)));
        Assert.True(f.ShouldReport("other", Now));
    }

    [Fact]
    public void UnlockingKeepsTheLockedLevel()
    {
        // It used to go back to the level from before the lock at the next start.
        var t = Output(0.20f);
        t.Lock = 0.60f;
        Assert.Equal(0.60f, Guard.Enforce(t, 0.20f)!.Value, 3);
        t.Lock = null;
        Assert.False(Guard.OnAppear(t, 0.60f).Acts);
        Assert.False(Guard.OnChange(t, 0.65f, byUser: false, Threshold, Now).Acts);
    }

    [Fact]
    public void AllowingAnOldJumpDoesNotBreakALock()
    {
        var t = Output(0.20f);
        Guard.OnChange(t, 1.0f, byUser: false, Threshold, Now);
        t.Lock = 0.30f;
        Assert.Null(Guard.Allow(t));
    }
}
