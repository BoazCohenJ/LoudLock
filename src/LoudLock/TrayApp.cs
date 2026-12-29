using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LoudLock;

internal sealed class TrayApp : ApplicationContext, IHost
{
    public const string HomePage = "https://boazcohenj.github.io/LoudLock/";
    private static readonly TimeSpan ActedColorFor = TimeSpan.FromSeconds(10);

    private readonly Settings _settings;
    private readonly ActivityLog _log;
    private readonly AudioEngine _engine;
    private readonly NotifyIcon _tray;
    private readonly Control _invoker = new();
    private readonly Dictionary<Color, Icon> _icons = new();
    private readonly ToolStripMenuItem _allowItem, _pauseItem, _notifyItem, _startupItem;
    private readonly Queue<DateTime> _recentNotifications = new();
    private readonly Timer _iconTimer = new() { Interval = 1000 };
    private MainForm _form;
    private ActivityEntry _balloonEntry;
    private DateTime _lastActed = DateTime.MinValue;
    private bool _selfTestRunning;

    public TrayApp(bool startHidden)
    {
        _invoker.CreateControl();
        _settings = Settings.Load();
        bool firstRun = _settings.FirstRun;
        _log = new ActivityLog(Settings.ActivityPath);
        _engine = new AudioEngine(_settings, _log);
        _engine.Acted += e => _invoker.BeginInvoke(new Action(() => OnActed(e)));
        _engine.Changed += () => _invoker.BeginInvoke(new Action(() => _form?.RefreshSoon()));

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open LoudLock", null, (_, _) => ShowWindow()) { Font = new Font(menu.Font, FontStyle.Bold) });
        _allowItem = new ToolStripMenuItem("Allow the last undone jump", null, (_, _) => _engine.AllowLastJump());
        menu.Items.Add(_allowItem);
        menu.Items.Add(new ToolStripSeparator());
        _pauseItem = new ToolStripMenuItem("Pause protection", null, (_, _) => SetPaused(!_engine.Paused));
        _notifyItem = new ToolStripMenuItem("Notify me when LoudLock steps in", null, (_, _) =>
        {
            _settings.Notify = !_settings.Notify;
            SaveSettings();
        });
        _startupItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_notifyItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add("Run self-test", null, (_, _) => RunSelfTest());
        menu.Items.Add("Website and help", null, (_, _) => OpenUrl(HomePage));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        menu.Opening += (_, _) =>
        {
            _allowItem.Enabled = _engine.HasRecentBlock;
            _pauseItem.Checked = _engine.Paused;
            _notifyItem.Checked = _settings.Notify;
            _startupItem.Checked = StartupEnabled();
        };

        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowWindow();
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            if (_balloonEntry is { Action: ActionKind.BlockedJump } entry) _engine.AllowLastJump(entry.TargetKey);
            else ShowWindow();
        };
        _iconTimer.Tick += (_, _) => UpdateTray();
        _iconTimer.Start();
        UpdateTray();

        _engine.Start();

        if (firstRun)
        {
            SaveSettings();
            // Protection only helps if it's running when the jump happens, so start with Windows by default.
            try
            {
                Settings.StartWithWindows = true;
            }
            catch
            {
            }
            _tray.ShowBalloonTip(10000, "LoudLock is running",
                "Sudden jumps in volume that you didn't make are undone, and apps go back to the volume you gave them. Click the icon to set limits.",
                ToolTipIcon.Info);
        }

