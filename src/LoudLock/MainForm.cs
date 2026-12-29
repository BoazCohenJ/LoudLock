using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace LoudLock;

/// <summary>What the window needs from the running app; the screenshot mode supplies made-up data instead.</summary>
internal interface IHost
{
    Settings Settings { get; }
    void SaveSettings();
    ActivityLog Log { get; }
    bool Paused { get; }
    List<TargetView> Snapshot();
    void SetPaused(bool paused);
    void UpdateRules(string key, Action<Target> change);
    void Forget(string key);
    void AllowLastJump();
    bool StartupEnabled();
    void ToggleStartup();
    void RunSelfTest();
}

/// <summary>The LoudLock window: devices, apps, what LoudLock did, and options.</summary>
internal sealed class MainForm : Form
{
    private const string NoLimit = "No limit";
    private const string Off = "Off";
    private static readonly string[] LimitChoices = new[] { NoLimit }.Concat(Enumerable.Range(1, 19).Reverse().Select(i => i * 5 + "%")).ToArray();
    private static readonly string[] LockChoices = new[] { Off }.Concat(Enumerable.Range(1, 20).Reverse().Select(i => i * 5 + "%")).ToArray();

    private readonly IHost _app;
    private readonly DataGridView _devices, _apps;
    private readonly ListView _activity;
    private readonly Label _status;
    private readonly Button _pause;
    private readonly ComboBox _threshold;
    private readonly CheckBox _notify, _startup;
    private readonly Timer _refresh = new() { Interval = 1000 };
    private readonly TabControl _tabs;
    private bool _loading;

    /// <summary>Show without taking focus (the screenshot mode).</summary>
    public bool NoActivate;

    protected override bool ShowWithoutActivation => NoActivate;

    public void SelectTab(int index)
    {
        _tabs.SelectedIndex = index;
        RefreshNow();
    }

    public MainForm(IHost app)
    {
        _app = app;
        Text = "LoudLock";
        Icon = Icons.AppIcon(new Size(32, 32));
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9f);
        ClientSize = new Size(880, 520);
        MinimumSize = new Size(620, 400);

