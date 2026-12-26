using System.Text.Json;
using System.Text.Json.Serialization;

namespace PCVitals;

public enum TrayMetric
{
    CpuTemp,
    CpuLoad,
    GpuTemp,
    GpuLoad,
    RamLoad,
    Power,
}

public enum TrayIconStyle
{
    LabelAndNumber,
    NumberOnly,
}

/// <summary>An item in the taskbar widget strip.</summary>
public enum WidgetKind
{
    Cpu,
    Gpu,
    SecondGpu,
    Memory,
    Network,
    Power,
    Board,
    Disk,
    Battery,
    /// <summary>Any one sensor the user picked (<see cref="WidgetItem.Sensor"/>); there can be several.</summary>
    Sensor,
}

public enum WidgetPosition
{
    NextToTray,
    LeftSide,
}

public sealed class WidgetItem
{
    public WidgetKind Kind { get; set; }
    public bool Enabled { get; set; }
    /// <summary>Text shown above the value; empty hides the label.</summary>
    public string Label { get; set; } = "";
    /// <summary>For <see cref="WidgetKind.Sensor"/> items: the sensor shown.</summary>
    public SensorKey? Sensor { get; set; }
}

/// <summary>The user's preferences for one sensor (see <see cref="AppSettings.Sensors"/>).</summary>
public sealed class SensorPref
{
    /// <summary>Shown instead of the sensor's own name; null keeps the original.</summary>
    public string? DisplayName { get; set; }
    public bool Favorite { get; set; }
    public bool Hidden { get; set; }
}

public sealed class AppSettings
{
    internal const int CurrentVersion = 5;
    /// <summary>Where settings and logs live. The tests use a folder of their own, so they never touch the user's.</summary>
    internal static string Dir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCVitals");
    static string FilePath => Path.Combine(Dir, "settings.json");
    /// <summary>The settings as they were before the last reset or restore.</summary>
    internal static string BeforeResetPath => Path.Combine(Dir, "settings.before-reset.json");
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>0 when missing from the file, i.e. a v1 settings file.</summary>
    public int Version { get; set; }

    public bool WidgetEnabled { get; set; } = true;
    public List<WidgetItem> WidgetItems { get; set; } = DefaultWidgetItems();
    public bool WidgetGraphs { get; set; } = true;
    public WidgetPosition WidgetPosition { get; set; } = WidgetPosition.NextToTray;
    /// <summary>Extra distance from the anchor edge, in 96-DPI pixels (set by dragging the widget).</summary>
    public int WidgetOffset { get; set; }
    /// <summary>With an auto-hiding taskbar, keep the stats on screen as a floating pill.</summary>
    public bool FloatWhenTaskbarHidden { get; set; }
    /// <summary>Also draw the strip on the taskbars of other displays.</summary>
    public bool ShowOnAllDisplays { get; set; }

    public List<TrayMetric> TrayMetrics { get; set; } = new();
    public TrayIconStyle TrayStyle { get; set; } = TrayIconStyle.LabelAndNumber;

    public string? PrimaryGpuId { get; set; }
    public int IntervalMs { get; set; } = 1000;
    public bool ShowAdvancedSensors { get; set; }
    /// <summary>List sensors the user hid in the dashboard (dimmed) instead of leaving them out.</summary>
    public bool ShowHiddenSensors { get; set; }
    public bool Fahrenheit { get; set; }
    /// <summary>The one-time "install PawnIO" notification has been shown.</summary>
    public bool PawnIoNoticeShown { get; set; }
    /// <summary>The battery item was switched on automatically the first time a battery was seen.</summary>
    public bool BatteryItemAutoEnabled { get; set; }
    /// <summary>How many times a hover card has opened; its "click / drag / right-click" hint stops after a few.</summary>
    public int HoverCardsShown { get; set; }
    public ThemeMode ColorTheme { get; set; } = ThemeMode.System;
    /// <summary>Taskbar strip size in percent of normal (it may still shrink further to fit).</summary>
    public int WidgetScale { get; set; } = 100;
    /// <summary>Global shortcut that toggles the dashboard, e.g. "Ctrl+Shift+Alt+V", or "Off".</summary>
    public string Hotkey { get; set; } = "Off";

