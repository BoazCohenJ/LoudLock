using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace LoudLock;

/// <summary>
/// Command-line checks. <c>--self-test</c> reproduces the problems LoudLock exists for on your real default output
/// device, muted first so nothing gets loud: a program forcing the volume to 100%, a level above a limit, and an app
/// that starts at 100% instead of the level you gave it. <c>--watch</c> prints every volume change as it happens.
/// </summary>
internal static class SelfTest
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    public static int Run()
    {
        Console.WriteLine($"LoudLock {Program.Version} self-test. Takes about 15 seconds.");
        var enumerator = CoreAudio.CreateEnumerator();
        if (enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var device) < 0 || device == null)
        {
            Console.WriteLine("FAIL: there's no default output device to test with.");
            return 2;
        }
        string name = CoreAudio.FriendlyName(device) ?? "your output device";
        device.GetId(out string deviceId);
        var volume = CoreAudio.Activate<IAudioEndpointVolume>(device, CoreAudio.IidAudioEndpointVolume);
        volume.GetMasterVolumeLevelScalar(out float originalLevel);
        volume.GetMute(out bool originalMute);

        // The self-test's stand-ins for a person and for a misbehaving program.
        Guid user = Guid.NewGuid(), program = Guid.NewGuid();
        Console.WriteLine($"Device: {name}, now at {Guard.Percent(originalLevel)}{(originalMute ? ", muted" : "")}. Muting it for the test.");
        volume.SetMute(true, ref user);

        var settings = Settings.InMemory();
        var engine = new AudioEngine(settings, null) { UserCheck = () => false };
        engine.Acted += e => Console.WriteLine($"  >> LoudLock: {e.Target}: {e.Describe()}");
        engine.Trust(user);
        int failures = 0;
        Process child = null;
        try
        {
            engine.Start();
            engine.Flush();

            // 1. A program forces the volume to 100%.
            volume.SetMasterVolumeLevelScalar(0.20f, ref user);
            Thread.Sleep(400);
            Console.WriteLine("  -- you set 20%, then a program forces 100%");
            var sw = Stopwatch.StartNew();
            volume.SetMasterVolumeLevelScalar(1.0f, ref program);
            failures += Expect("Jump to 100% undone", () => Level(volume), 0.20f, sw);

            // 2. A limit.
            engine.UpdateRules(deviceId, t => t.Cap = 0.50f);
            engine.Flush();
            volume.SetMasterVolumeLevelScalar(0.45f, ref user);
            Thread.Sleep(300);
            Console.WriteLine("  -- limit set to 50%, then you turn it up to 70%");
            sw.Restart();
            volume.SetMasterVolumeLevelScalar(0.70f, ref user);
            failures += Expect("Held at the 50% limit", () => Level(volume), 0.50f, sw);
            engine.UpdateRules(deviceId, t => t.Cap = null);
            engine.Flush();

            // 3. An app restarts at 100% instead of the level you gave it.
            Console.WriteLine("  -- a test app plays silence; you set it to 30% and close it");
            child = StartPlayer(seconds: 3, force: null);
            var session = WaitForSession(child.Id);
            if (session == null)
            {
                Console.WriteLine("FAIL: the test app's audio session never appeared, so the app test couldn't run.");
                failures++;
            }
            else
            {
                session.SetMasterVolume(0.30f, ref user);
                Thread.Sleep(500);
                Release(session);
                child.WaitForExit(6000);
                child.Dispose();

                Console.WriteLine("  -- the app starts again and forces itself to 100%");
                child = StartPlayer(seconds: 6, force: 1.0f);
                session = WaitForSession(child.Id);
                string forced = child.StandardOutput.ReadLine();
                if (session == null || forced == null || !forced.StartsWith("forced"))
                {
                    Console.WriteLine("FAIL: the restarted test app didn't play or couldn't force its volume.");
                    failures++;
                }
                else
                {
                    sw.Restart();
                    failures += Expect("App put back to its remembered 30%", () => Level(session), 0.30f, sw);
                    // Leave LoudLock.exe's own app volume where Windows had it.
                    Guid ctx = user;
                    session.SetMasterVolume(1.0f, ref ctx);
                }
                Release(session);
            }
        }
        finally
        {
            engine.Dispose();
            try
            {
                if (child != null && !child.HasExited) child.Kill();
            }
            catch (InvalidOperationException)
            {
            }
            volume.SetMasterVolumeLevelScalar(originalLevel, ref user);
            volume.SetMute(originalMute, ref user);
            Release(volume);
            Release(device);
            Release(enumerator);
        }

        Console.WriteLine();
        Console.WriteLine($"Put {name} back to {Guard.Percent(originalLevel)}{(originalMute ? ", muted" : ", unmuted")}.");
        Console.WriteLine(failures == 0 ? "PASS: LoudLock caught every faked problem." : $"FAIL: {failures} check{(failures == 1 ? "" : "s")} failed.");
        return failures == 0 ? 0 : 2;
    }

    /// <summary>The test app: plays silence for a few seconds, optionally forcing its own volume once it's playing.</summary>
    public static int PlaySilence(int seconds, float? force)
    {
        using var wav = SilentWav(TimeSpan.FromSeconds(1));
        using var player = new SoundPlayer(wav);
        player.PlayLooping();
        if (force is float level)
        {
            var session = WaitForSession(Process.GetCurrentProcess().Id);
            if (session != null)
            {
                Guid ctx = Guid.NewGuid();
                session.SetMasterVolume(level, ref ctx);
                Console.WriteLine("forced " + Guard.Percent(level));
                Release(session);
            }
            else
            {
                Console.WriteLine("no session");
            }
            Console.Out.Flush();
        }
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        player.Stop();
        return 0;
    }

    /// <summary>Sets (or just prints) the default output's level and mute, the way any other program would.</summary>
    public static int SetDefaultVolume(float? level, string mute)
    {
        var enumerator = CoreAudio.CreateEnumerator();
        CoreAudio.Check(enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var device));
        var volume = CoreAudio.Activate<IAudioEndpointVolume>(device, CoreAudio.IidAudioEndpointVolume);
        Guid ctx = Guid.NewGuid();
        if (mute != null) volume.SetMute(mute == "1" || mute == "on", ref ctx);
        if (level is float l) volume.SetMasterVolumeLevelScalar(l, ref ctx);
        volume.GetMasterVolumeLevelScalar(out float now);
        volume.GetMute(out bool muted);
        Console.WriteLine(now.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + (muted ? " muted" : " unmuted"));
        Release(volume);
        Release(device);
        Release(enumerator);
        return 0;
    }

    /// <summary>Prints every device and app LoudLock can see, with its level and rules. Changes nothing.</summary>
    public static int List()
    {
        var settings = Settings.Load();
        settings.FilePath = null;
        var engine = new AudioEngine(settings, null) { WatchOnly = true };
        engine.Start();
        engine.Flush();
        var views = engine.Snapshot();
        engine.Dispose();
        foreach (var group in views.Where(v => v.Level != null).GroupBy(v => v.Kind).OrderBy(g => g.Key))
        {
            Console.WriteLine(group.Key == TargetKind.Output ? "Outputs:" : group.Key == TargetKind.Input ? "Microphones:" : "Apps playing now:");
            foreach (var v in group.OrderBy(v => v.Name))
            {
                var rules = new System.Collections.Generic.List<string>();
                if (v.Cap is float c) rules.Add("limit " + Guard.Percent(c));
                if (v.Lock is float k) rules.Add("locked at " + Guard.Percent(k));
                if (v.JumpGuard) rules.Add("undo jumps");
                if (v.Restore && v.Kind == TargetKind.App) rules.Add("put back when it starts");
                Console.WriteLine($"  {Guard.Percent(v.Level.Value),5}{(v.Muted ? " muted" : "      ")}  {v.Name}{(v.IsDefault ? " (default)" : "")}  [{string.Join(", ", rules)}]");
            }
        }
        return 0;
    }

    /// <summary>Prints every volume change and how LoudLock would judge it, without changing anything. Ctrl+C stops.</summary>
    public static int Watch()
    {
        var settings = Settings.InMemory();
        var engine = new AudioEngine(settings, null) { WatchOnly = true };
        engine.Observed += o => Console.WriteLine(
            $"{DateTime.Now:HH:mm:ss.fff}  {o.Name,-32} {Guard.Percent(o.Level),5}  {(o.ByUser ? "you" : "a program")}  {o.Context}");
        Console.WriteLine("Watching volume changes (nothing is changed). Press Ctrl+C to stop.");
        engine.Start();
        using var stop = new ManualResetEvent(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };
        stop.WaitOne();
        engine.Dispose();
        return 0;
    }

    private static int Expect(string what, Func<float> read, float expected, Stopwatch sw)
    {
        float level = read();
        while (Math.Abs(level - expected) > 0.01f && sw.Elapsed < Deadline)
        {
            Thread.Sleep(10);
            level = read();
        }
        if (Math.Abs(level - expected) <= 0.01f)
        {
            Console.WriteLine($"PASS: {what} ({sw.ElapsedMilliseconds} ms).");
            return 0;
        }
        Console.WriteLine($"FAIL: {what}: still at {Guard.Percent(level)} after {Deadline.TotalSeconds:0} s.");
        return 1;
    }

    private static float Level(IAudioEndpointVolume v)
    {
        v.GetMasterVolumeLevelScalar(out float l);
        return l;
    }

    private static float Level(ISimpleAudioVolume v)
    {
        v.GetMasterVolume(out float l);
        return l;
    }

    private static Process StartPlayer(int seconds, float? force)
    {
        string args = "--play-silence " + seconds + (force is float f ? " --force-level " + f.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
        return Process.Start(new ProcessStartInfo(System.Windows.Forms.Application.ExecutablePath, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        });
    }

    /// <summary>Waits for a process's audio session on the default output device and returns its volume control.</summary>
    private static ISimpleAudioVolume WaitForSession(int pid)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(4);
        while (DateTime.UtcNow < until)
        {
            var found = FindSession(pid);
            if (found != null) return found;
            Thread.Sleep(50);
        }
        return null;
    }

    private static ISimpleAudioVolume FindSession(int pid)
    {
        var enumerator = CoreAudio.CreateEnumerator();
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var device) < 0) return null;
            var manager = CoreAudio.Activate<IAudioSessionManager2>(device, CoreAudio.IidAudioSessionManager2);
            manager.GetSessionEnumerator(out var sessions);
            sessions.GetCount(out int count);
            ISimpleAudioVolume result = null;
            for (int i = 0; i < count && result == null; i++)
            {
                if (sessions.GetSession(i, out var control) < 0 || control == null) continue;
                control.GetProcessId(out int p);
                control.GetState(out int state);
                if (p == pid && state != AudioSessionState.Expired) result = (ISimpleAudioVolume)control;
                else Release(control);
            }
            Release(sessions);
            Release(manager);
            Release(device);
            return result;
        }
        finally
        {
            Release(enumerator);
        }
    }

    private static MemoryStream SilentWav(TimeSpan length)
    {
        const int rate = 44100, channels = 2, bits = 16;
        int dataBytes = (int)(rate * length.TotalSeconds) * channels * bits / 8;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataBytes);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels);
        w.Write(rate);
        w.Write(rate * channels * bits / 8);
        w.Write((short)(channels * bits / 8));
        w.Write((short)bits);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataBytes);
        w.Write(new byte[dataBytes]);
        w.Flush();
        ms.Position = 0;
        return ms;
    }

    private static void Release(object o)
    {
        if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
    }
}
