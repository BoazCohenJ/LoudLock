using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LoudLock;

/// <summary>
/// Renders the window with made-up devices, apps and activity to PNGs, off-screen and without activating it, so
/// README screenshots don't show anyone's real setup or disturb whoever is using the PC. Used by <c>--screenshots</c>.
/// </summary>
internal static class Preview
{
    private sealed class DemoHost : IHost
    {
        public Settings Settings { get; } = Settings.InMemory();
        public ActivityLog Log { get; } = new(null);
        public bool Paused => false;
        public List<TargetView> Views = new();
        public List<TargetView> Snapshot() => Views;
        public void SetPaused(bool paused) { }
        public void UpdateRules(string key, Action<Target> change) { }
        public void SaveSettings() { }
        public void Forget(string key) { }
        public void AllowLastJump() { }
        public bool StartupEnabled() => true;
        public void ToggleStartup() { }
        public void RunSelfTest() { }
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    private const uint RenderFullContent = 2;

    public static int Screenshots(string folder)
    {
        Application.EnableVisualStyles();
        Directory.CreateDirectory(folder);
        var host = new DemoHost();
        host.Views.AddRange(new[]
        {
            Device("out1", "Headphones (WH-1000XM5)", TargetKind.Output, 0.22f, isDefault: true, cap: 0.6f),
            Device("out2", "Speakers (Realtek(R) Audio)", TargetKind.Output, 0.35f),
            Device("out3", "LG HDR 4K (NVIDIA High Definition Audio)", TargetKind.Output, 0.5f),
            Device("in1", "Microphone (Yeti Stereo Microphone)", TargetKind.Input, 0.8f, isDefault: true, lockAt: 0.8f),
            Device("in2", "Headset Microphone (WH-1000XM5)", TargetKind.Input, 0.64f),
            App("spotify.exe", "Spotify", 0.4f, 0.4f),
            App("discord.exe", "Discord", 0.7f, 0.7f),
            App("chrome.exe", "Google Chrome", 0.85f, 0.85f),
            App("#system", "System sounds", 0.15f, 0.15f),
            App("eldenring.exe", "ELDEN RING", null, 0.55f),
        });
        var t0 = DateTime.UtcNow.AddMinutes(-1);
        foreach (var e in new[]
        {
            Entry(t0.AddHours(-26), ActionKind.Restored, "Spotify", 1.0f, 0.4f, "when it started playing"),
            Entry(t0.AddHours(-20), ActionKind.Locked, "Microphone (Yeti Stereo Microphone)", 0.41f, 0.8f, "in front: discord.exe"),
            Entry(t0.AddHours(-3), ActionKind.Capped, "Headphones (WH-1000XM5)", 0.75f, 0.6f, "in front: eldenring.exe"),
            Entry(t0.AddMinutes(-40), ActionKind.Restored, "System sounds", 1.0f, 0.15f, "when LoudLock started"),
            Entry(t0, ActionKind.BlockedJump, "Headphones (WH-1000XM5)", 1.0f, 0.22f, "in front: chrome.exe; 0.3 s after Headphones (WH-1000XM5) connected"),
        })
            host.Log.Add(e);

        using var form = new MainForm(host)
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-5000, -5000),
            ShowInTaskbar = false,
            NoActivate = true,
        };
        form.Show();
        Application.DoEvents();
        var names = new[] { "screenshot-devices.png", "screenshot-apps.png", "screenshot-activity.png" };
        for (int i = 0; i < names.Length; i++)
        {
            form.SelectTab(i);
            Application.DoEvents();
            string path = Path.Combine(folder, names[i]);
            Capture(form, path);
            Console.WriteLine("Wrote " + path);
        }
        return 0;
    }

    private static void Capture(Form form, string path)
    {
        using var bmp = new Bitmap(form.Width, form.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr hdc = g.GetHdc();
            PrintWindow(form.Handle, hdc, RenderFullContent);
            g.ReleaseHdc(hdc);
        }
        bmp.Save(path, ImageFormat.Png);
    }

    private static TargetView Device(string key, string name, TargetKind kind, float level, bool isDefault = false, float? cap = null, float? lockAt = null) => new()
    {
        Key = key, Name = name, Kind = kind, Level = level, IsDefault = isDefault, Cap = cap, Lock = lockAt,
        JumpGuard = kind == TargetKind.Output, Restore = kind == TargetKind.Output, Remembered = level,
    };

    private static TargetView App(string key, string name, float? level, float remembered) => new()
    {
        Key = key, Name = name, Kind = TargetKind.App, Level = level, JumpGuard = true, Restore = true, Remembered = remembered,
    };

    private static ActivityEntry Entry(DateTime time, ActionKind action, string target, float from, float to, string context) =>
        new() { Time = time, Action = action, Target = target, From = from, To = to, Context = context };
}
