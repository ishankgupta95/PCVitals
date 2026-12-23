using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using LibreHardwareMonitor.Hardware;
using Xunit;

namespace PCVitals.Tests;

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
