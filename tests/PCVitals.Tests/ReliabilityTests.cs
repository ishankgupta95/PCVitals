using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using LibreHardwareMonitor.Hardware;
using Xunit;

namespace PCVitals.Tests;

static class OwnFolder
{
    /// <summary>Before any test: settings and the log go to a folder of the tests' own, never the user's.</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Use()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pcvitals-tests-" + Environment.ProcessId);
        AppSettings.Dir = dir;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        };
    }
}

/// <summary>Things that went wrong, or could: odd input, damaged files, clocks that jump, controls that lose clicks.</summary>
public sealed class ReliabilityTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "pcvitals-reliability-" + Guid.NewGuid().ToString("N"));
    static readonly DateTime T = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Local);

    public ReliabilityTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("0")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("not a host!")]
    public void A_host_that_cant_be_pinged_counts_as_lost(string host)
    {
        // An exception on the timer thread would end the test process.
        using var monitor = new LatencyMonitor(host, intervalMs: 50);
        for (int i = 0; i < 100 && monitor.Stats == null; i++) Thread.Sleep(100);
        Assert.Equal(100, monitor.Stats?.LossPercent);
    }

    // ---- Clock ----

    [Fact]
    public void Alerts_keep_time_when_the_clock_is_set_back()
    {
        var engine = new AlertEngine();
        var rule = new AlertRule { Series = "cputemp", Threshold = 90, DurationSeconds = 10, CooldownMinutes = 1, Enabled = true };
        int Fired(DateTime now, int steady) => engine.Evaluate(new[] { rule }, now, _ => 95f, TimeSpan.FromSeconds(steady)).Count(e => e.Fired);
        Assert.Equal(0, Fired(T, 100));
        Assert.Equal(1, Fired(T.AddHours(-1), 111));  // 11 s later, though the clock went back an hour
        Assert.Equal(0, Fired(T.AddHours(5), 112));   // and forward: still cooling down
        Assert.Equal(1, Fired(T.AddHours(-1), 180));
    }

    [Fact]
    public void Minutes_keep_being_recorded_after_the_clock_is_set_back()
    {
        var store = new HistoryStore(10, 60);
        var closed = new List<DateTime>();
        store.MinuteClosed += (at, _) => closed.Add(at);
        for (int i = 0; i < 3; i++) { store.RollMinute(T.AddMinutes(i)); store.Push("cpu", 10); }
        for (int i = 0; i < 3; i++) { store.RollMinute(T.AddHours(-1).AddMinutes(i)); store.Push("cpu", 20); }
        Assert.Equal(new[] { T, T.AddMinutes(1), T.AddMinutes(2), T.AddHours(-1), T.AddHours(-1).AddMinutes(1) }, closed);
        Assert.Equal(5, store.GetMinutes("cpu", 60).Count(v => !float.IsNaN(v)));
    }

    // ---- Saved history ----

    [Fact]
    public void Series_numbers_come_back_from_the_copy_when_the_map_is_damaged()
    {
        var file = Path.Combine(_dir, "series.json");
        var map = SeriesRegistry.Load(file);
        Assert.Equal(0, map.IndexOf("cpu", _ => ("CPU", "%")));
        Assert.Equal(1, map.IndexOf("ram", _ => ("Memory", "%")));
        map.Save();
        File.WriteAllText(file, "[ {");
        var again = SeriesRegistry.Load(file);
        Assert.Equal(1, again.IndexOf("ram", _ => ("Memory", "%")));
        Assert.Equal(2, again.IndexOf("ping", _ => ("Ping", "ms")));
    }

    [Fact]
    public void Without_any_map_old_readings_are_left_out_rather_than_shown_as_something_else()
    {
        var archive = new HistoryArchive(_dir);
        archive.Append(T, new MinuteSummary[] { new("cpu", 50, 40, 60), new("ram", 70, 70, 70) }, k => (k, ""));
        Assert.NotEmpty(Directory.GetFiles(_dir, "*.pvh"));
        File.WriteAllText(Path.Combine(_dir, "series.json"), "damaged");
        File.Delete(Path.Combine(_dir, "series.json.bak"));

        var after = new HistoryArchive(_dir);
        after.Append(T.AddMinutes(1), new MinuteSummary[] { new("ping", 5, 5, 5) }, k => (k, ""));
        var range = after.Load(T.AddMinutes(-5), T.AddMinutes(5), 1);
        Assert.Equal(5, range.Series["ping"].Avg.Where(v => !float.IsNaN(v)).Single());
        Assert.DoesNotContain("cpu", range.Series.Keys);
    }

    // ---- Settings ----

    [Fact]
    public void A_settings_file_that_is_in_use_is_waited_for()
    {
        var file = Path.Combine(_dir, "settings.json");
        new AppSettings { Version = AppSettings.CurrentVersion, IntervalMs = 2000 }.SaveTo(file);
        var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Task.Delay(500).ContinueWith(_ => held.Dispose());
        var s = AppSettings.LoadFrom(file);
        Assert.Equal(2000, s.IntervalMs);
        Assert.Null(s.LoadProblem);
    }

    [Fact]
    public void Settings_that_couldnt_be_opened_arent_overwritten()
    {
        var file = Path.Combine(_dir, "settings.json");
        new AppSettings { Version = AppSettings.CurrentVersion, IntervalMs = 2000 }.SaveTo(file);
        AppSettings s;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) s = AppSettings.LoadFrom(file);
        Assert.NotNull(s.LoadProblem);
        s.SaveTo(file);
        Assert.Equal(2000, AppSettings.LoadFrom(file + ".bad").IntervalMs);
        Assert.Equal(1000, AppSettings.LoadFrom(file).IntervalMs);
    }

    [Fact]
    public void Panels_in_the_settings_are_made_safe()
    {
        var file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, """
            { "Version": 5, "WidgetItems": [], "IntervalMs": 0, "Panels": [ { "Columns": 0, "Rows": -4, "CellWidth": 0, "CellHeight": 99999999, "Style": null,
              "Tiles": [ null, { "Column": 50, "Row": 3, "ColumnSpan": 0, "RowSpan": 900, "Max": -1, "GraphSeconds": 0 }, { "Kind": 77 } ] } ] }
            """);
        var s = AppSettings.LoadFrom(file);
        Assert.Equal(500, s.IntervalMs);
        var l = Assert.Single(s.Panels);
        Assert.Empty(PanelGrid.Problems(l));
        Assert.InRange(l.Rows, 1, PanelGrid.MaxRows);
        using var bmp = PanelRenderer.Render(l, null, 0.25f, s);
        Assert.True(bmp.Width > 0);
    }

    [Fact]
    public void Repair_leaves_every_ready_made_layout_alone()
    {
        foreach (var (id, _, _) in PanelPresets.All)
        {
            var l = PanelPresets.Build(id, null);
            var before = System.Text.Json.JsonSerializer.Serialize(l, AppSettings.Json);
            PanelGrid.Repair(l);
            Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(l, AppSettings.Json));
        }
    }

    // ---- Pictures ----

    [Theory]
    [InlineData(1, 40, 20)]
    [InlineData(3, 40, 20)]
    [InlineData(6, 20, 40)]
    [InlineData(8, 20, 40)]
    public void Photos_are_turned_the_way_the_camera_noted(int orientation, int width, int height)
    {
        using var photo = new Bitmap(40, 20);
        using (var g = Graphics.FromImage(photo)) { g.Clear(Color.Blue); g.FillRectangle(Brushes.Red, 0, 0, 10, 10); } // red top left
        var tag = (PropertyItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PropertyItem));
        (tag.Id, tag.Type, tag.Len, tag.Value) = (0x0112, 3, 2, new[] { (byte)orientation, (byte)0 });
        photo.SetPropertyItem(tag);
        using var upright = PanelImages.Upright(photo, 4000);
        var shown = upright ?? photo;
        Assert.Equal(orientation == 1, upright == null);
        Assert.Equal(new Size(width, height), shown.Size);
        var red = orientation switch { 1 => new Point(3, 3), 3 => new Point(36, 16), 6 => new Point(16, 3), _ => new Point(3, 36) };
        Assert.True(shown.GetPixel(red.X, red.Y) is { R: > 200, B: < 60 });
    }

    [Fact]
    public void Huge_pictures_are_scaled_down()
    {
        using var big = new Bitmap(5000, 1000);
        using var small = PanelImages.Upright(big, 2000);
        Assert.Equal(new Size(2000, 400), small!.Size);
    }

    // ---- Readings ----

    static HardwareReading Nic(string id, float down) => new(id, id, HardwareType.Network, new[]
    {
        new SensorReading(id + "/t/0", "Download Speed", SensorType.Throughput, down, null, null, null),
        new SensorReading(id + "/t/1", "Upload Speed", SensorType.Throughput, 1, null, null, null),
        new SensorReading(id + "/d/0", "Data Downloaded", SensorType.Data, 5, null, null, null),
    });

    static Summary Net(IReadOnlySet<string> virtualIds, params HardwareReading[] all) =>
        HardwareService.Summarize(all, null, new Dictionary<string, DriveDetails>(), new Dictionary<string, bool?>(), new HashSet<string>(), virtualAdapters: virtualIds);

    [Fact]
    public void Vpn_traffic_is_counted_once()
    {
        Assert.Equal(100, Net(new HashSet<string> { "vpn" }, Nic("eth", 100), Nic("vpn", 95)).NetDown);
        Assert.Equal(150, Net(new HashSet<string>(), Nic("eth", 100), Nic("wifi", 50)).NetDown);
        Assert.Equal(95, Net(new HashSet<string> { "vpn" }, Nic("vpn", 95)).NetDown); // all there is
    }

    [Theory]
    [InlineData(20f, true, null, "Charging")]
    [InlineData(-9f, false, null, "On battery")]
    [InlineData(0f, true, true, "Plugged in, not charging")] // stopped at a limit
    [InlineData(null, true, false, "Plugged in, not charging")]
    [InlineData(null, true, true, "Charging")]
    public void Battery_state_follows_the_current_not_the_plug(float? rate, bool plugged, bool? charging, string expected)
    {
        var summary = new Summary { Battery = new BatterySummary { Name = "Battery", Charge = 80, RateW = rate, PluggedIn = plugged, Charging = charging } };
        var snap = new Snapshot(DateTime.Now, Array.Empty<HardwareReading>(), summary, new Dictionary<string, float[]>(), Array.Empty<HardwareReading>());
        Assert.Equal(expected, Vitals.ForBattery(snap)!.Rows.Single(r => r.Label == "State").Value);
    }

    [Fact]
    public void Captions_say_what_the_graph_covers()
    {
        try
        {
            foreach (var (ms, text) in new[] { (500, "45 seconds"), (1000, "90 seconds"), (2000, "3 minutes"), (5000, "7.5 minutes") })
            {
                Vitals.IntervalMs = ms;
                Assert.Equal(text, Vitals.RecentSpan);
            }
        }
        finally { Vitals.IntervalMs = 1000; }
    }

    [Fact]
    public void Panel_only_series_have_a_graph_but_arent_saved()
    {
        var store = new HistoryStore(10, 60);
        string[] saved = Array.Empty<string>();
        store.MinuteClosed += (_, s) => saved = s.Select(v => v.Key).ToArray();
        store.RollMinute(T);
        store.Push("cpu", 1);
        store.Push("cpuclock", 5000, recentOnly: true);
        store.RollMinute(T.AddMinutes(1));
        Assert.Equal(new[] { "cpu" }, saved);
        Assert.Equal(new[] { 5000f }, store.Get("cpuclock", 10));
    }

    [Fact]
    public void A_helper_that_keeps_exiting_is_retried_less_and_less()
    {
        long now = 0;
        var feed = new NvmlFeed { Now = () => now, Command = () => new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c exit 1") };
        for (; now < 600_000; now += 1000)
        {
            feed.SetWanted(true, true);
            if (feed.Starts is > 0 and < 3) Thread.Sleep(5);
        }
        // Real processes, simulated time: how fast each exits varies, but never one per second.
        Assert.InRange(feed.Starts, 2, 12);
        feed.SetWanted(false, false);
    }

    // ---- Controls ----

    [Fact]
    public void Quick_clicks_all_count() => OnUi(() =>
    {
        // With this style on, Windows Forms turns every second quick click into a double-click and raises no Click for it.
        foreach (Control c in new Control[] { new PillButton("Next", () => { }), new ToggleSwitch(), new Dropdown(new[] { "a" }, 0, 100) })
            using (c)
                Assert.False((bool)typeof(Control).GetMethod("GetStyle", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(c, new object[] { ControlStyles.StandardDoubleClick })!);
    });

    [Fact]
    public void Moving_the_mouse_repaints_only_when_something_lights_up() => OnUi(() =>
    {
        using var view = new DashboardView(AppSettings.CreateDefault(), true) { Shutdown = () => ShutdownReport.Clean };
        var summary = new Summary { CpuName = "CPU", CpuShortName = "CPU", CpuLoad = 10 };
        var cpu = new HardwareReading("/cpu/0", "CPU", HardwareType.Cpu, Array.Empty<SensorReading>());
        view.SetSnapshot(new Snapshot(DateTime.Now, new[] { cpu }, summary, new Dictionary<string, float[]>(), Array.Empty<HardwareReading>()));
        float dpi = view.DeviceDpi / 96f; // the display's, or 100 % when an earlier test didn't ask for it
        view.Size = new Size((int)(900 * dpi), (int)(700 * dpi));
        using var bmp = new Bitmap(view.Width, view.Height);
        int repaints = 0;
        view.Invalidated += (_, _) => repaints++;
        int Move(int x, int y)
        {
            view.DrawToBitmap(bmp, new Rectangle(Point.Empty, view.Size));
            repaints = 0;
            typeof(DashboardView).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(view, new object[] { new MouseEventArgs(MouseButtons.None, 0, (int)(x * dpi), (int)(y * dpi), 0) });
            return repaints;
        }
        Move(600, 690);
        Assert.Equal(0, Move(601, 690)); // empty space at the bottom
        Assert.True(Move(60, 160) > 0);  // onto the CPU in the rail (the page shown, above it, does not light up)
        Assert.Equal(0, Move(62, 162)); // still on it
        Assert.True(Move(600, 690) > 0); // off it again
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hwnd, int msg, nint w, nint l);

    [Fact]
    public void The_dashboards_header_is_its_title_bar() => OnUi(() =>
    {
        using var form = new DashboardForm(AppSettings.CreateDefault(), true) { AllowClose = true, Opacity = 0.01, ShowInTaskbar = false };
        void Settle() { for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(10); } }
        form.ShowAndActivate(Screen.PrimaryScreen!.WorkingArea.Location);
        form.Update();
        Settle();
        var view = form.Controls.OfType<DashboardView>().Single();
        using (var bmp = new Bitmap(view.Width, view.Height)) view.DrawToBitmap(bmp, view.ClientRectangle);
        // No caption above the view, but still a frame at the bottom to resize by.
        Assert.Equal(form.Top, view.PointToScreen(Point.Empty).Y);
        Assert.True(form.Height > view.Height);

        float s = form.DeviceDpi / 96f;
        // Asks the view first, then the window, the way Windows does.
        int At(float fromRight, float y)
        {
            var p = view.PointToScreen(new Point(view.Width - (int)(fromRight * s), (int)(y * s)));
            nint l = (p.Y << 16) | (p.X & 0xFFFF);
            var hit = SendMessage(view.Handle, 0x84, 0, l);
            return (int)(hit == -1 ? SendMessage(form.Handle, 0x84, 0, l) : hit);
        }
        Assert.Equal(20, At(20, 16));    // close
        Assert.Equal(9, At(69, 16));     // maximise (Windows 11 shows snap layouts for this one)
        Assert.Equal(8, At(115, 16));    // minimise
        Assert.Equal(1, At(160, 16));    // settings: an ordinary button
        Assert.Equal(2, At(300, 30));    // drags the window
        Assert.Equal(12, At(300, 2));    // resizes it
        Assert.Equal(1, At(300, 200));   // the page

        bool Wait(Func<bool> until)
        {
            for (int i = 0; i < 300 && !until(); i++) { Application.DoEvents(); Thread.Sleep(10); }
            Settle();
            return until();
        }
        void Click(int part)
        {
            SendMessage(form.Handle, 0xA1, part, 0);
            SendMessage(form.Handle, 0xA2, part, 0);
        }
        var bounds = form.Bounds;
        Click(9);
        Assert.True(Wait(() => form.WindowState == FormWindowState.Maximized));
        // Maximised, the header starts at the top of the screen, not above it.
        Assert.InRange(view.PointToScreen(Point.Empty).Y - Screen.FromControl(form).WorkingArea.Top, 0, 1);
        Click(9);
        Assert.True(Wait(() => form.WindowState == FormWindowState.Normal));
        Assert.Equal(bounds, form.Bounds);
        Click(8);
        Assert.True(Wait(() => form.WindowState == FormWindowState.Minimized));
        form.ShowAndActivate(Point.Empty);
        Assert.True(Wait(() => form.WindowState == FormWindowState.Normal));
        Assert.Equal(bounds, form.Bounds);
        // Pressing on one button and letting go on another does nothing.
        SendMessage(form.Handle, 0xA1, 20, 0);
        SendMessage(form.Handle, 0xA2, 9, 0);
        Settle();
        Assert.Equal(FormWindowState.Normal, form.WindowState);
        form.AllowClose = false;
        Click(20);
        Assert.True(Wait(() => !form.Visible)); // hides; PC Vitals carries on
        form.AllowClose = true;
    });

    [Fact]
    public void The_settings_window_has_the_same_title_bar() => OnUi(() =>
    {
        using var form = new SettingsForm(new SettingsSearchTests.Host()) { Opacity = 0.01, ShowInTaskbar = false };
        form.Show();
        for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(10); }
        var bar = form.Controls.OfType<TitleStrip>().Single();
        using (var bmp = new Bitmap(bar.Width, bar.Height)) bar.DrawToBitmap(bmp, bar.ClientRectangle);
        Assert.Equal(form.PointToScreen(Point.Empty), bar.PointToScreen(Point.Empty));
        Assert.Equal(form.Top, bar.PointToScreen(Point.Empty).Y);
        Assert.Equal(form.ClientSize.Width, bar.Width);
        // Nothing lies under it.
        Assert.All(form.Controls.Cast<Control>().Where(c => c != bar), c => Assert.True(c.Top >= bar.Bottom));

        float s = form.DeviceDpi / 96f;
        int At(float fromRight, float y)
        {
            var p = bar.PointToScreen(new Point(bar.Width - (int)(fromRight * s), (int)(y * s)));
            nint l = (p.Y << 16) | (p.X & 0xFFFF);
            var hit = SendMessage(bar.Handle, 0x84, 0, l);
            return (int)(hit == -1 ? SendMessage(form.Handle, 0x84, 0, l) : hit);
        }
        Assert.Equal((20, 9, 8, 2, 12), (At(20, 16), At(69, 16), At(115, 16), At(300, 20), At(300, 2)));

        // A screen reader finds the buttons and can press them.
        var close = bar.AccessibilityObject.GetChild(2)!;
        Assert.Equal("Close", close.Name);
        close.DoDefaultAction();
        for (int i = 0; i < 300 && form.Visible; i++) { Application.DoEvents(); Thread.Sleep(10); }
        Assert.False(form.Visible);
    });

    [Fact]
    public void The_settings_window_follows_the_text_size() => OnUi(() =>
    {
        var host = new SettingsSearchTests.Host();
        using var form = new SettingsForm(host, "appearance") { Opacity = 0.01, ShowInTaskbar = false };
        void Settle() { for (int i = 0; i < 15; i++) { Application.DoEvents(); Thread.Sleep(5); } }
        IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));
        var changed = typeof(SettingsForm).GetMethod("ApplyTextStyle", BindingFlags.NonPublic | BindingFlags.Instance)!;
        void Use(int percent)
        {
            DashText.Apply(new AppSettings { DashboardTextScale = percent });
            changed.Invoke(form, null);
            Settle();
        }
        try
        {
            form.Show();
            Settle();
            var controls = All(form).Where(c => c.Visible).ToList(); // pages not on show are laid out when they are
            var sizes = controls.Select(c => c.Size).ToList();
            var fonts = controls.Select(c => c.Font.Size).ToList();
            var toggles = controls.OfType<ToggleSwitch>().Select(c => c.Size).ToList();
            var window = form.Size;

            Use(150);
            Assert.All(controls.OfType<Label>().Select(l => l.Font.Size / fonts[controls.IndexOf(l)]), ratio => Assert.Equal(1.5, ratio, 2));
            Assert.All(controls.OfType<TextBox>().Select(l => l.Font.Size / fonts[controls.IndexOf(l)]), ratio => Assert.Equal(1.5, ratio, 2));
            Assert.Equal(window, form.Size);                                              // the window stays as it is,
            Assert.Equal(toggles, controls.OfType<ToggleSwitch>().Select(c => c.Size));   // and so do the switches

            Use(100);
            Assert.Equal(sizes, controls.Select(c => c.Size)); // and back again, exactly
        }
        finally { DashText.Apply(new AppSettings()); }
    });

    [Fact]
    public void Memory_use_is_there_before_the_modules_are_found()
    {
        using var hw = new HardwareService();
        var all = new List<HardwareReading>();
        hw.AddMemoryFromWindows(all);
        hw.AddMemoryFromWindows(all); // not twice, nor next to the library's own
        var memory = Assert.Single(all);
        var summary = HardwareService.Summarize(all, null, new Dictionary<string, DriveDetails>(), new Dictionary<string, bool?>(), new HashSet<string>());
        Assert.InRange(summary.RamLoad!.Value, 1, 100);
        Assert.True(summary.RamUsedGb > 0.1);

        // The same device and sensors as the library reports, so history, pins and names carry over.
        var computer = new LibreHardwareMonitor.Hardware.Computer { IsMemoryEnabled = true };
        computer.Open();
        try
        {
            var theirs = computer.Hardware.Single(h => h.Identifier.ToString() == memory.Id);
            theirs.Update();
            Assert.Equal(theirs.Name, memory.Name);
            Assert.Equal(theirs.Sensors.Select(s => (s.Identifier.ToString(), s.Name, s.SensorType)).Order(), memory.Sensors.Select(s => (s.Id, s.Name, s.Type)).Order());
            Assert.Equal(theirs.Sensors.Single(s => s.SensorType == LibreHardwareMonitor.Hardware.SensorType.Load).Value!.Value, summary.RamLoad.Value, 3f);
        }
        finally { computer.Close(); }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    public void Settings_controls_stay_inside_their_cards_in_a_narrow_window(int percent) => OnUi(() =>
    {
        DashText.Apply(new AppSettings { DashboardTextScale = percent });
        try
        {
            using var form = new SettingsForm(new SettingsSearchTests.Host(), "taskbar") { Opacity = 0.01, ShowInTaskbar = false };
            IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));
            form.Show();
            form.Size = form.MinimumSize;
            var nav = All(form).OfType<NavList>().First();
            foreach (var page in new[] { "taskbar", "panel", "alerts", "appearance", "general" })
            {
                nav.Select(page);
                for (int i = 0; i < 5; i++) Application.DoEvents();
                foreach (var card in All(form).OfType<Card>().Where(c => c.Visible))
                    foreach (Control inside in card.Controls)
                        Assert.True(card.ClientRectangle.Contains(inside.Bounds), $"{page}: '{card.Title}' {inside.Bounds} in {card.Size}");
            }
        }
        finally { DashText.Apply(new AppSettings()); }
    });

    [Fact]
    public void Readings_pc_vitals_adds_have_a_min_and_max()
    {
        using var hw = new HardwareService();
        var add = typeof(HardwareService).GetMethod("Synthetic", BindingFlags.NonPublic | BindingFlags.Instance)!;
        SensorReading Read(string name, float? v) => (SensorReading)add.Invoke(hw, new object?[] { "/gpu/0", "throughput/" + name, name, SensorType.Throughput, v })!;
        Read("rx", 50);
        Read("rx", 10);
        Assert.Equal((10f, 90f, 90f), Read("rx", 90) is var r ? (r.Min, r.Max, r.Value) : default);
        Assert.Equal((10f, 90f), Read("rx", null) is var gone ? (gone.Min, gone.Max) : default);
        Assert.Equal((7f, 7f), Read("tx", 7) is var tx ? (tx.Min, tx.Max) : default);
    }

    [Fact]
    public void Sensors_sharing_an_id_keep_their_own_average()
    {
        using var hw = new HardwareService();
        var average = typeof(HardwareService).GetMethod("Average", BindingFlags.NonPublic | BindingFlags.Instance)!;
        float? Add(string name, float v) => (float?)average.Invoke(hw, new object?[] { "/gpu-nvidia/0/load/3", name, v });
        Add("GPU Bus", 100);
        Assert.Equal(12f, Add("GPU Memory", 12));
        Assert.Equal(75f, Add("GPU Bus", 50));
        Assert.Equal(13f, Add("GPU Memory", 14));
    }

    [Fact]
    public void Gpu_counters_dont_hold_up_the_window()
    {
        var p = new ProcessStats();
        p.Sample(); // the process list alone, to warm it up
        var sw = Stopwatch.StartNew();
        p.Sample(includeGpu: true);
        Assert.True(sw.ElapsedMilliseconds < 200, $"took {sw.ElapsedMilliseconds} ms"); // opening them alone took 500 ms
        Assert.NotEmpty(p.Apps);
        p.Pause(); // closed again while they are still opening
        p.Sample(includeGpu: true);
        p.Pause();
    }

    [Fact]
    public void A_picked_sound_file_can_be_listed_and_selected() => OnUi(() =>
    {
        using var d = new Dropdown(new[] { "None", "A .wav file…" }, 1, 200);
        d.SetItems(new[] { "None", "bell.wav", "A .wav file…" });
        d.SelectedIndex = 1;
        Assert.Equal("bell.wav", d.Items[d.SelectedIndex]);
    });

    static void OnUi(Action test)
    {
        Exception? failed = null;
        var t = new Thread(() => { try { test(); } catch (Exception ex) { failed = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed != null) throw new Exception(failed.Message, failed);
    }
}
