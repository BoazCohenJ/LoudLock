using System;
using System.IO;
using System.Linq;
using LoudLock;
using Xunit;

namespace LoudLock.Tests;

public class SettingsAndActivityTests
{
    [Fact]
    public void SettingsRoundTrip()
    {
        var s = Settings.InMemory();
        s.JumpThresholdPercent = 30;
        s.Notify = false;
        s.Targets["{0.0.0.00000000}.{a-b}"] = new Target(TargetKind.Output, "{0.0.0.00000000}.{a-b}", "Speakers (Realtek; HD)") { Cap = 0.8f, Accepted = 0.355f };
        s.Targets["{0.0.1.00000000}.{c}"] = new Target(TargetKind.Input, "{0.0.1.00000000}.{c}", "Mic=1") { Lock = 0.9f };
        s.Targets["spotify.exe"] = new Target(TargetKind.App, "spotify.exe", "Spotify") { Accepted = 0.4f, JumpGuard = false };

        var back = Settings.InMemory();
        back.Parse(s.Serialize());

        Assert.Equal(30, back.JumpThresholdPercent);
        Assert.False(back.Notify);
        var spk = back.Targets["{0.0.0.00000000}.{a-b}"];
        Assert.Equal(TargetKind.Output, spk.Kind);
        Assert.Equal("Speakers (Realtek, HD)", spk.Name);
        Assert.Equal(0.8f, spk.Cap!.Value, 3);
        Assert.Equal(0.355f, spk.Accepted!.Value, 3);
        Assert.True(spk.JumpGuard);
        var mic = back.Targets["{0.0.1.00000000}.{c}"];
        Assert.Equal(TargetKind.Input, mic.Kind);
        Assert.Equal(0.9f, mic.Lock!.Value, 3);
        Assert.False(mic.JumpGuard);
        var app = back.Targets["spotify.exe"];
        Assert.Equal(TargetKind.App, app.Kind);
        Assert.False(app.JumpGuard);
        Assert.True(app.Restore);
        Assert.Null(app.Cap);
    }

    [Fact]
    public void BadValuesFallBackToDefaults()
    {
        var s = Settings.InMemory();
        s.Parse(new[] { "jumpThreshold=400", "device|x=type=output;cap=abc;lock=150;guard=yes", "garbage", "app|=level=5" });
        Assert.Equal(25, s.JumpThresholdPercent);
        var x = s.Targets["x"];
        Assert.Null(x.Cap);
        Assert.Null(x.Lock);
        Assert.False(x.JumpGuard);
        Assert.Single(s.Targets);
    }

    [Fact]
    public void SaveAndLoadFromDisk()
    {
        string path = Path.Combine(Path.GetTempPath(), "loudlock-test-" + Guid.NewGuid() + ".ini");
        try
        {
            var s = Settings.Load(path);
            Assert.True(s.FirstRun);
            s.Targets["chrome.exe"] = new Target(TargetKind.App, "chrome.exe", "Google Chrome") { Accepted = 0.5f };
            s.Save();
            s.Save(); // the second save replaces the file
            var back = Settings.Load(path);
            Assert.False(back.FirstRun);
            Assert.Equal(0.5f, back.Targets["chrome.exe"].Accepted!.Value, 3);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ActivityLineRoundTrip()
    {
        var e = new ActivityEntry
        {
            Time = new DateTime(2026, 10, 31, 10, 0, 5, DateTimeKind.Utc),
            Action = ActionKind.BlockedJump,
            Target = "Headphones\twith tab",
            From = 1f,
            To = 0.2f,
            Context = "in front: chrome.exe; 0.4 s after Headphones connected",
        };
        var back = ActivityEntry.FromLine(e.ToLine());
        Assert.Equal(e.Time, back.Time);
        Assert.Equal(ActionKind.BlockedJump, back.Action);
        Assert.Equal("Headphones with tab", back.Target);
        Assert.Equal(0.2f, back.To, 3);
        Assert.Equal(e.Context, back.Context);
        Assert.Equal("Undid a jump to 100%, back to 20%", back.Describe());
        Assert.Null(ActivityEntry.FromLine("not a line"));
    }

    [Fact]
    public void ActivityLogKeepsTheNewestEntries()
    {
        string path = Path.Combine(Path.GetTempPath(), "loudlock-activity-" + Guid.NewGuid() + ".log");
        try
        {
            var log = new ActivityLog(path);
            for (int i = 0; i < ActivityLog.MaxEntries + 50; i++)
                log.Add(new ActivityEntry { Time = DateTime.UtcNow, Action = ActionKind.Capped, Target = "t" + i, To = 0.5f, From = 0.6f });
            var reopened = new ActivityLog(path);
            var entries = reopened.Snapshot();
            Assert.Equal(ActivityLog.MaxEntries, entries.Count);
            Assert.Equal("t" + (ActivityLog.MaxEntries + 49), entries.Last().Target);
            Assert.Equal(ActivityLog.MaxEntries, File.ReadAllLines(path).Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RecentEventsDescribeWhatJustHappened()
    {
        var r = new RecentEvents();
        var t0 = new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc);
        r.Add(t0, "Old thing");
        r.Add(t0.AddSeconds(9), "Headphones connected");
        r.Add(t0.AddSeconds(9.6), "Spotify started playing");
        string text = r.Describe(t0.AddSeconds(10), "chrome.exe");
        Assert.Equal("in front: chrome.exe; 0.4 s after Spotify started playing; 1.0 s after Headphones connected", text);
        Assert.Equal("", new RecentEvents().Describe(t0, null));
    }

    [Theory]
    [InlineData(true, false, "game.exe", "UnityWndClass", true)]
    [InlineData(false, true, "game.exe", "UnityWndClass", true)]
    [InlineData(false, false, "SndVol.exe", "#32770", true)]
    [InlineData(false, false, "eartrumpet.exe", "x", true)]
    [InlineData(false, false, "explorer.exe", "Shell_TrayWnd", true)]
    [InlineData(false, false, "explorer.exe", "CabinetWClass", false)]
    [InlineData(false, false, "spotify.exe", "Chrome_WidgetWin_0", false)]
    [InlineData(false, false, "someapp.exe", "Shell_TrayWnd", false)]
    [InlineData(false, false, null, null, false)]
    public void UserSignalsTellPeopleFromPrograms(bool mouse, bool key, string exe, string cls, bool expected)
    {
        Assert.Equal(expected, UserSignals.IsUser(mouse, key, exe, cls));
    }

    [Fact]
    public void OddNamesRoundTrip()
    {
        var s = Settings.InMemory();
        s.Targets["a=b.exe"] = new Target(TargetKind.App, "a=b.exe", "Two\r\nlines") { Cap = 0.5f };
        var back = Settings.InMemory();
        back.Parse(string.Join("\n", s.Serialize()).Split('\n'));
        Assert.Single(back.Targets);
        Assert.Equal(0.5f, back.Targets["a=b.exe"].Cap!.Value, 3);
    }

    [Fact]
    public void LoadWaitsForALockedFile()
    {
        string path = Path.Combine(Path.GetTempPath(), "loudlock-test-" + Guid.NewGuid() + ".ini");
        File.WriteAllText(path, "jumpThreshold=40");
        var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = System.Threading.Tasks.Task.Run(() =>
        {
            System.Threading.Thread.Sleep(150);
            held.Dispose();
        });
        Assert.Equal(40, Settings.Load(path).JumpThresholdPercent);
        release.Wait();
        File.Delete(path);
    }
}