    // Dashboard
    public string DashboardPage { get; set; } = "overview";
    public int GraphSeconds { get; set; } = 60;
    /// <summary>Dashboard window position and size when not maximised ("x,y,width,height"), or null before it was first moved.</summary>
    public string? DashboardBounds { get; set; }
    public bool DashboardMaximized { get; set; }
    // Text on the dashboard and hover cards (see DashText); the defaults follow the theme.
    /// <summary>Text (and layout) size in percent of normal.</summary>
    public int DashboardTextScale { get; set; } = 100;
    /// <summary>Font family, or empty for the app's own.</summary>
    public string DashboardFont { get; set; } = "";
    /// <summary>"#RRGGBB" for values and headings, or null for the theme's colour.</summary>
    public string? DashboardTextColor { get; set; }
    /// <summary>"#RRGGBB" for labels, captions and sensor names, or null for the theme's colour.</summary>
    public string? DashboardDimTextColor { get; set; }

    // History saved to disk (see HistoryArchive.DefaultDir)
    public bool HistoryEnabled { get; set; } = true;
    public int HistoryRetentionDays { get; set; } = 30;

    // Network
    /// <summary>Show Wi-Fi signal strength as the NET item's main value.</summary>
    public bool NetShowsWifi { get; set; }
    /// <summary>Ping a host every 5 s (off by default, like everything that sends network traffic).</summary>
    public bool PingEnabled { get; set; }
    /// <summary>Host to ping; empty for the default gateway (router).</summary>
    public string PingHost { get; set; } = "";

    // Updates (see UpdateCheck)
    /// <summary>Ask GitHub once a day whether there is a newer version. Off by default: PC Vitals doesn't use the internet unless asked to.</summary>
    public bool CheckForUpdates { get; set; }
    public DateTime? UpdateCheckedUtc { get; set; }
    /// <summary>The newest version a notification was shown for, so each is announced once.</summary>
    public string? UpdateAnnounced { get; set; }

    // Desktop panel
    /// <summary>Floating panels (one for now); empty until the panel is first switched on.</summary>
    public List<PanelLayout> Panels { get; set; } = new();

    // Alerts
    public List<AlertRule> AlertRules { get; set; } = DefaultAlertRules();

    // The three fixed alerts of settings v2/v3, read only to migrate them into rules.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AlertCpuEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? AlertCpuTemp { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AlertGpuEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? AlertGpuTemp { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AlertRamEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? AlertRamPercent { get; set; }
    /// <summary>Learned watts per 1% of NVAPI power, per NVIDIA GPU name (see HardwareService).</summary>
    public Dictionary<string, float> GpuPowerPerPercent { get; set; } = new();
    public HashSet<string> Collapsed { get; set; } = new();
    /// <summary>Per-sensor preferences by sensor id (e.g. "/amdcpu/0/temperature/2").</summary>
    public Dictionary<string, SensorPref> Sensors { get; set; } = new();

    public static List<WidgetItem> DefaultWidgetItems() => new()
    {
        new() { Kind = WidgetKind.Cpu, Enabled = true, Label = "CPU" },
        new() { Kind = WidgetKind.Gpu, Enabled = true, Label = "GPU" },
        new() { Kind = WidgetKind.Memory, Enabled = true, Label = "MEM" },
        new() { Kind = WidgetKind.Network, Enabled = true, Label = "NET" },
        new() { Kind = WidgetKind.Power, Enabled = false, Label = "PWR" },
        new() { Kind = WidgetKind.SecondGpu, Enabled = false, Label = "iGPU" },
        new() { Kind = WidgetKind.Board, Enabled = false, Label = "BOARD" },
        new() { Kind = WidgetKind.Disk, Enabled = false, Label = "SSD" },
        new() { Kind = WidgetKind.Battery, Enabled = false, Label = "BAT" },
    };

    /// <summary>The name to show for a sensor: the user's rename, else <paramref name="original"/>.</summary>
    public string SensorName(string sensorId, string original) =>
        Sensors.TryGetValue(sensorId, out var p) && !string.IsNullOrWhiteSpace(p.DisplayName) ? p.DisplayName! : original;

    public bool IsFavorite(string sensorId) => Sensors.TryGetValue(sensorId, out var p) && p.Favorite;

    public bool IsHidden(string sensorId) => Sensors.TryGetValue(sensorId, out var p) && p.Hidden;

    /// <summary>Changes a sensor's preferences, dropping the entry once nothing is set.</summary>
    public void UpdateSensor(string sensorId, Action<SensorPref> change)
    {
        if (!Sensors.TryGetValue(sensorId, out var p)) p = new SensorPref();
        change(p);
        if (string.IsNullOrWhiteSpace(p.DisplayName)) p.DisplayName = null;
        if (p.DisplayName == null && !p.Favorite && !p.Hidden) Sensors.Remove(sensorId);
        else Sensors[sensorId] = p;
    }

