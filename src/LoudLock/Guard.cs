using System;
using System.Collections.Generic;

namespace LoudLock;

internal enum TargetKind
{
    Output,
    Input,
    App,
}

internal enum ActionKind
{
    None,
    BlockedJump,
    Capped,
    Locked,
    Restored,
    Allowed,
}

/// <summary>
/// Something with a volume LoudLock looks after: an output device, an input device (microphone) or an app. Holds the
/// user's rules for it and the level LoudLock currently treats as the one the user chose.
/// </summary>
internal sealed class Target
{
    public Target(TargetKind kind, string key, string name)
    {
        Kind = kind;
        Key = key;
        Name = name;
        JumpGuard = kind != TargetKind.Input;
        Restore = kind != TargetKind.Input;
    }

    public TargetKind Kind { get; }
    /// <summary>The device ID, or the app's lower-case exe name ("#system" for system sounds).</summary>
    public string Key { get; }
    public string Name { get; set; }

    /// <summary>Highest allowed level (0-1), or null for no limit.</summary>
    public float? Cap;
    /// <summary>Level to hold exactly (0-1), or null when not locked.</summary>
    public float? Lock;
    /// <summary>Undo sudden rises that the user didn't make.</summary>
    public bool JumpGuard;
    /// <summary>When it (re)appears, put back the level it had last time. Devices are only ever turned down by this.</summary>
    public bool Restore;
    /// <summary>The level the user chose, as far as LoudLock knows. Persisted.</summary>
    public float? Accepted;

    /// <summary>The level last held back as a jump, so the user can allow it afterwards.</summary>
    public float? Blocked;
    public DateTime BlockedAt;

    public bool HasRules => Cap != null || Lock != null || JumpGuard != (Kind != TargetKind.Input) || Restore != (Kind != TargetKind.Input);
}

internal readonly struct Decision
{
    public Decision(ActionKind action, float to)
    {
        Action = action;
        To = to;
    }

    public ActionKind Action { get; }
    /// <summary>The level to set. Only meaningful when <see cref="Action"/> isn't None.</summary>
    public float To { get; }

    public bool Acts => Action != ActionKind.None;

    public static readonly Decision Accept = new(ActionKind.None, 0);
}

/// <summary>
/// The decisions, with no Windows calls in them. A change counts as the user's when it came with signs of a person
/// at the controls (a mouse button held, a volume window in front); everything else is treated as a program's doing.
/// </summary>
internal static class Guard
{
    /// <summary>Level differences below this are rounding, not changes (Windows reports levels as floats).</summary>
    public const float Epsilon = 0.006f;

    /// <summary>Default size of a rise, in fractions of full volume, that counts as a jump.</summary>
    public const float DefaultJumpThreshold = 0.25f;

    /// <summary>Decides what to do after a target's level changed to <paramref name="level"/>.</summary>
    public static Decision OnChange(Target t, float level, bool byUser, float jumpThreshold, DateTime now)
    {
        if (t.Lock is float locked)
        {
            t.Accepted = locked; // so unlocking it later doesn't bring back the level from before the lock
            return Math.Abs(level - locked) > Epsilon ? new Decision(ActionKind.Locked, locked) : Decision.Accept;
        }

        if (t.JumpGuard && !byUser && t.Accepted is float accepted && level - accepted > jumpThreshold + Epsilon)
        {
            t.Blocked = level;
            t.BlockedAt = now;
            return new Decision(ActionKind.BlockedJump, WithinCap(t, accepted));
        }

        if (t.Cap is float cap && level > cap + Epsilon)
        {
            t.Accepted = cap;
            return new Decision(ActionKind.Capped, cap);
        }

        t.Accepted = level;
        return Decision.Accept;
    }

    /// <summary>
    /// Decides what to do when a target shows up: an app starts playing, a device is connected or LoudLock starts.
    /// Apps go back to their remembered level either way; devices are only turned down, never surprised upwards.
    /// </summary>
    public static Decision OnAppear(Target t, float level)
    {
        if (t.Lock is float locked)
        {
            t.Accepted = locked; // so unlocking it later doesn't bring back the level from before the lock
            return Math.Abs(level - locked) > Epsilon ? new Decision(ActionKind.Locked, locked) : Decision.Accept;
        }

        if (t.Restore && t.Accepted is float accepted)
        {
            float target = WithinCap(t, accepted);
            bool upwardAllowed = t.Kind == TargetKind.App;
            if (level > target + Epsilon || (upwardAllowed && level < target - Epsilon))
                return new Decision(ActionKind.Restored, target);
        }

        if (t.Cap is float cap && level > cap + Epsilon)
        {
            t.Accepted = cap;
            return new Decision(ActionKind.Capped, cap);
        }

        t.Accepted = level;
        return Decision.Accept;
    }

    /// <summary>The user said a held-back jump was intended: returns the level to set and accepts it.</summary>
    public static float? Allow(Target t)
    {
        if (t.Blocked is not float blocked || t.Lock != null) return null;
        float level = WithinCap(t, blocked);
        t.Accepted = level;
        t.Blocked = null;
        return level;
    }

    /// <summary>The user changed the rules: returns the level to set now, if the current one breaks them.</summary>
    public static float? Enforce(Target t, float level)
    {
        if (t.Lock is float locked)
        {
            t.Accepted = locked;
            return Math.Abs(level - locked) > Epsilon ? locked : null;
        }
        if (t.Cap is float cap && level > cap + Epsilon)
        {
            t.Accepted = cap;
            return cap;
        }
        return null;
    }

    private static float WithinCap(Target t, float level) => t.Cap is float cap ? Math.Min(level, cap) : level;

    public static string Percent(float level) => Math.Round(level * 100) + "%";
}

/// <summary>
/// Counts how often LoudLock had to step in on each target. When a driver or program keeps forcing a level many times
/// a second, the volume is still corrected every time, but the activity list and notifications get one summary line.
/// </summary>
internal sealed class StormFilter
{
    private readonly TimeSpan _window;
    private readonly int _limit;
    private readonly Dictionary<string, Queue<DateTime>> _recent = new();
    private readonly Dictionary<string, int> _suppressed = new();

    public StormFilter(TimeSpan window, int limit)
    {
        _window = window;
        _limit = limit;
    }

    /// <summary>True if this action should be reported; false while a storm is being summarised.</summary>
    public bool ShouldReport(string key, DateTime now)
    {
        if (!_recent.TryGetValue(key, out var q)) _recent[key] = q = new Queue<DateTime>();
        while (q.Count > 0 && now - q.Peek() > _window) q.Dequeue();
        q.Enqueue(now);
        if (q.Count <= _limit) return true;
        _suppressed[key] = (_suppressed.TryGetValue(key, out int n) ? n : 0) + 1;
        return false;
    }

    /// <summary>How many reports were held back for the key since the last call; resets the count.</summary>
    public int TakeSuppressed(string key)
    {
        if (!_suppressed.TryGetValue(key, out int n)) return 0;
        _suppressed.Remove(key);
        return n;
    }
}
