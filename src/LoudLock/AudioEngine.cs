using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace LoudLock;

/// <summary>A device or app as the window shows it.</summary>
internal sealed class TargetView
{
    public string Key;
    public string Name;
    public TargetKind Kind;
    /// <summary>Current level, or null when the device isn't connected or the app isn't playing.</summary>
    public float? Level;
    public bool Muted;
    public bool IsDefault;
    public float? Cap;
    public float? Lock;
    public bool JumpGuard;
    public bool Restore;
    public float? Remembered;
    public float? Blocked;
}

/// <summary>A volume change as <c>--watch</c> prints it.</summary>
internal sealed class Observation
{
    public string Name;
    public float Level;
    public bool ByUser;
    public string Context;
}

/// <summary>
/// Watches every audio device and app session through Windows Core Audio and applies <see cref="Guard"/>'s decisions.
/// All COM work happens on one MTA worker thread; Windows' callbacks only note what happened (and whether someone is at
/// the controls right then) and queue it.
/// </summary>
internal sealed class AudioEngine : IDisposable
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(2);
    private const string SystemSoundsKey = "#system";

    private readonly Settings _settings;
    private readonly ActivityLog _log;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _worker;
    private readonly Dictionary<string, DeviceEntry> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly RecentEvents _recent = new();
    private readonly StormFilter _storm = new(TimeSpan.FromSeconds(10), 5);
    private readonly HashSet<Guid> _trusted = new();
    private readonly int _ownPid = Process.GetCurrentProcess().Id;
    private IMMDeviceEnumerator _enumerator;
    private DeviceNotifier _deviceNotifier;
    private Timer _saveTimer;
    private volatile bool _paused;
    private bool _dirty, _disposed;

    /// <summary>Marks LoudLock's own changes so the notifications they cause are ignored.</summary>
    public readonly Guid OwnContext = Guid.NewGuid();

    public AudioEngine(Settings settings, ActivityLog log)
    {
        _settings = settings;
        _log = log;
        _paused = settings.Paused;
        _worker = new Thread(Work) { IsBackground = true, Name = "LoudLock audio" };
        _worker.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Something changed that the window shows (a level, a device, a rule).</summary>
    public event Action Changed;

    /// <summary>LoudLock stepped in (or the user allowed a jump).</summary>
    public event Action<ActivityEntry> Acted;

    /// <summary>For tests: how a change is judged user-made. Defaults to the live mouse, keyboard and foreground checks.</summary>
    public Func<bool> UserCheck = () =>
    {
        var (exe, cls) = Native.Foreground();
        return UserSignals.IsUser(Native.MouseButtonDown, Native.VolumeKeyDown, exe, cls);
    };

    /// <summary>Only report changes through <see cref="Observed"/>; never change anything.</summary>
    public bool WatchOnly;

    public event Action<Observation> Observed;

    public bool Paused => _paused;

    /// <summary>Changes made with this event context count as the user's (the self-test's stand-in for a person).</summary>
    public void Trust(Guid context) => Post(() => _trusted.Add(context));

    public void Start()
    {
        _worker.Start();
        Post(Init);
        _saveTimer = new Timer(_ => Post(Tick), null, SaveDelay, SaveDelay);
    }

    /// <param name="paused">Stop or resume protecting.</param>
    /// <param name="remember">Keep it that way after a restart. The self-test pauses without this.</param>
    public void SetPaused(bool paused, bool remember = true)
    {
        // Set at once so the tray and window show it; the worker does the rest.
        bool was = _paused;
        _paused = paused;
        Post(() => ApplyPause(was, paused, remember));
    }

    private void ApplyPause(bool was, bool paused, bool remember)
    {
        if (remember && _settings.Paused != paused)
        {
            _settings.Paused = paused;
            MarkDirty();
        }
        if (was == paused || paused) return;
        // Coming back: whatever the levels are now is what the user wants, as far as limits and locks allow.
        foreach (var d in _devices.Values)
        {
            if (TryGetLevel(d, out float level, out _)) d.Target.Accepted = level;
            foreach (var s in d.Sessions.Values)
                if (TryGetLevel(s, out float sl)) s.Target.Accepted = sl;
        }
        foreach (var t in _settings.Targets.Values.ToList()) Enforce(t, "protection was resumed");
        MarkDirty();
    }

    private void Enforce(Target t, string why)
    {
        foreach (var (level, set) in LiveLevels(t))
            if (Guard.Enforce(t, level) is float to)
            {
                set(to);
                Report(t, t.Lock != null ? ActionKind.Locked : ActionKind.Capped, level, to, why);
            }
    }

    /// <summary>Saves the settings on the worker thread, which is the one that changes them.</summary>
    public void SaveSettings() => Post(() =>
    {
        MarkDirty();
        SaveIfDirty();
    });

    public List<TargetView> Snapshot() => Call(() =>
    {
        var views = new List<TargetView>();
        string defaultOut = DefaultId(DataFlow.Render), defaultIn = DefaultId(DataFlow.Capture);
        var appLevels = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        // An app's level as shown is the one on the default output, else on any device it plays on.
        foreach (var d in _devices.Values.OrderBy(d => d.Id == defaultOut ? 0 : 1))
        {
            TryGetLevel(d, out float level, out bool muted);
            views.Add(View(d.Target, level, muted, d.Id == defaultOut || d.Id == defaultIn));
            foreach (var s in d.Sessions.Values)
                if (!appLevels.ContainsKey(s.Target.Key) && TryGetLevel(s, out float sl)) appLevels[s.Target.Key] = sl;
        }
        foreach (var t in _settings.Targets.Values)
        {
            if (t.Kind == TargetKind.App)
                views.Add(View(t, appLevels.TryGetValue(t.Key, out float l) ? l : null, false, false));
            else if (!_devices.ContainsKey(t.Key))
                views.Add(View(t, null, false, false));
        }
        return views;
    }, new List<TargetView>());

    /// <summary>Changes a target's rules, then corrects its level at once if it now breaks them.</summary>
    public void UpdateRules(string key, Action<Target> change) => Post(() =>
    {
        if (!_settings.Targets.TryGetValue(key, out var t)) return;
        change(t);
        MarkDirty();
        // While paused the rules only wait; resuming applies them.
        if (!_paused) Enforce(t, "you changed the rules");
        Changed?.Invoke();
    });

    /// <summary>Removes an app's remembered level and rules.</summary>
    public void Forget(string key) => Post(() =>
    {
        if (_settings.Targets.TryGetValue(key, out var t) && t.Kind == TargetKind.App)
        {
            _settings.Targets.Remove(key);
            foreach (var d in _devices.Values)
                foreach (var s in d.Sessions.Values.Where(s => s.Target == t))
                    s.Target = AppTarget(s.Key, s.Name);
            MarkDirty();
            Changed?.Invoke();
        }
    });

    /// <summary>Lets the last held-back jump through, if there was one in the last few minutes.</summary>
    public void AllowLastJump(string key = null) => Post(() =>
    {
        var t = key != null && _settings.Targets.TryGetValue(key, out var k)
            ? k
            : _settings.Targets.Values.Where(x => x.Blocked != null).OrderByDescending(x => x.BlockedAt).FirstOrDefault();
        if (t == null || DateTime.UtcNow - t.BlockedAt > TimeSpan.FromMinutes(10)) return;
        float? from = LiveLevels(t).Select(l => (float?)l.level).FirstOrDefault();
        if (Guard.Allow(t) is not float to) return;
        foreach (var (_, set) in LiveLevels(t)) set(to);
        Report(t, ActionKind.Allowed, from ?? to, to, "you allowed it");
        MarkDirty();
        Changed?.Invoke();
    });

    public bool HasRecentBlock => Call(() => _settings.Targets.Values.Any(t => t.Blocked != null && DateTime.UtcNow - t.BlockedAt < TimeSpan.FromMinutes(10)), false);

    /// <summary>Runs queued work and waits for it, so callers see its effects. Used by the self-test.</summary>
    public void Flush() => Call(() => true, false);

    public void Dispose()
    {
        if (_disposed) return;
        _saveTimer?.Dispose();
        Call(() =>
        {
            SaveIfDirty();
            Disconnect();
            return true;
        }, false);
        _disposed = true;
        _queue.CompleteAdding();
    }

    // ---- worker thread ----

    private void Work()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (COMException)
            {
                // A device or session went away mid-call; the next notification puts things right.
            }
            catch (InvalidCastException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine("LoudLock: " + ex);
            }
        }
    }

    private void Post(Action action)
    {
        if (_queue.IsAddingCompleted) return;
        try
        {
            _queue.Add(action);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private T Call<T>(Func<T> func, T fallback)
    {
        if (Thread.CurrentThread == _worker) return func();
        T result = fallback;
        using var done = new ManualResetEventSlim();
        Post(() =>
        {
            try
            {
                result = func();
            }
            finally
            {
                done.Set();
            }
        });
        return done.Wait(TimeSpan.FromSeconds(5)) ? result : fallback;
    }

    private void Init()
    {
        ScheduleRetry(); // in case Windows Audio isn't up yet and this throws
        _enumerator = CoreAudio.CreateEnumerator();
        _deviceNotifier = new DeviceNotifier(this);
        CoreAudio.Check(_enumerator.RegisterEndpointNotificationCallback(_deviceNotifier));
        RefreshDevices();
    }

    private void Disconnect()
    {
        foreach (var d in _devices.Values.ToList()) Drop(d);
        try
        {
            if (_deviceNotifier != null) _enumerator?.UnregisterEndpointNotificationCallback(_deviceNotifier);
        }
        catch (COMException)
        {
        }
        Release(_enumerator);
        _enumerator = null;
        _deviceNotifier = null;
    }

    /// <summary>
    /// If the Windows Audio service is restarted (by a driver update, a crash or a "fix my sound" guide), every object we
    /// hold goes dead and no notification ever arrives again. Notice that and connect again, or protection would
    /// silently be off until LoudLock is restarted. Also covers audio not being ready yet at sign-in.
    /// </summary>
    private void Tick()
    {
        SaveIfDirty();
        bool dead = _devices.Values.Any(d => d.WasReadable && !TryGetLevel(d, out _, out _));
        if (!dead && (_retryAt == null || DateTime.UtcNow < _retryAt)) return;
        Reconnect();
    }

    internal void Reconnect()
    {
        Disconnect();
        Init();
    }

    /// <summary>Tries again soon, then less and less often, so a device that never opens costs next to nothing.</summary>
    private void ScheduleRetry()
    {
        _retryAt = DateTime.UtcNow + _retryDelay;
        _retryDelay = TimeSpan.FromSeconds(Math.Min(_retryDelay.TotalSeconds * 2, 300));
    }

    private DateTime? _retryAt;
    private TimeSpan _retryDelay = SaveDelay;

    private void RefreshDevices()
    {
        if (_enumerator == null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool complete = true;
        CoreAudio.Check(_enumerator.EnumAudioEndpoints(DataFlow.All, DeviceState.Active, out var collection));
        try
        {
            collection.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) < 0 || device == null) continue;
                device.GetId(out string id);
                seen.Add(id);
                if (_devices.ContainsKey(id))
                {
                    Marshal.ReleaseComObject(device);
                    continue;
                }
                try
                {
                    Add(id, device, announce: _started);
                }
                catch (COMException)
                {
                    complete = false;
                    Marshal.ReleaseComObject(device);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(collection);
        }
        foreach (var gone in _devices.Values.Where(d => !seen.Contains(d.Id)).ToList()) Drop(gone);
        _started = true;
        if (complete)
        {
            _retryAt = null;
            _retryDelay = SaveDelay;
        }
        else if (_retryAt == null)
        {
            ScheduleRetry();
        }
        Changed?.Invoke();
    }

    private bool _started;
    private (string, ActionKind, double, double) _lastReport;
    private DateTime _lastReportAt;

    private void Add(string id, IMMDevice device, bool announce)
    {
        var flow = CoreAudio.FlowOf(device);
        string name = CoreAudio.FriendlyName(device) ?? (flow == DataFlow.Capture ? "Microphone" : "Speakers");
        var kind = flow == DataFlow.Capture ? TargetKind.Input : TargetKind.Output;
        if (!_settings.Targets.TryGetValue(id, out var target))
        {
            target = new Target(kind, id, name);
            _settings.Targets[id] = target;
        }
        target.Name = name;

        var d = new DeviceEntry { Id = id, Device = device, Flow = flow, Target = target };
        d.Volume = CoreAudio.Activate<IAudioEndpointVolume>(device, CoreAudio.IidAudioEndpointVolume);
        d.Callback = new EndpointCallback(this, id);
        CoreAudio.Check(d.Volume.RegisterControlChangeNotify(d.Callback));
        _devices[id] = d;
        d.WasReadable = TryGetLevel(d, out _, out _);

        if (announce) _recent.Add(DateTime.UtcNow, name + " connected");
        if (!_paused && !WatchOnly && TryGetLevel(d, out float level, out _)) Act(target, Guard.OnAppear(target, level), level, l => SetLevel(d, l), announce ? "it was connected" : "LoudLock started");

        if (flow == DataFlow.Render)
        {
            try
            {
                d.Sessions = new Dictionary<IntPtr, SessionEntry>();
                d.Manager = CoreAudio.Activate<IAudioSessionManager2>(device, CoreAudio.IidAudioSessionManager2);
                // Windows only starts sending session notifications after the sessions have been enumerated once.
                CoreAudio.Check(d.Manager.GetSessionEnumerator(out var sessions));
                d.SessionNotifier = new SessionNotifier(this, id);
                CoreAudio.Check(d.Manager.RegisterSessionNotification(d.SessionNotifier));
                sessions.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out var control) < 0 || control == null) continue;
                    try
                    {
                        AddSession(d, control, isNew: false);
                    }
                    catch (COMException)
                    {
                        // This app just closed; carry on with the others.
                    }
                }
                Marshal.ReleaseComObject(sessions);
            }
            catch (COMException)
            {
                // Volume protection still works for the device itself.
            }
        }
        MarkDirty();
    }

    private void Drop(DeviceEntry d)
    {
        _devices.Remove(d.Id);
        foreach (var s in d.Sessions.Values.ToList()) DropSession(d, s);
        try
        {
            if (d.SessionNotifier != null) d.Manager?.UnregisterSessionNotification(d.SessionNotifier);
            d.Volume?.UnregisterControlChangeNotify(d.Callback);
        }
        catch (COMException)
        {
        }
        Release(d.Manager);
        Release(d.Volume);
        Release(d.Device);
    }

    private void AddSession(DeviceEntry d, IAudioSessionControl2 control, bool isNew)
    {
        IntPtr identity = Marshal.GetIUnknownForObject(control);
        Marshal.Release(identity);
        // .NET hands out one wrapper per COM object, so a session seen twice must not be released: it's the stored one.
        if (d.Sessions.ContainsKey(identity)) return;
        if (control.GetState(out int state) < 0 || state == AudioSessionState.Expired)
        {
            Release(control);
            return;
        }
        control.GetProcessId(out int pid);
        bool system = control.IsSystemSoundsSession() == 0;
        if (pid == _ownPid && !system)
        {
            Release(control);
            return;
        }
        string key = system ? SystemSoundsKey : Native.ExeName(pid);
        if (key == null)
        {
            Release(control);
            return;
        }
        string name = system ? "System sounds" : AppName(pid, key);

        var s = new SessionEntry { Identity = identity, Control = control, Volume = (ISimpleAudioVolume)control, Key = key, Name = name };
        s.Target = AppTarget(key, name);
        s.Events = new SessionEvents(this, d.Id, identity);
        CoreAudio.Check(control.RegisterAudioSessionNotification(s.Events));
        d.Sessions[identity] = s;

        if (isNew) _recent.Add(DateTime.UtcNow, name + " started playing");
        if (!_paused && !WatchOnly && TryGetLevel(s, out float level))
            Act(s.Target, Guard.OnAppear(s.Target, level), level, l => SetLevel(s, l), isNew ? "it started playing" : "LoudLock started");
        MarkDirty();
        Changed?.Invoke();
    }

    private Target AppTarget(string key, string name)
    {
        if (!_settings.Targets.TryGetValue(key, out var t))
        {
            t = new Target(TargetKind.App, key, name);
            _settings.Targets[key] = t;
        }
        else if (!string.IsNullOrEmpty(name))
        {
            t.Name = name;
        }
        return t;
    }

    private static string AppName(int pid, string exe)
    {
        try
        {
            string path = Native.ExePath(pid);
            string description = path != null ? FileVersionInfo.GetVersionInfo(path).FileDescription : null;
            if (!string.IsNullOrWhiteSpace(description) && description.Length <= 40) return description.Trim();
        }
        catch (Exception)
        {
        }
        return exe;
    }

    private void DropSession(DeviceEntry d, SessionEntry s)
    {
        d.Sessions.Remove(s.Identity);
        try
        {
            s.Control.UnregisterAudioSessionNotification(s.Events);
        }
        catch (COMException)
        {
        }
        Release(s.Control);
    }

    private void OnEndpointChange(string deviceId, Guid context, float level, bool byUser)
    {
        if (_paused || context == OwnContext || !_devices.TryGetValue(deviceId, out var d)) return;
        byUser |= _trusted.Contains(context);
        Observe(d.Target.Name, level, byUser);
        if (WatchOnly) return;
        var decision = Guard.OnChange(d.Target, level, byUser, _settings.JumpThreshold, DateTime.UtcNow);
        Act(d.Target, decision, level, l => SetLevel(d, l), null);
        MarkDirty();
        Changed?.Invoke();
    }

    private void OnSessionChange(string deviceId, IntPtr identity, Guid context, float level, bool byUser)
    {
        if (_paused || context == OwnContext || !_devices.TryGetValue(deviceId, out var d) || !d.Sessions.TryGetValue(identity, out var s)) return;
        byUser |= _trusted.Contains(context);
        Observe(s.Name, level, byUser);
        if (WatchOnly) return;
        var decision = Guard.OnChange(s.Target, level, byUser, _settings.JumpThreshold, DateTime.UtcNow);
        // One app can have several sessions; keep them all at the same level.
        Act(s.Target, decision, level, l =>
        {
            foreach (var other in d.Sessions.Values.Where(o => o.Target == s.Target)) SetLevel(other, l);
        }, null);
        MarkDirty();
        Changed?.Invoke();
    }

    private void OnSessionState(string deviceId, IntPtr identity, int state)
    {
        if (!_devices.TryGetValue(deviceId, out var d) || !d.Sessions.TryGetValue(identity, out var s)) return;
        if (state == AudioSessionState.Expired) DropSession(d, s);
        else if (state == AudioSessionState.Active) _recent.Add(DateTime.UtcNow, s.Name + " started playing");
        Changed?.Invoke();
    }

    private void Observe(string name, float level, bool byUser)
    {
        if (Observed == null) return;
        Observed(new Observation { Name = name, Level = level, ByUser = byUser, Context = _recent.Describe(DateTime.UtcNow, Native.Foreground().exe) });
    }

    private void Act(Target t, Decision decision, float from, Action<float> set, string trigger)
    {
        if (!decision.Acts) return;
        set(decision.To);
        Report(t, decision.Action, from, decision.To, trigger);
    }

    private void Report(Target t, ActionKind action, float from, float to, string trigger)
    {
        var now = DateTime.UtcNow;
        // Windows tells every session of an app about a volume change (a closed copy's leftover session too), so
        // one correction can arrive twice. Report it once.
        var signature = (t.Key, action, Math.Round(from, 2), Math.Round(to, 2));
        if (signature.Equals(_lastReport) && now - _lastReportAt < TimeSpan.FromSeconds(1)) return;
        _lastReport = signature;
        _lastReportAt = now;
        if (!_storm.ShouldReport(t.Key, now)) return;
        var (exe, _) = Native.Foreground();
        string context = _recent.Describe(now, exe);
        if (trigger != null) context = "when " + trigger + (context.Length > 0 ? "; " + context : "");
        int held = _storm.TakeSuppressed(t.Key);
        if (held > 0) context += $"; also stepped in {held} more time{(held == 1 ? "" : "s")} just before";
        var entry = new ActivityEntry { Time = now, Action = action, Target = t.Name, TargetKey = t.Key, Kind = t.Kind, From = from, To = to, Context = context };
        _log?.Add(entry);
        Acted?.Invoke(entry);
    }

    private void SetLevel(DeviceEntry d, float level)
    {
        Guid ctx = OwnContext;
        d.Volume.SetMasterVolumeLevelScalar(Clamp(level), ref ctx);
    }

    private void SetLevel(SessionEntry s, float level)
    {
        Guid ctx = OwnContext;
        s.Volume.SetMasterVolume(Clamp(level), ref ctx);
    }

    private IEnumerable<(float level, Action<float> set)> LiveLevels(Target t)
    {
        foreach (var d in _devices.Values)
        {
            if (d.Target == t && TryGetLevel(d, out float level, out _)) yield return (level, l => SetLevel(d, l));
            foreach (var s in d.Sessions.Values)
                if (s.Target == t && TryGetLevel(s, out float sl))
                    yield return (sl, l => SetLevel(s, l));
        }
    }

    private static bool TryGetLevel(DeviceEntry d, out float level, out bool muted)
    {
        level = 0;
        muted = false;
        try
        {
            return d.Volume.GetMasterVolumeLevelScalar(out level) >= 0 && d.Volume.GetMute(out muted) >= 0;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private static bool TryGetLevel(SessionEntry s, out float level)
    {
        level = 0;
        try
        {
            return s.Volume.GetMasterVolume(out level) >= 0;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private string DefaultId(DataFlow flow)
    {
        if (_enumerator == null || _enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia, out var device) < 0 || device == null) return null;
        device.GetId(out string id);
        Marshal.ReleaseComObject(device);
        return id;
    }

    private void MarkDirty() => _dirty = true;

    private void SaveIfDirty()
    {
        if (!_dirty) return;
        _dirty = false;
        _settings.Save();
    }

    private static TargetView View(Target t, float? level, bool muted, bool isDefault) => new()
    {
        Key = t.Key,
        Name = t.Name,
        Kind = t.Kind,
        Level = level,
        Muted = muted,
        IsDefault = isDefault,
        Cap = t.Cap,
        Lock = t.Lock,
        JumpGuard = t.JumpGuard,
        Restore = t.Restore,
        Remembered = t.Accepted,
        Blocked = DateTime.UtcNow - t.BlockedAt < TimeSpan.FromMinutes(10) ? t.Blocked : null,
    };

    private static float Clamp(float level) => Math.Max(0f, Math.Min(1f, level));

    private static void Release(object o)
    {
        if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
    }

    private sealed class DeviceEntry
    {
        public string Id;
        public IMMDevice Device;
        public DataFlow Flow;
        public IAudioEndpointVolume Volume;
        public bool WasReadable;
        public EndpointCallback Callback;
        public IAudioSessionManager2 Manager;
        public SessionNotifier SessionNotifier;
        public Dictionary<IntPtr, SessionEntry> Sessions = new();
        public Target Target;
    }

    private sealed class SessionEntry
    {
        public IntPtr Identity;
        public IAudioSessionControl2 Control;
        public ISimpleAudioVolume Volume;
        public SessionEvents Events;
        public string Key;
        public string Name;
        public Target Target;
    }

    // ---- COM callbacks: these run on Windows' threads, so they only capture and queue ----

    [ComVisible(true)]
    private sealed class EndpointCallback : IAudioEndpointVolumeCallback
    {
        private readonly AudioEngine _engine;
        private readonly string _deviceId;

        public EndpointCallback(AudioEngine engine, string deviceId)
        {
            _engine = engine;
            _deviceId = deviceId;
        }

        public int OnNotify(IntPtr notifyData)
        {
            var (context, _, level) = CoreAudio.ReadNotification(notifyData);
            bool byUser = context != _engine.OwnContext && _engine.UserCheck();
            _engine.Post(() => _engine.OnEndpointChange(_deviceId, context, level, byUser));
            return 0;
        }
    }

    [ComVisible(true)]
    private sealed class DeviceNotifier : IMMNotificationClient
    {
        private readonly AudioEngine _engine;

        public DeviceNotifier(AudioEngine engine) => _engine = engine;

        public int OnDeviceStateChanged(string deviceId, int newState)
        {
            _engine.Post(() => _engine.RefreshDevices());
            return 0;
        }

        public int OnDeviceAdded(string deviceId)
        {
            _engine.Post(() => _engine.RefreshDevices());
            return 0;
        }

        public int OnDeviceRemoved(string deviceId)
        {
            _engine.Post(() => _engine.RefreshDevices());
            return 0;
        }

        public int OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (role != Role.Multimedia || defaultDeviceId == null) return 0;
            _engine.Post(() =>
            {
                if (_engine._devices.TryGetValue(defaultDeviceId, out var d))
                    _engine._recent.Add(DateTime.UtcNow, "default " + (flow == DataFlow.Capture ? "microphone" : "output") + " changed to " + d.Target.Name);
                _engine.Changed?.Invoke();
            });
            return 0;
        }

        public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0;
    }

    [ComVisible(true)]
    private sealed class SessionNotifier : IAudioSessionNotification
    {
        private readonly AudioEngine _engine;
        private readonly string _deviceId;

        public SessionNotifier(AudioEngine engine, string deviceId)
        {
            _engine = engine;
            _deviceId = deviceId;
        }

        public int OnSessionCreated(IAudioSessionControl2 newSession)
        {
            _engine.Post(() =>
            {
                if (_engine._devices.TryGetValue(_deviceId, out var d)) _engine.AddSession(d, newSession, isNew: true);
                else Release(newSession);
            });
            return 0;
        }
    }

    [ComVisible(true)]
    private sealed class SessionEvents : IAudioSessionEvents
    {
        private readonly AudioEngine _engine;
        private readonly string _deviceId;
        private readonly IntPtr _identity;

        public SessionEvents(AudioEngine engine, string deviceId, IntPtr identity)
        {
            _engine = engine;
            _deviceId = deviceId;
            _identity = identity;
        }

        public int OnSimpleVolumeChanged(float level, bool mute, ref Guid eventContext)
        {
            Guid context = eventContext;
            bool byUser = context != _engine.OwnContext && _engine.UserCheck();
            _engine.Post(() => _engine.OnSessionChange(_deviceId, _identity, context, level, byUser));
            return 0;
        }

        public int OnStateChanged(int state)
        {
            _engine.Post(() => _engine.OnSessionState(_deviceId, _identity, state));
            return 0;
        }

        public int OnSessionDisconnected(int reason)
        {
            _engine.Post(() => _engine.OnSessionState(_deviceId, _identity, AudioSessionState.Expired));
            return 0;
        }

        public int OnDisplayNameChanged(string name, ref Guid eventContext) => 0;
        public int OnIconPathChanged(string path, ref Guid eventContext) => 0;
        public int OnChannelVolumeChanged(int channelCount, IntPtr channelVolumes, int changedChannel, ref Guid eventContext) => 0;
        public int OnGroupingParamChanged(ref Guid groupingParam, ref Guid eventContext) => 0;
    }
}