    public bool IsPinned(string sensorId) => WidgetItems.Any(i => i.Kind == WidgetKind.Sensor && i.Sensor?.Id == sensorId);

    /// <summary>Adds a sensor to the taskbar (at the end, switched on) unless it is already there.</summary>
    public WidgetItem PinSensor(SensorKey key, string label)
    {
        var existing = WidgetItems.FirstOrDefault(i => i.Kind == WidgetKind.Sensor && i.Sensor?.Id == key.Id);
        if (existing != null)
        {
            existing.Enabled = true;
            return existing;
        }
        var item = new WidgetItem { Kind = WidgetKind.Sensor, Enabled = true, Label = label, Sensor = key };
        WidgetItems.Add(item);
        return item;
    }

    public void UnpinSensor(string sensorId) => WidgetItems.RemoveAll(i => i.Kind == WidgetKind.Sensor && i.Sensor?.Id == sensorId);

    /// <summary>Sensors to keep history for: pinned (and switched on), watched by alerts, shown on a panel, and favourites, by key.</summary>
    public List<SensorKey> TrackedSensors(Snapshot? snap)
    {
        var keys = WidgetItems.Where(i => i.Kind == WidgetKind.Sensor && i.Enabled && i.Sensor != null).Select(i => i.Sensor!).ToList();
        foreach (var rule in AlertRules)
            if (rule.Enabled && rule.Sensor is { } key && keys.All(k => k.Id != key.Id)) keys.Add(key);
        foreach (var tile in Panels.Where(p => p.Enabled).SelectMany(p => p.Tiles))
            if (tile.Sensor is { } key && keys.All(k => k.Id != key.Id)) keys.Add(key);
        if (snap != null)
            foreach (var (id, pref) in Sensors)
                if (pref.Favorite && keys.All(k => k.Id != id) && snap.Catalog[id] is { } e) keys.Add(e.Key);
        return keys;
    }

    /// <summary>CPU temperature, GPU temperature and memory usage rules: what the app had before alerts on any sensor (off by default).</summary>
    public static List<AlertRule> DefaultAlertRules(bool cpu = false, int cpuTemp = 90, bool gpu = false, int gpuTemp = 85, bool ram = false, int ramPercent = 95) => new()
    {
        new() { Series = "cputemp", Threshold = cpuTemp, Enabled = cpu },
        new() { Series = "gputemp", Threshold = gpuTemp, Enabled = gpu },
        new() { Series = "ram", Threshold = ramPercent, Enabled = ram },
    };

    public static AppSettings CreateDefault() => new() { Version = CurrentVersion };

    public static AppSettings Load() => LoadFrom(FilePath);

    /// <summary>What went wrong reading the settings, to tell the user once; null when nothing did.</summary>
    internal string? LoadProblem;
    /// <summary>The file on disk couldn't be read or copied, so it may be fine: the first save must keep it.</summary>
    bool _keepOldFile;

