using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace LoudLock;

/// <summary>
/// Settings kept in %LOCALAPPDATA%\LoudLock\settings.ini, a plain key=value file you can edit by hand while LoudLock
/// is closed. Each device and app gets one line holding its rules and its remembered level.
/// </summary>
internal sealed class Settings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "LoudLock";
    private const string DevicePrefix = "device|";
    private const string AppPrefix = "app|";

    public static readonly string AppDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LoudLock");

    public static string DefaultFilePath => Path.Combine(AppDir, "settings.ini");
    public static string ActivityPath => Path.Combine(AppDir, "activity.log");

    /// <summary>Where this instance saves; null keeps everything in memory (the self-test).</summary>
    public string FilePath;
    public int JumpThresholdPercent = (int)Math.Round(Guard.DefaultJumpThreshold * 100);
    public bool Notify = true;
    public bool Paused;
    public bool FirstRun = true;
    public readonly Dictionary<string, Target> Targets = new(StringComparer.OrdinalIgnoreCase);

    public float JumpThreshold => JumpThresholdPercent / 100f;

    public static Settings InMemory() => new() { FirstRun = false };

    public static Settings Load(string path = null)
    {
        path ??= DefaultFilePath;
        var s = new Settings { FilePath = path };
        try
        {
            if (!File.Exists(path)) return s;
            s.Parse(ReadLines(path));
        }
        catch (IOException)
        {
            // Fall back to defaults.
        }
        catch (UnauthorizedAccessException)
        {
        }
        return s;
    }

    /// <summary>Reads the file, waiting out an editor or antivirus that has it open: falling back to defaults would
    /// lose every rule and remembered level at the next save.</summary>
    private static string[] ReadLines(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllLines(path);
            }
            catch (IOException) when (attempt < 10)
            {
                System.Threading.Thread.Sleep(50);
            }
        }
    }

    /// <summary>Where a line's key ends. An exe name can contain "=", so target lines are split at their first field.</summary>
    private static int KeyEnd(string line)
    {
        bool target = line.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase) || line.StartsWith(AppPrefix, StringComparison.OrdinalIgnoreCase);
        int type = target ? line.IndexOf("=type=", StringComparison.OrdinalIgnoreCase) : -1;
        int name = target ? line.IndexOf("=name=", StringComparison.OrdinalIgnoreCase) : -1;
        if (type >= 0 && (name < 0 || type < name)) return type;
        return name >= 0 ? name : line.IndexOf('=');
    }

    public void Parse(IEnumerable<string> lines)
    {
        FirstRun = false;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            int eq = KeyEnd(line);
            if (eq <= 0) continue;
            string key = line.Substring(0, eq).Trim();
            string value = line.Substring(eq + 1).Trim();
            if (key.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase))
                ParseTarget(key.Substring(DevicePrefix.Length), value, isApp: false);
            else if (key.StartsWith(AppPrefix, StringComparison.OrdinalIgnoreCase))
                ParseTarget(key.Substring(AppPrefix.Length), value, isApp: true);
            else
                switch (key.ToLowerInvariant())
                {
                    case "jumpthreshold":
                        JumpThresholdPercent = ParseInt(value, JumpThresholdPercent, 5, 95);
                        break;
                    case "notify":
                        Notify = ParseBool(value);
                        break;
                    case "paused":
                        Paused = ParseBool(value);
                        break;
                }
        }
    }

    private void ParseTarget(string key, string value, bool isApp)
    {
        if (key.Length == 0) return;
        var fields = value.Split(';')
            .Select(f => f.Split(new[] { '=' }, 2))
            .Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim().ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First()[1].Trim());
        string get(string name) => fields.TryGetValue(name, out var v) ? v : "";

        var kind = isApp ? TargetKind.App : get("type") == "input" ? TargetKind.Input : TargetKind.Output;
        string name = get("name");
        var t = new Target(kind, isApp ? key.ToLowerInvariant() : key, name.Length > 0 ? name : key)
        {
            Cap = ParseLevel(get("cap")),
            Lock = ParseLevel(get("lock")),
            Accepted = ParseLevel(get("level")),
        };
        if (fields.ContainsKey("guard")) t.JumpGuard = ParseBool(get("guard"));
        if (fields.ContainsKey("restore")) t.Restore = ParseBool(get("restore"));
        Targets[t.Key] = t;
    }

    public IEnumerable<string> Serialize()
    {
        yield return "# LoudLock settings. Edit while LoudLock is closed; the LoudLock window changes the rest.";
        yield return "# Rises bigger than this many percentage points that you didn't make are undone.";
        yield return "jumpThreshold=" + JumpThresholdPercent.ToString(CultureInfo.InvariantCulture);
        yield return "notify=" + (Notify ? "true" : "false");
        yield return "paused=" + (Paused ? "true" : "false");
        yield return "# One line per device and app: cap = highest level, lock = level held exactly, guard = undo jumps,";
        yield return "# restore = go back to the remembered level when it appears, level = remembered level. Levels are percent.";
        foreach (var t in Targets.Values.OrderBy(t => t.Kind).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            var parts = new List<string>();
            if (t.Kind != TargetKind.App) parts.Add("type=" + (t.Kind == TargetKind.Input ? "input" : "output"));
            parts.Add("name=" + t.Name.Replace(";", ",").Replace("=", "-").Replace('\r', ' ').Replace('\n', ' '));
            parts.Add("cap=" + FormatLevel(t.Cap));
            parts.Add("lock=" + FormatLevel(t.Lock));
            parts.Add("guard=" + (t.JumpGuard ? "1" : "0"));
            parts.Add("restore=" + (t.Restore ? "1" : "0"));
            parts.Add("level=" + FormatLevel(t.Accepted));
            yield return (t.Kind == TargetKind.App ? AppPrefix : DevicePrefix) + t.Key + "=" + string.Join(";", parts);
        }
    }

    private string _saved;

    public void Save()
    {
        if (FilePath == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            string temp = FilePath + ".tmp";
            // Volumes get reported far more often than something here changes.
            string text = string.Join(Environment.NewLine, Serialize()) + Environment.NewLine;
            if (text == _saved && File.Exists(FilePath)) return;
            File.WriteAllText(temp, text);
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
            else File.Move(temp, FilePath);
            _saved = text;
            FirstRun = false;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunValue, "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --tray");
            else key.DeleteValue(RunValue, false);
        }
    }

    public static float? ParseLevel(string value) =>
        double.TryParse(value.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0 && v <= 100
            ? (float)(v / 100)
            : null;

    public static string FormatLevel(float? level) =>
        level is float l ? Math.Round(l * 100, 1).ToString(CultureInfo.InvariantCulture) : "";

    private static bool ParseBool(string value) => value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static int ParseInt(string value, int fallback, int min, int max) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= min && v <= max ? v : fallback;
}