        if (!startHidden) ShowWindow();
    }

    public Settings Settings => _settings;
    public ActivityLog Log => _log;
    public bool Paused => _engine.Paused;
    public List<TargetView> Snapshot() => _engine.Snapshot();
    public void UpdateRules(string key, Action<Target> change) => _engine.UpdateRules(key, change);
    public void Forget(string key) => _engine.Forget(key);
    public void AllowLastJump() => _engine.AllowLastJump();

    public void ShowFromOtherInstance() => _invoker.BeginInvoke(new Action(ShowWindow));

    public void SaveSettings() => _engine.SaveSettings();

    public void SetPaused(bool paused) => SetPaused(paused, remember: true);

    private void SetPaused(bool paused, bool remember)
    {
        _engine.SetPaused(paused, remember);
        _invoker.BeginInvoke(new Action(() =>
        {
            UpdateTray();
            _form?.RefreshSoon();
        }));
    }

    public bool StartupEnabled()
    {
        try
        {
            return Settings.StartWithWindows;
        }
        catch
        {
            return false;
        }
    }

    public void ToggleStartup()
    {
        try
        {
            Settings.StartWithWindows = !Settings.StartWithWindows;
        }
        catch (Exception ex)
        {
            MessageBox.Show("Couldn't change the startup setting: " + ex.Message, "LoudLock");
        }
    }

    public void RunSelfTest()
    {
        if (_selfTestRunning) return;
        var answer = MessageBox.Show(
            "The self-test mutes your default output for about 15 seconds, fakes a jump to 100%, a level over a limit and an app " +
            "that restarts at 100%, and checks that each is undone. Your volume is put back afterwards.\n\n" +
            "LoudLock pauses its own protection while the test runs. Start it?",
            "LoudLock self-test", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (answer != DialogResult.OK) return;

        _selfTestRunning = true;
        bool wasPaused = _engine.Paused;
        _engine.SetPaused(true, remember: false);
        try
        {
            string exe = Application.ExecutablePath;
            var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"start \"\" /wait \"{exe}\" --self-test --from-tray & echo. & pause\"")
            {
                UseShellExecute = false,
            });
            Task.Run(() =>
            {
                p.WaitForExit();
                p.Dispose();
                _invoker.BeginInvoke(new Action(() =>
                {
                    _selfTestRunning = false;
                    if (!wasPaused) SetPaused(false, remember: false);
                }));
            });
        }
        catch (Exception ex)
        {
            _selfTestRunning = false;
            if (!wasPaused) SetPaused(false, remember: false);
            MessageBox.Show("Couldn't start the self-test: " + ex.Message, "LoudLock");
        }
    }

    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }

    public static void OpenLog()
    {
        try
        {
            if (!File.Exists(Settings.ActivityPath))
            {
                Directory.CreateDirectory(Settings.AppDir);
                File.WriteAllText(Settings.ActivityPath, "");
            }
            Process.Start(new ProcessStartInfo(Settings.ActivityPath) { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }

    private void ShowWindow()
    {
        if (_form == null || _form.IsDisposed)
        {
            _form = new MainForm(this);
            _form.FormClosed += (_, _) => _form = null;
        }
        _form.Show();
        if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    private void OnActed(ActivityEntry e)
    {
        _lastActed = DateTime.UtcNow;
        UpdateTray();
        _form?.AddActivity(e);
        bool worthTelling = e.Action == ActionKind.BlockedJump || (e.Action == ActionKind.Capped && e.Kind == TargetKind.Output);
        if (!worthTelling || !_settings.Notify) return;
        // A driver fighting LoudLock shouldn't bury the desktop in balloons: at most 3 per 10 minutes.
        while (_recentNotifications.Count > 0 && DateTime.UtcNow - _recentNotifications.Peek() > TimeSpan.FromMinutes(10))
            _recentNotifications.Dequeue();
        if (_recentNotifications.Count >= 3) return;
        _recentNotifications.Enqueue(DateTime.UtcNow);
        _balloonEntry = e;
        string text = e.Describe() + "." + (e.Action == ActionKind.BlockedJump ? " Click here if you meant it." : "");
        _tray.ShowBalloonTip(8000, "LoudLock: " + e.Target, text, ToolTipIcon.Info);
    }

    private void UpdateTray()
    {
        Color color = _engine.Paused ? Icons.Paused : DateTime.UtcNow - _lastActed < ActedColorFor ? Icons.JustActed : Icons.Guarding;
        if (!_icons.TryGetValue(color, out var icon))
        {
            icon = Icons.Make(color, SystemInformation.SmallIconSize.Width);
            _icons[color] = icon;
        }
        if (_tray.Icon != icon) _tray.Icon = icon;
        string tip = "LoudLock: " + (_engine.Paused ? "paused" : "protecting your volume");
        if (_tray.Text != tip) _tray.Text = tip;
    }

    protected override void ExitThreadCore()
    {
        _iconTimer.Stop();
        _form?.Close();
        _tray.Visible = false;
        _tray.Dispose();
        _engine.Dispose();
        foreach (var icon in _icons.Values) icon.Dispose();
        base.ExitThreadCore();
    }
}