    internal static AppSettings LoadFrom(string path)
    {
        string? json = null;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                json = File.Exists(path) ? File.ReadAllText(path) : null;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Held by a backup or a virus scanner, usually for a moment.
                if (attempt < 10)
                {
                    Thread.Sleep(200);
                    continue;
                }
                Program.Log($"The settings file couldn't be opened ({ex.Message}); starting with the defaults.");
                var fallback = CreateDefault();
                fallback._keepOldFile = true;
                fallback.LoadProblem = "Your settings file couldn't be opened, so PC Vitals started with the defaults. Restarting it may bring your settings back; if you change something first, the old file is kept as settings.json.bad.";
                fallback.Repair();
                return fallback;
            }
        }
        if (json == null)
        {
            var first = CreateDefault();
            first.Repair();
            return first;
        }
        try
        {
            var settings = Parse(json, out bool migrated);
            if (migrated) settings.SaveTo(path);
            return settings;
        }
        catch (Exception ex)
        {
            // Damaged settings: fall back to defaults rather than refusing to start, and keep the file for a look.
            Program.Log($"The settings file is damaged; starting with the defaults (the old file is kept as settings.json.bad): {ex.Message}");
            var fallback = CreateDefault();
            fallback.LoadProblem = "Your settings file was damaged, so PC Vitals started with the defaults. The old file is kept as settings.json.bad. If you have a backup, restore it in Settings → General.";
            fallback._keepOldFile = !KeepCopy(path);
            fallback.Repair();
            return fallback;
        }
    }

    static bool KeepCopy(string path)
    {
        try
        {
            File.Copy(path, path + ".bad", overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Settings from the text of a settings file (this version's or an older one's), with anything missing or out of range
    /// put right. Throws <see cref="JsonException"/> when it is damaged.
    /// </summary>
    internal static AppSettings Parse(string json, out bool migrated)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json, Json) ?? CreateDefault();
        migrated = settings.Version < CurrentVersion;
        if (settings.Version < 2)
        {
            // Settings from early builds only had tray number icons; start them on the taskbar layout.
            settings = new AppSettings { Version = CurrentVersion, IntervalMs = settings.IntervalMs, Collapsed = settings.Collapsed };
        }
        else if (settings.Version < CurrentVersion)
        {
            // v3 added per-sensor preferences (nothing to convert). v4 turned the three fixed alerts into rules.
            // v5 added desktop panels (none until switched on).
            if (settings.Version < 4)
                settings.AlertRules = DefaultAlertRules(settings.AlertCpuEnabled ?? false, settings.AlertCpuTemp ?? 90,
                                                        settings.AlertGpuEnabled ?? false, settings.AlertGpuTemp ?? 85,
                                                        settings.AlertRamEnabled ?? false, settings.AlertRamPercent ?? 95);
            settings.AlertCpuEnabled = settings.AlertGpuEnabled = settings.AlertRamEnabled = null;
            settings.AlertCpuTemp = settings.AlertGpuTemp = settings.AlertRamPercent = null;
            settings.Version = CurrentVersion;
        }
        settings.Repair();
        return settings;
    }

    /// <summary>Takes over every setting of another (a reset, or a restored backup): everything holds on to this instance.</summary>
    internal void CopyFrom(AppSettings other)
    {
        foreach (var prop in typeof(AppSettings).GetProperties().Where(x => x.CanWrite)) prop.SetValue(this, prop.GetValue(other));
    }

    void Repair()
    {
        var settings = this;
        // A null list in the file (hand-edited, or damaged) must not stop the start.
        settings.WidgetItems ??= DefaultWidgetItems();
        settings.WidgetItems.RemoveAll(i => i == null!);
        settings.TrayMetrics ??= new();
        settings.Collapsed ??= new();
        settings.GpuPowerPerPercent ??= new();
        settings.PingHost ??= "";
        settings.Hotkey ??= "Off";
        settings.DashboardPage ??= "overview";
        settings.Sensors ??= new();
        settings.AlertRules ??= new();
        settings.Panels ??= new();
        settings.Panels.RemoveAll(p => p == null!);
        foreach (var panel in settings.Panels) PanelGrid.Repair(panel);
        settings.IntervalMs = Math.Clamp(settings.IntervalMs, 500, 60_000);
        settings.HistoryRetentionDays = Math.Clamp(settings.HistoryRetentionDays, 1, 3650);
        settings.WidgetScale = Math.Clamp(settings.WidgetScale, 25, 400);
        settings.AlertRules.RemoveAll(r => r == null! || (r.Sensor == null && (r.Series == null || !AlertRule.SeriesTargets.ContainsKey(r.Series))));

        // Keep the item list complete if new kinds were added in an update.
        foreach (var def in DefaultWidgetItems())
            if (settings.WidgetItems.All(i => i.Kind != def.Kind)) settings.WidgetItems.Add(new WidgetItem { Kind = def.Kind, Label = def.Label });
        // One item per built-in kind; sensor items are kept once per sensor, and dropped if they lost their sensor.
        settings.WidgetItems = settings.WidgetItems
            .Where(i => i.Kind != WidgetKind.Sensor || i.Sensor != null)
            .GroupBy(i => i.Kind == WidgetKind.Sensor ? "sensor:" + i.Sensor!.Id : i.Kind.ToString())
            .Select(g => g.First()).ToList();
    }

    public void Save() => SaveTo(FilePath);

    internal void SaveTo(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (_keepOldFile)
            {
                if (File.Exists(path)) File.Copy(path, path + ".bad", overwrite: true); // if this fails too, nothing is saved
                _keepOldFile = false;
            }
            // Written next to it and swapped in, so losing power half-way can't leave a cut-off file.
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex)
        {
            Program.Log("Couldn't save settings: " + ex);
        }
    }
}