        var top = new Panel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(12, 10, 12, 6) };
        _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold) };
        _pause = new Button { Dock = DockStyle.Right, Width = 150 };
        _pause.Click += (_, _) => _app.SetPaused(!_app.Paused);
        top.Controls.Add(_status);
        top.Controls.Add(_pause);

        var tabs = _tabs = new TabControl { Dock = DockStyle.Fill };

        _devices = MakeGrid();
        _devices.Columns.Add(TextColumn("name", "Device", 46));
        _devices.Columns.Add(TextColumn("type", "Type", 14));
        _devices.Columns.Add(TextColumn("now", "Now", 12));
        _devices.Columns.Add(ComboColumn("cap", "Highest volume", LimitChoices, 18));
        _devices.Columns.Add(new DataGridViewCheckBoxColumn { Name = "guard", HeaderText = "Undo jumps", FillWeight = 14 });
        _devices.Columns.Add(ComboColumn("lock", "Lock at", LockChoices, 14));
        HookEdits(_devices);
        tabs.TabPages.Add(Page("Devices", _devices,
            "Undo jumps: a rise you didn't make that's bigger than the jump size in Options is put back. Highest volume: the level can't go above it. " +
            "Lock at: the level is held exactly (handy for microphones that Discord, Teams or Zoom keep turning down)."));

        _apps = MakeGrid();
        _apps.Columns.Add(TextColumn("name", "App", 40));
        _apps.Columns.Add(TextColumn("now", "Now", 12));
        _apps.Columns.Add(TextColumn("remembered", "Remembered", 14));
        _apps.Columns.Add(new DataGridViewCheckBoxColumn { Name = "restore", HeaderText = "Put back when it starts", FillWeight = 18 });
        _apps.Columns.Add(new DataGridViewCheckBoxColumn { Name = "guard", HeaderText = "Undo jumps", FillWeight = 12 });
        _apps.Columns.Add(ComboColumn("lock", "Lock at", LockChoices, 14));
        HookEdits(_apps);
        var forget = new Button { Text = "Forget selected app", AutoSize = true };
        forget.Click += (_, _) =>
        {
            foreach (DataGridViewRow row in _apps.SelectedRows) _app.Forget((string)row.Tag);
        };
        tabs.TabPages.Add(Page("Apps", _apps,
            "These volumes are relative to the device's (the Volume mixer's per-app sliders). LoudLock remembers the level you last set for each app.",
            forget));

        _activity = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false };
        _activity.Columns.Add("Time", 125);
        _activity.Columns.Add("Device or app", 160);
        _activity.Columns.Add("What LoudLock did", 220);
        _activity.Columns.Add("What was going on", 345);
        var allow = new Button { Text = "Allow the last undone jump", AutoSize = true };
        allow.Click += (_, _) => _app.AllowLastJump();
        var openLog = new Button { Text = "Open log file", AutoSize = true };
        openLog.Click += (_, _) => TrayApp.OpenLog();
        tabs.TabPages.Add(Page("Activity", _activity,
            "Windows doesn't record which program changed a volume, so \"what was going on\" lists the app in front and anything that " +
            "connected or started playing in the 5 seconds before. It's a lead, not proof.",
            allow, openLog));

        var options = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 2, AutoSize = true };
        options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _threshold = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
        foreach (int p in new[] { 10, 15, 20, 25, 30, 40, 50 }) _threshold.Items.Add(p + " points");
        _threshold.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            _app.Settings.JumpThresholdPercent = int.Parse(((string)_threshold.SelectedItem).Split(' ')[0], CultureInfo.InvariantCulture);
            _app.SaveSettings();
        };
        _notify = new CheckBox { Text = "Show a notification when LoudLock undoes a jump or holds a device at its limit", AutoSize = true };
        _notify.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _app.Settings.Notify = _notify.Checked;
            _app.SaveSettings();
        };
        _startup = new CheckBox { Text = "Start with Windows", AutoSize = true };
        _startup.CheckedChanged += (_, _) =>
        {
            if (!_loading && _startup.Checked != _app.StartupEnabled()) _app.ToggleStartup();
        };
        var selfTest = new Button { Text = "Run self-test", AutoSize = true };
        selfTest.Click += (_, _) => _app.RunSelfTest();
        var site = new LinkLabel { Text = "Website and help", AutoSize = true };
        site.LinkClicked += (_, _) => TrayApp.OpenUrl(TrayApp.HomePage);
        options.Controls.Add(new Label { Text = "Count a rise as a jump when it's bigger than", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        options.Controls.Add(_threshold, 1, 0);
        options.Controls.Add(new Label
        {
            Text = "Rises you make yourself are never undone: dragging a slider, the volume keys, the taskbar volume, the Volume mixer or Sound settings.",
            AutoSize = true,
            MaximumSize = new Size(560, 0),
            ForeColor = SystemColors.GrayText,
        }, 1, 1);
        options.Controls.Add(_notify, 0, 2);
        options.SetColumnSpan(_notify, 2);
        options.Controls.Add(_startup, 0, 3);
        options.SetColumnSpan(_startup, 2);
        options.Controls.Add(selfTest, 0, 4);
        options.Controls.Add(new Label
        {
            Text = "Mutes your default output, fakes the problems LoudLock is for, and checks each one is undone.",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = SystemColors.GrayText,
        }, 1, 4);
        options.Controls.Add(site, 0, 5);
        options.Controls.Add(new Label { Text = $"LoudLock {Program.Version}. Settings: {Settings.DefaultFilePath}", AutoSize = true, ForeColor = SystemColors.GrayText }, 0, 6);
        options.SetColumnSpan(options.Controls[options.Controls.Count - 1], 2);
        var optionsPage = new TabPage("Options");
        optionsPage.Controls.Add(options);
        tabs.TabPages.Add(optionsPage);

        Controls.Add(tabs);
        Controls.Add(top);

        foreach (var e in _app.Log.Snapshot().Reverse().Take(500).Reverse()) AddActivity(e);
        _refresh.Tick += (_, _) => RefreshNow();
        Shown += (_, _) =>
        {
            RefreshNow();
            _refresh.Start();
        };
        FormClosed += (_, _) => _refresh.Stop();
    }

    /// <summary>Called when the engine reports a change; the next timer tick picks it up.</summary>
    public void RefreshSoon()
    {
        if (!IsDisposed && _refresh.Interval != 150)
        {
            _refresh.Stop();
            _refresh.Interval = 150;
            _refresh.Start();
        }
    }

    public void AddActivity(ActivityEntry e)
    {
        var item = new ListViewItem(new[]
        {
            e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture),
            e.Target,
            e.Describe(),
            e.Context,
        });
        _activity.Items.Insert(0, item);
        while (_activity.Items.Count > 1000) _activity.Items.RemoveAt(_activity.Items.Count - 1);
    }

    private void RefreshNow()
    {
        _refresh.Interval = 1000;
        var views = _app.Snapshot();
        _loading = true;
        try
        {
            bool paused = _app.Paused;
            int devices = views.Count(v => v.Kind != TargetKind.App && v.Level != null);
            _status.Text = paused
                ? "Protection is paused. Volumes can change freely."
                : $"Protecting {devices} device{(devices == 1 ? "" : "s")} and the apps playing on them.";
            _status.ForeColor = paused ? Icons.Paused : Icons.Guarding;
            _pause.Text = paused ? "Resume protection" : "Pause protection";

            Sync(_devices, views.Where(v => v.Kind != TargetKind.App)
                .OrderBy(v => v.Level == null ? 1 : 0).ThenBy(v => v.Kind).ThenByDescending(v => v.IsDefault).ThenBy(v => v.Name), (row, v) =>
            {
                row.Cells["name"].Value = v.Name + (v.IsDefault ? " (default)" : "");
                row.Cells["type"].Value = v.Kind == TargetKind.Input ? "Microphone" : "Output";
                row.Cells["now"].Value = v.Level is float l ? Guard.Percent(l) + (v.Muted ? ", muted" : "") : "not connected";
                row.Cells["cap"].Value = v.Cap is float c ? Guard.Percent(c) : NoLimit;
                row.Cells["guard"].Value = v.JumpGuard;
                row.Cells["lock"].Value = v.Lock is float k ? Guard.Percent(k) : Off;
                row.DefaultCellStyle.ForeColor = v.Level == null ? SystemColors.GrayText : SystemColors.ControlText;
            });
            Sync(_apps, views.Where(v => v.Kind == TargetKind.App)
                .OrderBy(v => v.Level == null ? 1 : 0).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase), (row, v) =>
            {
                row.Cells["name"].Value = v.Name + (v.Key.StartsWith("#") ? "" : "  (" + v.Key + ")");
                row.Cells["now"].Value = v.Level is float l ? Guard.Percent(l) : "not playing";
                row.Cells["remembered"].Value = v.Remembered is float r ? Guard.Percent(r) : "";
                row.Cells["restore"].Value = v.Restore;
                row.Cells["guard"].Value = v.JumpGuard;
                row.Cells["lock"].Value = v.Lock is float k ? Guard.Percent(k) : Off;
                row.DefaultCellStyle.ForeColor = v.Level == null ? SystemColors.GrayText : SystemColors.ControlText;
            });

            string wanted = _app.Settings.JumpThresholdPercent + " points";
            if (!_threshold.Items.Contains(wanted)) _threshold.Items.Add(wanted);
            _threshold.SelectedItem = wanted;
            _notify.Checked = _app.Settings.Notify;
            _startup.Checked = _app.StartupEnabled();
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Updates rows in place (keyed by target) so a cell being edited isn't thrown away every second.</summary>
    private static void Sync(DataGridView grid, IEnumerable<TargetView> views, Action<DataGridViewRow, TargetView> fill)
    {
        var list = views.ToList();
        bool sameKeys = grid.Rows.Count == list.Count && list.Select((v, i) => (string)grid.Rows[i].Tag == v.Key).All(x => x);
        if (!sameKeys)
        {
            grid.Rows.Clear();
            foreach (var v in list) grid.Rows[grid.Rows.Add()].Tag = v.Key;
        }
        for (int i = 0; i < list.Count; i++)
        {
            var row = grid.Rows[i];
            if (grid.IsCurrentCellInEditMode && grid.CurrentCell?.RowIndex == i) continue;
            fill(row, list[i]);
        }
    }

    private void HookEdits(DataGridView grid)
    {
        grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        grid.CellValueChanged += (_, e) =>
        {
            if (_loading || e.RowIndex < 0) return;
            var row = grid.Rows[e.RowIndex];
            string key = (string)row.Tag;
            string column = grid.Columns[e.ColumnIndex].Name;
            object value = row.Cells[e.ColumnIndex].Value;
            _app.UpdateRules(key, t =>
            {
                switch (column)
                {
                    case "cap":
                        t.Cap = Settings.ParseLevel(value as string ?? "");
                        break;
                    case "lock":
                        t.Lock = Settings.ParseLevel(value as string ?? "");
                        break;
                    case "guard":
                        t.JumpGuard = value is true;
                        break;
                    case "restore":
                        t.Restore = value is true;
                        break;
                }
            });
        };
        grid.DataError += (_, e) => e.ThrowException = false;
    }

    private static DataGridView MakeGrid() => new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor = SystemColors.Window,
        BorderStyle = BorderStyle.None,
        EditMode = DataGridViewEditMode.EditOnEnter,
        MultiSelect = false,
    };

    private static DataGridViewTextBoxColumn TextColumn(string name, string header, float weight) =>
        new() { Name = name, HeaderText = header, ReadOnly = true, FillWeight = weight };

    private static DataGridViewComboBoxColumn ComboColumn(string name, string header, string[] choices, float weight)
    {
        var c = new DataGridViewComboBoxColumn { Name = name, HeaderText = header, FillWeight = weight, FlatStyle = FlatStyle.Flat };
        c.Items.AddRange(choices.Cast<object>().ToArray());
        return c;
    }

    private static TabPage Page(string title, Control main, string help, params Control[] buttons)
    {
        var page = new TabPage(title);
        var note = new Label { Dock = DockStyle.Top, Text = help, AutoSize = false, Height = 40, Padding = new Padding(6, 6, 6, 0), ForeColor = SystemColors.GrayText };
        page.Controls.Add(main);
        if (buttons.Length > 0)
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(4) };
            bar.Controls.AddRange(buttons);
            page.Controls.Add(bar);
        }
        page.Controls.Add(note);
        return page;
    }
}
