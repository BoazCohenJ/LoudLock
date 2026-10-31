using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace LoudLock;

/// <summary>One thing LoudLock did, with what was going on at the time.</summary>
internal sealed class ActivityEntry
{
    public DateTime Time;
    public ActionKind Action;
    public string Target;
    public float From;
    public float To;
    public string Context;
    /// <summary>The target's key, so a held-back jump can be allowed from the notification.</summary>
    public string TargetKey;
    public TargetKind Kind;

    public string Describe() => Action switch
    {
        ActionKind.BlockedJump => $"Undid a jump to {Guard.Percent(From)}, back to {Guard.Percent(To)}",
        ActionKind.Capped => $"Held {Guard.Percent(From)} down to the {Guard.Percent(To)} limit",
        ActionKind.Locked => $"Put {Guard.Percent(From)} back to the locked {Guard.Percent(To)}",
        ActionKind.Restored => $"Set {Guard.Percent(From)} back to the remembered {Guard.Percent(To)}",
        ActionKind.Allowed => $"Allowed {Guard.Percent(To)} at your request",
        _ => Context,
    };

    public string ToLine() => string.Join("\t",
        Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        Action.ToString(),
        Clean(Target),
        Settings.FormatLevel(From),
        Settings.FormatLevel(To),
        Clean(Context));

    public static ActivityEntry FromLine(string line)
    {
        var p = line.Split('\t');
        if (p.Length < 6) return null;
        if (!DateTime.TryParseExact(p[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)) return null;
        if (!Enum.TryParse(p[1], out ActionKind action)) return null;
        return new ActivityEntry
        {
            Time = time.ToUniversalTime(),
            Action = action,
            Target = p[2],
            From = Settings.ParseLevel(p[3]) ?? 0,
            To = Settings.ParseLevel(p[4]) ?? 0,
            Context = p[5],
        };
    }

    private static string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}

/// <summary>The activity list: kept in memory for the window and appended to activity.log (tab-separated).</summary>
internal sealed class ActivityLog
{
    public const int MaxEntries = 2000;
    private readonly string _path;
    private readonly List<ActivityEntry> _entries = new();

    public ActivityLog(string path)
    {
        _path = path;
        if (path == null) return;
        try
        {
            if (!File.Exists(path)) return;
            var lines = File.ReadAllLines(path);
            if (lines.Length > MaxEntries)
            {
                lines = lines.Skip(lines.Length - MaxEntries).ToArray();
                File.WriteAllLines(path, lines);
            }
            _entries.AddRange(lines.Select(ActivityEntry.FromLine).Where(e => e != null));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public event Action<ActivityEntry> Added;

    public IReadOnlyList<ActivityEntry> Snapshot()
    {
        lock (_entries) return _entries.ToArray();
    }

    public void Add(ActivityEntry e)
    {
        lock (_entries)
        {
            _entries.Add(e);
            if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
        }
        if (_path != null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.AppendAllText(_path, e.ToLine() + Environment.NewLine);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        Added?.Invoke(e);
    }
}

/// <summary>
/// Remembers what just happened (a device connected, an app started playing) so each correction can say what was
/// going on. Windows doesn't record which program changed a volume, so this is context, not proof.
/// </summary>
internal sealed class RecentEvents
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private readonly List<(DateTime time, string text)> _events = new();

    public void Add(DateTime now, string text)
    {
        lock (_events)
        {
            _events.RemoveAll(e => now - e.time > Window);
            _events.Add((now, text));
        }
    }

    /// <summary>"in front: chrome.exe; 0.4 s after Headphones connected". Most recent event first.</summary>
    public string Describe(DateTime now, string foregroundExe)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(foregroundExe)) parts.Add("in front: " + foregroundExe);
        lock (_events)
            parts.AddRange(_events
                .Where(e => now - e.time <= Window && e.time <= now)
                .OrderByDescending(e => e.time)
                .Take(3)
                .Select(e => $"{(now - e.time).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s after {e.text}"));
        return string.Join("; ", parts);
    }
}

/// <summary>Signs that a person, not a program, made a volume change.</summary>
internal static class UserSignals
{
    /// <summary>Programs whose windows are volume controls: a change while one is in front is the user's.</summary>
    private static readonly HashSet<string> VolumeApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "sndvol.exe", "systemsettings.exe", "eartrumpet.exe", "shellexperiencehost.exe", "shellhost.exe", "loudlock.exe",
        "mmsys.cpl", "rundll32.exe",
    };

    /// <summary>The taskbar, where scrolling or clicking on the speaker icon changes the volume.</summary>
    private static readonly HashSet<string> TaskbarClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "ControlCenterWindow", "Windows.UI.Core.CoreWindow", "TopLevelWindowForOverflowXamlIsland",
        "XamlExplorerHostIslandWindow",
    };

    public static bool IsUser(bool mouseDown, bool volumeKey, string foregroundExe, string foregroundClass)
    {
        if (mouseDown || volumeKey) return true;
        if (foregroundExe != null && VolumeApps.Contains(foregroundExe)) return true;
        return foregroundClass != null && TaskbarClasses.Contains(foregroundClass) && (foregroundExe == null || foregroundExe == "explorer.exe" || VolumeApps.Contains(foregroundExe));
    }
}
