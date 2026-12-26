using System.Diagnostics;

namespace PCVitals;

sealed class TrayContext : ApplicationContext, ISettingsHost
{
    sealed record MetricInfo(string Label, string Short, Color Accent);

    // Tray icons sit on the taskbar, so they use the bright accents regardless of the app theme.
    static readonly Dictionary<TrayMetric, MetricInfo> Metrics = new()
    {
        [TrayMetric.CpuTemp] = new("CPU temperature", "CPU", Theme.DarkPalette.Cpu),
        [TrayMetric.CpuLoad] = new("CPU usage", "CPU%", Theme.DarkPalette.Cpu),
        [TrayMetric.GpuTemp] = new("GPU temperature", "GPU", Theme.DarkPalette.Gpu),
        [TrayMetric.GpuLoad] = new("GPU usage", "GPU%", Theme.DarkPalette.Gpu),
        [TrayMetric.RamLoad] = new("Memory usage", "RAM%", Theme.DarkPalette.Ram),
        [TrayMetric.Power] = new("CPU + GPU power", "WATT", Theme.DarkPalette.Power),
    };

    readonly AppSettings _settings;
    readonly bool _isAdmin;
    readonly HardwareService _hw = new(lean: true);
    readonly DashboardForm _dash;
    readonly TaskbarWidget _widget;
    // Strips on other displays' taskbars, keyed by taskbar window (when "Show on all displays" is on).
    readonly Dictionary<IntPtr, TaskbarWidget> _extraWidgets = new();
    // Desktop panels, one per entry in settings (in order); only enabled ones are on screen.
    readonly List<DesktopPanel> _panels = new();
    int _placementTicks;
    readonly ContextMenuStrip _menu;
    readonly ContextMenuStrip _panelMenu;
    readonly Hotkeys _hotkeys = new();
    readonly System.Windows.Forms.Timer _placementTimer = new() { Interval = 1000 };
    readonly Dictionary<TrayMetric, NotifyIcon> _icons = new();
    readonly Dictionary<TrayMetric, (IntPtr Handle, string Key)> _hIcons = new();
    readonly Dictionary<int, ToolStripMenuItem> _intervalItems = new();
    readonly AlertEngine _alertEngine = new();
    readonly AlertLog _alertLog = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCVitals", "alert-history.json"));
    /// <summary>Copies of the rules for the poll thread; replaced (not changed) when settings change.</summary>
    AlertRule[] _alertRules = Array.Empty<AlertRule>();
    NotifyIcon? _logo;
    IntPtr _logoHandle;
    ToolStripMenuItem _autostartItem = null!, _widgetItem = null!, _panelItem = null!;
    SettingsForm? _settingsForm;
    bool _taskbarLight = Theme.TaskbarIsLight();
    bool _exiting;
    int _snapshots;
    bool _calibrationStarted;
    string? _hotkeyRegistered;
    WidgetKind? _alertPage;
    Action? _balloonClick;

    public TrayContext(AppSettings settings, bool isAdmin, bool openDashboard)
    {
        _settings = settings;
        _isAdmin = isAdmin;

        Startup.Step("creating the dashboard window");
        _dash = new DashboardForm(settings, isAdmin) { HistoryProvider = _hw.GetHistory, MinuteHistoryProvider = _hw.GetMinuteHistory };
        _ = _dash.Handle; // create the window now so we can marshal sensor updates onto the UI thread
        _dash.RestartAsAdminRequested += RestartElevated;
        _dash.SettingsRequested += () => OpenSettings();
        _dash.SensorsChanged += () =>
        {
            _settings.Save();
            SettingsChanged();
            _settingsForm?.SensorItemsChanged();
        };
        _dash.ResetMinMaxRequested += _hw.ResetMinMax;
        _dash.AddAlertRequested += AddAlertFor;
        _dash.AddToPanelRequested += AddSensorToPanel;
        // Poll everything only while the dashboard is on screen; minimised or closed, go back to the lean polling.
        void DashboardShownChanged()
        {
            if (_hw.DetailedMode == _dash.OnScreen) return;
            _hw.DetailedMode = _dash.OnScreen;
            if (_dash.OnScreen)
            {
                if (_hw.Latest is { } latest) _dash.SetSnapshot(latest);
                _hw.Poke();
            }
            else
            {
                _dash.Rest();
                _longRange = null; // the 7 d / 30 d data is only kept while the dashboard is open
                Native.TrimWorkingSet();
            }
        }
        _dash.VisibleChanged += (_, _) => DashboardShownChanged();
        _dash.Resize += (_, _) => DashboardShownChanged();

        Startup.Step("creating the taskbar strip and tray icon");
        _menu = BuildMenu();
        _panelMenu = BuildPanelMenu();
        _widget = new TaskbarWidget(settings, _menu) { LightTaskbar = _taskbarLight };
        _widget.ItemClicked += v => ToggleDashboard(v.Kind, pageKey: v.Page);
        // Windows closing a window for us (shutdown, Task Scheduler "End") means the app should exit.
        _widget.FormClosed += (_, _) => Exit();
        _dash.FormClosed += (_, _) => Exit();
        SyncIcons();

        Startup.Step("finishing the setup");
        _hotkeys.Pressed += () => ToggleDashboard(null, fromHotkey: true);
        ApplyHotkey();
        Theme.Changed += OnThemeChanged;

        // The taskbar can move/resize (tray icons added, explorer restart, fullscreen games)
        // independently of sensor updates; this cheap check keeps the widget placed correctly.
        // An auto-hiding taskbar slides in and out in ~200 ms, so poll faster only in that case.
        _placementTimer.Tick += (_, _) =>
        {
            if (_exiting || _widget.IsDisposed) return;
            NoticeSlowStart();
            if (_hw.Latest == null && Environment.TickCount64 - _startedAt > 3000) _dash.ShowWaitingFor(_hw.Stage);
            CheckForUpdatesIfDue();
            _placementTimer.Interval = _widget.CheckPlacement() ? 150 : 1000;
            foreach (var extra in _extraWidgets.Values) extra.CheckPlacement();
            foreach (var panel in _panels) panel.CheckPlacement();
            // Displays come and go rarely; look for added/removed taskbars every few seconds.
            if (++_placementTicks % 5 == 0) SyncExtraWidgets();
        };
        _placementTimer.Start();
        _awayWatcher = new AwayWatcher(_away);
        Startup.Step("showing the desktop panels");
        SyncPanels();
        // Pictures from panels that were since deleted or changed. Settings that couldn't be read say nothing about which are used.
        if (_settings.LoadProblem == null) PanelImages.Prune(_settings.Panels);
        if (_isAdmin)
        {
            if (_settings.LoadProblem == null) AdminApprovals.Tidy(_settings.AlertRules);
        }

        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        ListenForExitSignal();

        ApplyToService();
        foreach (var (gpu, ratio) in _settings.GpuPowerPerPercent) _hw.PowerPerPercent[gpu] = ratio;
        _hw.PowerCalibrationChanged += () =>
        {
            try { _dash.BeginInvoke(SavePowerCalibration); }
            catch (InvalidOperationException) { }
        };
        Startup.Step("opening the saved history");
        ApplyHistory(seed: true);
        ApplyLatency();
        // Alerts are judged on the poll thread (cheap); their actions run on the UI thread.
        _hw.AddConsumer(new SnapshotConsumer(snap =>
        {
            var events = _alertEngine.Evaluate(Volatile.Read(ref _alertRules), snap.Time, r => r.ValueIn(snap), TimeSpan.FromMilliseconds(Environment.TickCount64));
            if (events.Count == 0 || _exiting) return;
            try { _dash.BeginInvoke(() => OnAlerts(events, snap)); }
            catch (InvalidOperationException) { }
        }));
        _hw.AddConsumer(new SnapshotConsumer(snap =>
        {
            if (_exiting) return;
            try { _dash.BeginInvoke(() => OnSnapshot(snap)); }
            catch (InvalidOperationException) { }
        }));
        _hw.Start();
        ListenForShowSignal();
        // The strip hides with an auto-hiding taskbar and Windows 11 puts new tray icons behind the ^ arrow, so a start by
        // hand that opened no window looked like nothing happened. Posted: it runs once messages are being handled.
        Startup.Step("opening the dashboard");
        _dash.BeginInvoke(() =>
        {
            if (openDashboard && !_exiting) ShowDashboard();
            Startup.Done();
            Program.Log(openDashboard ? "Started; the dashboard is open." : "Started in the background.");
        });
    }

    // ---- Slow or stuck start ----------------------------------------------------------------

    const int SlowStartMs = 30_000;
    readonly long _startedAt = Environment.TickCount64;
    bool _slowStartNoticed;

    /// <summary>The strip waits for the first reading. If a driver holds that up, say so instead of showing nothing.</summary>
    void NoticeSlowStart()
    {
        if (_slowStartNoticed || _hw.Latest != null || Environment.TickCount64 - _startedAt < SlowStartMs) return;
        _slowStartNoticed = true;
        Program.Log($"No sensor reading {SlowStartMs / 1000} s after starting (stuck at: {_hw.Stage}).");
        ShowNotification("Still waiting for the sensors",
                         $"PC Vitals is running, but hasn't had a reading yet ({_hw.Stage}). The taskbar stats appear after the first one.",
                         ToolTipIcon.Warning, null, () => ShowDashboard());
    }

    // ---- Things to tell the user once ---------------------------------------------------------

    /// <summary>The settings couldn't be read, so everything looks different: say why. False when nothing was wrong.</summary>
    bool NoticeSettingsProblem()
    {
        if (_settings.LoadProblem is not { } problem) return false;
        ShowNotification("PC Vitals started with default settings", problem, ToolTipIcon.Warning, null, () => OpenSettings("general"));
        return true;
    }

    /// <summary>Alerts that may not do what they are set to until they are approved (see <see cref="AdminApprovals"/>).</summary>
    bool NoticeUnapprovedAlerts()
    {
        if (!_isAdmin || !_settings.AlertRules.Any(r => r.Enabled && AdminApprovals.Wants(r) && !AdminApprovals.IsApproved(r))) return false;
        ShowNotification("An alert needs your approval",
                         "An alert is set to run a program as administrator, but that program isn't approved on this PC (or has changed). Click here, open the alert and save it.",
                         ToolTipIcon.Warning, null, () => OpenSettings("alerts"));
        return true;
    }

    long _nextUpdateLook = Environment.TickCount64 + 60_000;

    /// <summary>Once a day, if the user switched it on: asks GitHub for the newest version and announces each one once.</summary>
    void CheckForUpdatesIfDue()
    {
        if (!_settings.CheckForUpdates || Environment.TickCount64 < _nextUpdateLook) return;
        _nextUpdateLook = Environment.TickCount64 + 3600_000; // failed (no network, say): again in an hour
        if (!UpdateCheck.IsDue(_settings, DateTime.UtcNow)) return;
        Task.Run(async () =>
        {
            try
            {
                var latest = await UpdateCheck.LatestAsync();
                BeginInvokeSafe(() =>
                {
                    if (_exiting) return;
                    _settings.UpdateCheckedUtc = DateTime.UtcNow;
                    bool announce = UpdateCheck.ShouldAnnounce(_settings, latest, UpdateCheck.Current);
                    if (announce) _settings.UpdateAnnounced = latest.ToString(3);
                    _settings.Save();
                    if (announce)
                        ShowNotification($"PC Vitals {latest.ToString(3)} is available", $"You have {UpdateCheck.Current.ToString(3)}. Click here to open the download page.",
                                         ToolTipIcon.Info, null, UpdateCheck.OpenDownloadPage);
                });
            }
            catch (Exception ex)
            {
                HardwareService.LogOnce("update-check", "Couldn't check for a newer version: " + ex.Message);
            }
        });
    }

    // ---- History on disk ------------------------------------------------------------------

    HistoryArchive? _archive;
    HistoryRecorder? _recorder;
    HistoryRange? _longRange;
    int _longRangeSeconds;
    DateTime _longRangeLoaded;
    bool _longRangeLoading;

    /// <summary>Starts or stops saving history to match the settings.</summary>
    void ApplyHistory(bool seed = false)
    {
        if (_settings.HistoryEnabled && _recorder == null)
        {
            try
            {
                _archive ??= new HistoryArchive(HistoryArchive.DefaultDir);
                _recorder = new HistoryRecorder(_archive, key => HeadlineSeries.Describe(key, _hw.Latest)) { RetentionDays = _settings.HistoryRetentionDays };
                _hw.History.MinuteClosed += _recorder.Enqueue;
                var archive = _archive;
                // On the poll thread before its first reading, so the 1 h / 24 h graphs continue where they left off.
                if (seed) _hw.Enqueue(_ => _hw.History.Seed(archive.Load(DateTime.Now.AddHours(-24), DateTime.Now, 1)));
            }
            catch (Exception ex)
            {
                Program.Log("Couldn't start saving history: " + ex);
            }
        }
        else if (!_settings.HistoryEnabled && _recorder != null)
        {
            _hw.History.MinuteClosed -= _recorder.Enqueue;
            _recorder.Dispose();
            _recorder = null;
        }
        if (_recorder != null && _recorder.RetentionDays != _settings.HistoryRetentionDays)
        {
            _recorder.RetentionDays = _settings.HistoryRetentionDays;
            _recorder.MaintainNow();
        }
        _dash.LongHistoryProvider = _recorder != null ? LongHistory : null;
        _longRange = null;
    }

    /// <summary>
    /// The 7 d / 30 d graph data: loaded in the background (5-minute or hourly buckets), kept for a
    /// minute while the dashboard shows it. Null while loading.
    /// </summary>
    HistoryRange? LongHistory(int seconds)
    {
        bool fresh = _longRange != null && _longRangeSeconds == seconds && (DateTime.Now - _longRangeLoaded).TotalSeconds < 60;
        if (fresh || _longRangeLoading || _archive is not { } archive) return _longRangeSeconds == seconds ? _longRange : null;
        _longRangeLoading = true;
        int bucket = seconds > 7 * 86400 ? 60 : 5;
        Task.Run(() =>
        {
            HistoryRange? range = null;
            try { range = archive.Load(DateTime.Now.AddSeconds(-seconds), DateTime.Now, bucket); }
            catch (Exception ex) { Program.Log("Couldn't read history: " + ex); }
            try
            {
                _dash.BeginInvoke(() =>
                {
                    _longRange = range;
                    _longRangeSeconds = seconds;
                    _longRangeLoaded = DateTime.Now;
                    _longRangeLoading = false;
                    _dash.RefreshView();
                });
            }
            catch (InvalidOperationException) { }
        });
        return _longRangeSeconds == seconds ? _longRange : null;
    }

    // ---- Ping ---------------------------------------------------------------------------------

    LatencyMonitor? _latency;
    string? _latencyHost;

    /// <summary>Starts, restarts (new host) or stops the opt-in ping to match the settings.</summary>
    void ApplyLatency()
    {
        var host = _settings.PingEnabled ? _settings.PingHost.Trim() : null;
        if (host == _latencyHost && (_latency != null) == _settings.PingEnabled) return;
        _hw.Latency = null;
        _latency?.Dispose();
        _latency = _settings.PingEnabled ? new LatencyMonitor(host) : null;
        _latencyHost = host;
        _hw.Latency = _latency;
    }

    public long HistorySizeBytes => _archive?.SizeBytes() ?? 0;

    public Task DeleteHistoryAsync()
    {
        _longRange = null;
        if (_recorder != null) return _recorder.DeleteAllAsync();
        _archive ??= new HistoryArchive(HistoryArchive.DefaultDir);
        _archive.DeleteAll();
        return Task.CompletedTask;
    }

    public HistoryArchive? Archive => _settings.HistoryEnabled ? _archive : null;

    /// <summary>"Add alert…" from a sensor in the dashboard: the rule editor, starting on that sensor.</summary>
    void AddAlertFor(SensorKey key)
    {
        var rule = AlertEditor.Edit(_dash, new AlertRule { Sensor = key }, () => _hw.Latest, _settings, TestAlert);
        if (rule == null) return;
        _settings.AlertRules.Add(rule);
        _settings.Save();
        SettingsChanged();
        _settingsForm?.AlertsChanged();
    }

    public AlertLog AlertLog => _alertLog;
    public DateTime? LastFired(string ruleId) => _alertEngine.LastFired(ruleId);

    public void TestAlert(AlertRule rule)
    {
        var snap = _hw.Latest;
        var value = snap != null && rule.ValueIn(snap) is { } v ? AlertText.Value(rule, v) : "not available";
        RunAlertActions(rule, AlertText.Target(rule, snap, _settings), $"Test: now {value}; alerts when {AlertText.Condition(rule)}.", DateTime.Now, snap);
        _settingsForm?.AlertsChanged();
    }

    void ApplyToService()
    {
        _hw.IntervalMs = _settings.IntervalMs;
        _hw.PreferredGpuId = _settings.PrimaryGpuId;
        bool Shown(WidgetKind k) => _settings.WidgetEnabled && _settings.WidgetItems.Any(i => i.Enabled && i.Kind == k);
        // A busy scene is usually a hidden panel, but its readings are needed while it is showing.
        var onPanels = _settings.Panels.Where(p => p.Enabled).SelectMany(p => new[] { p, SceneSwitcher.FindScene(p, _settings.Panels) }).OfType<PanelLayout>().Distinct().SelectMany(p => p.Tiles).Select(PanelSources.Needs).ToList();
        _hw.NeedStorage = Shown(WidgetKind.Disk) || onPanels.Any(n => n.Storage);
        _hw.NeedBoard = Shown(WidgetKind.Board) || onPanels.Any(n => n.Board);
        _hw.NeedSecondGpu = Shown(WidgetKind.SecondGpu) || onPanels.Any(n => n.SecondGpu);
        _hw.NeedBattery = Shown(WidgetKind.Battery) || onPanels.Any(n => n.Battery);
        _hw.TrackedSensors = _settings.TrackedSensors(_hw.Latest);
        Volatile.Write(ref _alertRules, _settings.AlertRules.Select(r => r.Clone()).ToArray());
    }

    void SyncExtraWidgets()
    {
        var wanted = _settings.WidgetEnabled && _settings.ShowOnAllDisplays
            ? Native.FindSecondaryTaskbars().Select(t => t.Handle).ToHashSet()
            : new HashSet<IntPtr>();
        foreach (var handle in _extraWidgets.Keys.Where(h => !wanted.Contains(h)).ToList())
        {
            var w = _extraWidgets[handle];
            _extraWidgets.Remove(handle);
            w.AllowClose = true;
            w.Close();
            w.Dispose();
        }
        foreach (var handle in wanted.Where(h => !_extraWidgets.ContainsKey(h)))
        {
            var w = new TaskbarWidget(_settings, _menu, handle) { LightTaskbar = _taskbarLight };
            w.ItemClicked += v => ToggleDashboard(v.Kind, pageKey: v.Page);
            _extraWidgets[handle] = w;
            if (_hw.Latest is { } snap) w.SetSnapshot(snap);
        }
    }

    /// <summary>One panel window per panel in settings, each showing its current layout.</summary>
    void SyncPanels()
    {
        while (_panels.Count > _settings.Panels.Count)
        {
            var gone = _panels[^1];
            _panels.RemoveAt(_panels.Count - 1);
            gone.AllowClose = true;
            gone.Close();
            gone.Dispose();
        }
        for (int i = 0; i < _settings.Panels.Count; i++)
        {
            if (i == _panels.Count)
            {
                // Its window handle is only made when it is first shown, so a hidden panel costs nothing.
                var panel = new DesktopPanel(_settings, _settings.Panels[i], _hw.GetHistory) { Away = _away };
                panel.TileClicked += page => ShowDashboard(null, false, page);
                panel.MenuRequested += p =>
                {
                    _panelMenuTarget = panel;
                    _panelMenu.Show(p);
                };
                // Windows closing it (shutdown) means exit; a panel removed in Settings is closed by us (AllowClose).
                panel.FormClosed += (_, _) => { if (!panel.AllowClose) Exit(); };
                _panels.Add(panel);
            }
            ApplyScene(i);
            if (_hw.Latest is { } snap) _panels[i].SetSnapshot(snap);
        }
        var ids = _settings.Panels.Select(p => p.Id).ToHashSet();
        foreach (var gone in _switchers.Keys.Where(k => !ids.Contains(k)).ToList()) { _switchers.Remove(gone); _sceneShown.Remove(gone); }
    }

    // ---- Scenes: a panel shows another panel's layout while the PC is busy ---------------------

    readonly Dictionary<string, SceneSwitcher> _switchers = new();
    /// <summary>Per panel id: the id of the layout its window shows now (its own, or its scene's).</summary>
    readonly Dictionary<string, string> _sceneShown = new();

    /// <summary>Applies the layout panel <paramref name="i"/> should show now: its own, or its scene merged with its own window options.</summary>
    void ApplyScene(int i)
    {
        var host = _settings.Panels[i];
        var scene = _sceneShown.TryGetValue(host.Id, out var shown) && shown != host.Id ? SceneSwitcher.FindScene(host, _settings.Panels) : null;
        if (scene != null && scene.Id == shown)
        {
            _panels[i].Home = host;
            _panels[i].Apply(SceneSwitcher.Merge(host, scene));
        }
        else
        {
            _sceneShown.Remove(host.Id);
            _panels[i].Home = null;
            _panels[i].Apply(host);
        }
    }

    /// <summary>Feeds the reading to each panel's switcher and re-applies a panel only when its scene changes.</summary>
    void UpdateScenes(Snapshot snap)
    {
        bool? fullscreen = null;
        for (int i = 0; i < _panels.Count && i < _settings.Panels.Count; i++)
        {
            var host = _settings.Panels[i];
            if (SceneSwitcher.FindScene(host, _settings.Panels) == null)
            {
                // Scene turned off: forget its state, so turning it on again waits for a busy spell as usual.
                _switchers.Remove(host.Id);
                continue;
            }
            if (!_switchers.TryGetValue(host.Id, out var switcher)) _switchers[host.Id] = switcher = new SceneSwitcher();
            if (host.SceneTrigger == SceneTrigger.Fullscreen)
                fullscreen ??= Screen.PrimaryScreen is { } main && Native.FullscreenAppOn(main);
            string id = switcher.Update(DateTime.UtcNow, host, _settings.Panels, snap.Summary, fullscreen ?? false);
            if (_sceneShown.GetValueOrDefault(host.Id, host.Id) == id) continue;
            _sceneShown[host.Id] = id;
            ApplyScene(i);
        }
    }

    DesktopPanel? _panelMenuTarget;
    /// <summary>Locked session / display off, shared by every panel so they stop drawing together.</summary>
    readonly AwayState _away = new();
    AwayWatcher? _awayWatcher;

    /// <summary>On a laptop, turn the battery item on the first time a battery shows up.</summary>
    void EnableBatteryItemOnce(Snapshot snap)
    {
        if (_settings.BatteryItemAutoEnabled || snap.Summary.Battery == null) return;
        _settings.BatteryItemAutoEnabled = true;
        var item = _settings.WidgetItems.FirstOrDefault(i => i.Kind == WidgetKind.Battery);
        if (item != null) item.Enabled = true;
        _settings.Save();
        SettingsChanged();
    }

    void ApplyHotkey()
    {
        if (_hotkeyRegistered == _settings.Hotkey) return;
        _hotkeyRegistered = _settings.Hotkey;
        if (!_hotkeys.Set(_settings.Hotkey))
            ShowNotification("Shortcut unavailable", $"{_settings.Hotkey} is already used by another app. Pick a different shortcut in Settings.", ToolTipIcon.Info, null);
    }

    void OnSnapshot(Snapshot snap)
    {
        if (_exiting) return;
        foreach (var metric in _icons.Keys) UpdateIcon(metric, snap.Summary);
        UpdateLogoTooltip(snap.Summary);
        _widget.SetSnapshot(snap);
        foreach (var extra in _extraWidgets.Values) extra.SetSnapshot(snap);
        UpdateScenes(snap);
        foreach (var panel in _panels) panel.SetSnapshot(snap);
        foreach (var editor in _editors.Values) editor.SetSnapshot(snap);
        if (_dash.OnScreen) _dash.SetSnapshot(snap);
        _settingsForm?.SetSnapshot(snap);

        _snapshots++;
        if (_snapshots == 1)
        {
            StartPowerCalibrationIfNeeded(snap);
            if (!NoticeSettingsProblem() && !NoticeUnapprovedAlerts()) NoticeMissingPawnIo();
        }
        // Favourites are stored by id; their keys come from a snapshot (drives appear in the second).
        if (_snapshots <= 2) ApplyToService();
        // The battery group is discovered with the deferred groups on the second poll.
        if (_snapshots == 2) EnableBatteryItemOnce(snap);
        // Discovery (drives especially) allocates a lot once. The deferred groups are found on the
        // second poll, so give everything back after the third.
        if (_snapshots == 3)
        {
            LogHeapAfterDiscovery();
            // Copies and checks files: after the sensors are up, so it doesn't compete with them.
            if (_isAdmin) Task.Run(Autostart.Repair);
            Native.TrimWorkingSet();
        }
    }

    /// <summary>
    /// The heap's high point is drive discovery (~40 MB with 3 drives). Note it when it gets near the
    /// GC's hard limit (PCVitals.csproj), so a many-drive PC that runs out of memory shows up in the log.
    /// </summary>
    static void LogHeapAfterDiscovery()
    {
        var info = GC.GetGCMemoryInfo();
        long committedMb = info.TotalCommittedBytes >> 20, limitMb = info.TotalAvailableMemoryBytes >> 20;
        if (committedMb * 4 >= limitMb * 3)
            Program.Log($"Managed heap after hardware discovery: {committedMb} MB committed of a {limitMb} MB limit " +
                        $"({info.HeapSizeBytes >> 20} MB in use).");
    }

    // ---- Alerts -----------------------------------------------------------------------------

    void OnAlerts(List<AlertEvent> events, Snapshot snap)
    {
        foreach (var e in events)
        {
            var name = AlertText.Target(e.Rule, snap, _settings);
            var value = AlertText.Value(e.Rule, e.Value);
            if (!e.Fired)
            {
                _alertLog.Add(new AlertLog.Entry(e.Time, e.Rule.Id, name, $"Back to {value}"));
                continue;
            }
            RunAlertActions(e.Rule, name, $"Now {value}: {AlertText.Condition(e.Rule)}.", e.Time, snap);
        }
        _settingsForm?.AlertsChanged();
    }

    void RunAlertActions(AlertRule rule, string name, string text, DateTime time, Snapshot? snap)
    {
        if (AlertActions.RunProgram(rule) is { } error) text += $" Couldn't run {Path.GetFileName(rule.RunProgram)}: {error}";
        AlertActions.PlaySound(rule.Sound);
        var page = AlertText.Page(rule, snap);
        if (rule.Notify)
            ShowNotification($"{name} is {(rule.Condition == AlertCondition.Above ? "high" : "low")}", text, ToolTipIcon.Warning, null,
                             () => ShowDashboard(null, false, page));
        _alertLog.Add(new AlertLog.Entry(time, rule.Id, name, text));
    }

    void ShowNotification(string title, string text, ToolTipIcon icon, WidgetKind? page, Action? onClick = null)
    {
        var notifyIcon = _logo ?? _icons.Values.FirstOrDefault();
        if (notifyIcon == null) return;
        _alertPage = page;
        _balloonClick = onClick;
        notifyIcon.ShowBalloonTip(10000, title, text, icon);
    }

    /// <summary>
    /// Without PawnIO, CPU temperature/power and motherboard sensors silently read nothing. Tell the
    /// user once (the dashboard keeps a banner for it).
    /// </summary>
    void NoticeMissingPawnIo()
    {
        if (!_isAdmin || _settings.PawnIoNoticeShown || HardwareService.PawnIoStatus().Installed != false) return;
        _settings.PawnIoNoticeShown = true;
        _settings.Save();
        ShowNotification("CPU temperatures need PawnIO",
                         "Install the free PawnIO driver (click here), then restart PC Vitals to see CPU temperature, power and motherboard sensors.",
                         ToolTipIcon.Info, null, () =>
                         {
                             try { Process.Start(new ProcessStartInfo(DashboardView.PawnIoUrl) { UseShellExecute = true }); }
                             catch { }
                         });
    }

    // ---- GPU power calibration --------------------------------------------------------------

    void SavePowerCalibration()
    {
        lock (_hw.PowerPerPercent)
            _settings.GpuPowerPerPercent = new Dictionary<string, float>(_hw.PowerPerPercent);
        _settings.Save();
    }

    /// <summary>
    /// First run on an NVIDIA card: learn its watts-per-percent ratio in a short-lived child process
    /// that loads NVML, so this long-running process never has to (see HardwareService).
    /// </summary>
    void StartPowerCalibrationIfNeeded(Snapshot snap, bool force = false)
    {
        var missing = snap.Hardware.Where(h => h.Type == LibreHardwareMonitor.Hardware.HardwareType.GpuNvidia)
                                   .Any(h => force || !_settings.GpuPowerPerPercent.ContainsKey(_hw.GpuKey(h.Id, h.Name)));
        if (_calibrationStarted || !_hw.GpuPowerEstimated || !missing) return;
        _calibrationStarted = true;
        var file = Path.Combine(Path.GetTempPath(), $"pcvitals-calibration-{Environment.ProcessId}.txt");
        try
        {
            var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--calibrate-gpu-power \"{file}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p == null)
            {
                _calibrationStarted = false;
                return;
            }
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) =>
            {
                try
                {
                    foreach (var line in File.ReadAllLines(file))
                    {
                        var parts = line.Split('\t');
                        if (parts.Length == 2 && float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                                                                 System.Globalization.CultureInfo.InvariantCulture, out var ratio) && ratio > 0)
                            lock (_hw.PowerPerPercent) _hw.PowerPerPercent[parts[0]] = ratio;
                    }
                    File.Delete(file);
                    _dash.BeginInvoke(SavePowerCalibration);
                }
                catch
                {
                }
                _calibrationStarted = false;
                p.Dispose();
            };
        }
        catch (Exception ex)
        {
            // Without calibration GPU watts just stay "--" until the dashboard is opened.
            _calibrationStarted = false;
            Program.Log("calibration failed to start: " + ex);
        }
    }

    /// <summary>Lets a newer build replace this instance (see Program's --replace).</summary>
    void ListenForExitSignal()
    {
        var signal = Program.CreateExitSignal();
        if (signal == null) return;
        new Thread(() =>
        {
            signal.WaitOne();
            if (_exiting) return;
            try { _dash.BeginInvoke(Exit); }
            catch (InvalidOperationException) { }
        }) { IsBackground = true, Name = "Exit signal" }.Start();
    }

    /// <summary>Starting PC Vitals again while it runs opens the dashboard of the running one.</summary>
    void ListenForShowSignal()
    {
        if (Program.CreateShowSignals() is not var (show, shown)) return;
        new Thread(() =>
        {
            while (true)
            {
                show.WaitOne();
                if (_exiting) return;
                // Answered from the UI thread, so a stuck window isn't reported as shown.
                BeginInvokeSafe(() =>
                {
                    if (_exiting) return;
                    ShowDashboard();
                    shown.Set();
                });
            }
        }) { IsBackground = true, Name = "Show signal" }.Start();
    }

    // ---- ISettingsHost ----------------------------------------------------------------------

    public AppSettings Settings => _settings;
    public bool IsAdmin => _isAdmin;
    public Snapshot? Latest => _hw.Latest;
    public string? WidgetFitNote => _widget.FitNote;
    public bool GpuPowerEstimated => _hw.GpuPowerEstimated;

    public IReadOnlyDictionary<string, float> PowerRatios
    {
        get
        {
            lock (_hw.PowerPerPercent) return new Dictionary<string, float>(_hw.PowerPerPercent);
        }
    }

    public void SettingsChanged()
    {
        ApplyToService();
        ApplyHistory();
        ApplyLatency();
        _hw.Poke();
        Fmt.Fahrenheit = _settings.Fahrenheit;
        Vitals.IntervalMs = _settings.IntervalMs;
        DashText.Apply(_settings);
        ApplyHotkey();
        SyncIcons();
        foreach (var metric in _icons.Keys) UpdateIcon(metric, _hw.Latest?.Summary, force: true);
        _widget.Redraw(force: true);
        SyncExtraWidgets();
        foreach (var extra in _extraWidgets.Values) extra.Redraw(force: true);
        SyncPanels();
        _dash.ApplyTheme();
        _widgetItem.Checked = _settings.WidgetEnabled;
        foreach (var (value, item) in _intervalItems) item.Checked = value == _settings.IntervalMs;
        // Last: may rebuild the settings window in the new colours.
        Theme.Apply(_settings.ColorTheme);
    }

    public int ExportHistory(string path) => _hw.ExportCsv(path);

    public void RecalibrateGpuPower()
    {
        if (_hw.Latest is { } snap) StartPowerCalibrationIfNeeded(snap, force: true);
    }

    public void ReopenSettings(string page)
    {
        if (_settingsForm is not { IsDisposed: false } form) return;
        var bounds = form.Bounds;
        form.Close();
        OpenSettings(page, bounds);
    }

    // ---- Tray icons -------------------------------------------------------------------------

    void SyncIcons()
    {
        foreach (var metric in _icons.Keys.ToList())
        {
            if (_settings.TrayMetrics.Contains(metric)) continue;
            _icons[metric].Visible = false;
            _icons[metric].Dispose();
            _icons.Remove(metric);
            if (_hIcons.Remove(metric, out var h)) TrayIconRenderer.Destroy(h.Handle);
        }

        // Windows orders tray icons by creation, so (re)create in the canonical metric order.
        foreach (var metric in Enum.GetValues<TrayMetric>())
        {
            if (!_settings.TrayMetrics.Contains(metric) || _icons.ContainsKey(metric)) continue;
            var icon = CreateNotifyIcon();
            _icons[metric] = icon;
            UpdateIcon(metric, _hw.Latest?.Summary, force: true);
            icon.Visible = true;
        }

        // Always keep one way into the app: the logo icon when no metric icons are shown.
        bool wantLogo = _icons.Count == 0;
        if (wantLogo && _logo == null)
        {
            _logoHandle = TrayIconRenderer.RenderLogo(SystemInformation.SmallIconSize.Width);
            _logo = CreateNotifyIcon();
            _logo.Icon = Icon.FromHandle(_logoHandle);
            UpdateLogoTooltip(_hw.Latest?.Summary);
            _logo.Visible = true;
        }
        else if (!wantLogo && _logo != null)
        {
            _logo.Visible = false;
            _logo.Dispose();
            _logo = null;
            TrayIconRenderer.Destroy(_logoHandle);
            _logoHandle = IntPtr.Zero;
        }
    }

    NotifyIcon CreateNotifyIcon()
    {
        var icon = new NotifyIcon { ContextMenuStrip = _menu, Text = "PC Vitals" };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ToggleDashboard(null);
        };
        icon.BalloonTipClicked += (_, _) =>
        {
            if (_balloonClick is { } click) click();
            else if (_alertPage is { } page) ShowDashboard(page);
        };
        return icon;
    }

    void UpdateLogoTooltip(Summary? s)
    {
        if (_logo != null) _logo.Text = Truncate(BuildTooltip(null, s), 127);
    }

    void UpdateIcon(TrayMetric metric, Summary? s, bool force = false)
    {
        if (!_icons.TryGetValue(metric, out var icon)) return;
        var info = Metrics[metric];

        float? value = metric switch
        {
            TrayMetric.CpuTemp => s?.CpuTemp,
            TrayMetric.CpuLoad => s?.CpuLoad,
            TrayMetric.GpuTemp => s?.Gpu?.Temp,
            TrayMetric.GpuLoad => s?.Gpu?.Load,
            TrayMetric.RamLoad => s?.RamLoad,
            TrayMetric.Power => s?.TotalPower,
            _ => null,
        };
        bool isTemp = metric is TrayMetric.CpuTemp or TrayMetric.GpuTemp;
        float max = metric == TrayMetric.Power ? 600 : 100;
        bool withLabel = _settings.TrayStyle == TrayIconStyle.LabelAndNumber;

        var accent = Theme.OnTaskbar(info.Accent, _taskbarLight);
        var normal = _taskbarLight ? Color.FromArgb(20, 20, 24) : Color.White;
        var textColor = isTemp ? Theme.TaskbarTemp(value, _taskbarLight, normal) : normal;
        var shown = isTemp && value is { } c ? Fmt.TempValue(c) : value;
        var text = shown is { } v ? Math.Min(v, 999).ToString("0") : "--";
        float? level = withLabel ? null : value / max;

        // Also when the number on the icon stays the same: the rest of the text (GPU, memory) may not.
        var tip = Truncate(BuildTooltip(info.Label, s), 127);
        if (icon.Text != tip) icon.Text = tip;

        // Only rebuild the HICON when what it shows actually changes.
        var key = $"{text}|{textColor.ToArgb()}|{level:0.00}|{withLabel}|{_taskbarLight}";
        if (!force && _hIcons.TryGetValue(metric, out var cur) && cur.Key == key) return;

        var hIcon = TrayIconRenderer.Render(withLabel ? info.Short : null, text, textColor, accent, level,
                                            SystemInformation.SmallIconSize.Width);
        icon.Icon = Icon.FromHandle(hIcon);
        if (_hIcons.TryGetValue(metric, out var old)) TrayIconRenderer.Destroy(old.Handle);
        _hIcons[metric] = (hIcon, key);
    }

    static string BuildTooltip(string? label, Summary? s)
    {
        if (s == null) return "PC Vitals\nReading sensors…";
        var lines = new List<string>();
        if (label != null) lines.Add($"PC Vitals · {label}");
        lines.Add($"CPU {s.CpuShortName}: {Fmt.Num(s.CpuLoad)}% · {Fmt.Temp(s.CpuTemp)} · {Fmt.Num(s.CpuPower)} W");
        if (s.Gpu is { Sleeping: true } asleep)
            lines.Add($"GPU {asleep.ShortName}: sleeping");
        else if (s.Gpu is { } g)
            lines.Add($"GPU {g.ShortName}{(g.Integrated ? " (iGPU)" : "")}: {Fmt.Num(g.Load)}% · {Fmt.Temp(g.Temp)} · {Fmt.Num(g.Power)} W");
        lines.Add($"RAM {Fmt.Num(s.RamUsedGb, "0.0")}/{Fmt.Num(s.RamTotalGb, "0")} GB ({Fmt.Num(s.RamLoad)}%)");
        if (s.ChipsetTemp is { } chipset) lines.Add($"Chipset {Fmt.Temp(chipset)}");
        return string.Join("\n", lines);
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    // ---- Theme ------------------------------------------------------------------------------

    void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
        // "System" follows Windows' app theme; re-evaluate it.
        Theme.Apply(_settings.ColorTheme);
        var light = Theme.TaskbarIsLight();
        if (light == _taskbarLight) return;
        _taskbarLight = light;
        _widget.LightTaskbar = light;
        _widget.Redraw(force: true);
        foreach (var extra in _extraWidgets.Values)
        {
            extra.LightTaskbar = light;
            extra.Redraw(force: true);
        }
        foreach (var metric in _icons.Keys) UpdateIcon(metric, _hw.Latest?.Summary, force: true);
    }

    void OnThemeChanged()
    {
        _dash.ApplyTheme();
        foreach (ToolStripItem item in _menu.Items) ApplyDark(item);
        foreach (ToolStripItem item in _panelMenu.Items) ApplyDark(item);
        if (_settingsForm is { IsDisposed: false } form) form.ApplyTheme(); // recoloured in place, no reopen
        // The floating bar (auto-hidden taskbar) uses the app theme.
        _widget.Redraw(force: true);
        foreach (var extra in _extraWidgets.Values) extra.Redraw(force: true);
        // Panels follow the app theme unless the user picked their own colours.
        foreach (var panel in _panels) panel.Redraw(force: true);
    }

    void BeginInvokeSafe(Action action)
    {
        try { _dash.BeginInvoke(action); }
        catch (InvalidOperationException) { }
    }

    // ---- Dashboard / settings ---------------------------------------------------------------

    /// <summary>
    /// Taskbar item, tray icon or shortcut: bring the dashboard up on that page. If it is already the
    /// window in front and showing that page, minimise it, so the same click toggles it like a
    /// taskbar button.
    /// </summary>
    void ToggleDashboard(WidgetKind? page, bool fromHotkey = false, string? pageKey = null)
    {
        bool switched = page != null && _dash.OnScreen && _dash.SwitchTo(page.Value, pageKey);
        if (_dash.IsForeground && !switched)
        {
            _dash.WindowState = FormWindowState.Minimized;
            return;
        }
        ShowDashboard(page, fromHotkey, pageKey);
    }

    void ShowDashboard(WidgetKind? page = null, bool nearTray = false, string? pageKey = null)
    {
        if (_hw.Latest is { } snap) _dash.SetSnapshot(snap);
        var anchor = Cursor.Position;
        if (nearTray && Screen.PrimaryScreen is { } screen)
            anchor = new Point(screen.WorkingArea.Right - 20, screen.WorkingArea.Bottom - 20);
        _dash.ShowAndActivate(anchor, page, pageKey);
    }

    void OpenSettings(string? page = null, Rectangle? bounds = null)
    {
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }
        _settingsForm = new SettingsForm(this, page);
        if (bounds is { } b)
        {
            _settingsForm.StartPosition = FormStartPosition.Manual;
            _settingsForm.Bounds = b;
        }
        _settingsForm.FormClosed += (sender, _) =>
        {
            if (ReferenceEquals(_settingsForm, sender)) _settingsForm = null;
            Native.TrimWorkingSet();
        };
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    // ---- Menu -------------------------------------------------------------------------------

    ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false, ShowCheckMargin = true };

        var open = new ToolStripMenuItem("Open dashboard", null, (_, _) => ShowDashboard());
        open.Font = new Font(open.Font, FontStyle.Bold);
        menu.Items.Add(open);
        menu.Items.Add(new ToolStripMenuItem("Settings…", null, (_, _) => OpenSettings()));
        menu.Items.Add(new ToolStripSeparator());

        _widgetItem = new ToolStripMenuItem("Show stats on taskbar") { Checked = _settings.WidgetEnabled };
        _widgetItem.Click += (_, _) =>
        {
            _settings.WidgetEnabled = !_settings.WidgetEnabled;
            _settings.Save();
            SettingsChanged();
        };
        menu.Items.Add(_widgetItem);

        // Built each time it opens: one entry per panel. A locked panel lets clicks through, so it is unlocked here.
        _panelItem = new ToolStripMenuItem("Desktop panels");
        _panelItem.DropDownItems.Add(new ToolStripMenuItem("(none)"));
        _panelItem.DropDownOpening += (_, _) => FillPanelsMenu(_panelItem);
        menu.Items.Add(_panelItem);

        var interval = new ToolStripMenuItem("Refresh every");
        foreach (var ms in new[] { 500, 1000, 2000, 5000 })
        {
            var item = new ToolStripMenuItem(ms < 1000 ? $"{ms / 1000.0:0.0} seconds" : $"{ms / 1000} second{(ms > 1000 ? "s" : "")}")
            {
                Checked = _settings.IntervalMs == ms,
            };
            item.Click += (_, _) =>
            {
                _settings.IntervalMs = ms;
                _settings.Save();
                SettingsChanged();
            };
            _intervalItems[ms] = item;
            interval.DropDownItems.Add(item);
        }
        menu.Items.Add(interval);

        _autostartItem = new ToolStripMenuItem(_isAdmin ? "Start with Windows" : "Start with Windows (needs admin)")
        {
            Enabled = _isAdmin,
        };
        _autostartItem.Click += (_, _) => ToggleAutostart();
        menu.Items.Add(_autostartItem);
        // Asking Task Scheduler takes a moment; the menu opens right away and the tick follows.
        menu.Opening += (_, _) => RefreshAutostartItem();

        if (!_isAdmin)
            menu.Items.Add(new ToolStripMenuItem("Restart as administrator", null, (_, _) => RestartElevated()));

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => Exit()));

        foreach (ToolStripItem item in menu.Items) ApplyDark(item);
        return menu;
    }

    /// <summary>
    /// Changes one desktop panel (by id; null for the first), creating one from the Compact preset if there is
    /// none yet.
    /// </summary>
    void SetPanel(string? id, Action<PanelLayout> change)
    {
        var panel = _settings.Panels.FirstOrDefault(p => p.Id == id) ?? PanelPresets.EnsurePanel(_settings, _hw.Latest);
        change(panel);
        _settings.Save();
        SettingsChanged();
        _settingsForm?.PanelChanged();
    }

    void FillPanelsMenu(ToolStripMenuItem parent)
    {
        var items = parent.DropDownItems;
        items.Clear();
        if (_settings.Panels.Count == 0)
            items.Add(new ToolStripMenuItem("Show a desktop panel", null, (_, _) => SetPanel(null, p => p.Enabled = true)));
        foreach (var panel in _settings.Panels)
        {
            var id = panel.Id;
            items.Add(new ToolStripMenuItem($"Show \"{panel.Name}\"", null, (_, _) => SetPanel(id, p => p.Enabled = !p.Enabled)) { Checked = panel.Enabled });
        }
        if (_settings.Panels.Count > 0)
        {
            bool allLocked = _settings.Panels.Where(p => p.Enabled).All(p => p.Locked) && _settings.Panels.Any(p => p.Enabled);
            items.Add(new ToolStripMenuItem("Lock panels (clicks go through)", null, (_, _) =>
            {
                foreach (var p in _settings.Panels) p.Locked = !allLocked;
                SetPanel(null, _ => { });
            }) { Checked = allLocked, Enabled = _settings.Panels.Any(p => p.Enabled) });
        }
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Panel settings…", null, (_, _) => OpenSettings("panel")));
        foreach (ToolStripItem item in items) ApplyDark(item);
    }

    /// <summary>Right-click menu of a desktop panel; acts on the panel that was clicked.</summary>
    ContextMenuStrip BuildPanelMenu()
    {
        var menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false, ShowCheckMargin = true };
        string? Target() => _panelMenuTarget?.Layout.Id;
        var modes = new (PanelMode Mode, string Text)[]
        {
            (PanelMode.AlwaysOnTop, "On top of windows"), (PanelMode.Normal, "Among windows"), (PanelMode.Desktop, "On the desktop (behind windows)"),
        };
        var modeItems = new List<(ToolStripMenuItem Item, PanelMode Mode)>();
        menu.Items.Add(new ToolStripMenuItem("Edit layout…", null, (_, _) => { if (Target() is { } id) EditPanel(id); }) { Font = new Font(menu.Font, FontStyle.Bold) });
        menu.Items.Add(new ToolStripMenuItem("Panel settings…", null, (_, _) =>
        {
            OpenSettings("panel");
            if (Target() is { } id) _settingsForm?.ShowPanel(id);
        }));
        menu.Items.Add(new ToolStripSeparator());
        foreach (var (mode, text) in modes)
        {
            var item = new ToolStripMenuItem(text, null, (_, _) => SetPanel(Target(), p => p.Mode = mode));
            modeItems.Add((item, mode));
            menu.Items.Add(item);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Lock (clicks go through)", null, (_, _) => SetPanel(Target(), p => p.Locked = true)));
        menu.Items.Add(new ToolStripMenuItem("Reset position", null, (_, _) => SetPanel(Target(), p => p.Position = null)));
        menu.Items.Add(new ToolStripMenuItem("Hide panel", null, (_, _) => SetPanel(Target(), p => p.Enabled = false)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Open dashboard", null, (_, _) => ShowDashboard()));
        menu.Opening += (_, _) =>
        {
            var mode = (_panelMenuTarget?.Layout ?? _settings.Panels.FirstOrDefault())?.Mode;
            foreach (var (item, m) in modeItems) item.Checked = m == mode;
        };
        foreach (ToolStripItem item in menu.Items) ApplyDark(item);
        return menu;
    }

    // ---- Panel editor -------------------------------------------------------------------------

    readonly Dictionary<string, PanelEditorForm> _editors = new();

    public void EditPanel(string id)
    {
        if (_editors.TryGetValue(id, out var open) && !open.IsDisposed)
        {
            if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
            open.Activate();
            return;
        }
        if (_settings.Panels.FirstOrDefault(p => p.Id == id) is not { } layout) return;
        var editor = new PanelEditorForm(_settings, layout, () => _hw.Latest, _hw.GetHistory, saved =>
        {
            int i = _settings.Panels.FindIndex(p => p.Id == saved.Id);
            if (i < 0) return; // removed in Settings while the editor was open
            // Keep where and how it shows: those may have changed (dragged, menu) since the editor opened.
            var live = _settings.Panels[i];
            live.ApplyPreset(saved);
            live.Preset = saved.Preset;
            _settings.Save();
            SettingsChanged();
            _settingsForm?.PanelChanged();
        });
        _editors[id] = editor;
        editor.FormClosed += (_, _) =>
        {
            _editors.Remove(id);
            Native.TrimWorkingSet();
        };
        editor.Show();
        editor.Activate();
    }

    /// <summary>"Add to the desktop panel" from a sensor in the dashboard: a tile on the first panel, which is shown.</summary>
    void AddSensorToPanel(SensorKey key)
    {
        SetPanel(null, panel =>
        {
            var tile = new PanelTile
            {
                Kind = PanelTileKind.Value, Sensor = key, Visuals = PanelVisual.Label | PanelVisual.Number | PanelVisual.Bar,
                Width = panel.CellWidth, Height = panel.CellHeight,
            };
            PanelGrid.Add(panel, tile);
            panel.Enabled = true;
            panel.Preset = null;
        });
    }

    static void ApplyDark(ToolStripItem item)
    {
        item.ForeColor = Theme.Text;
        if (item.Owner != null) item.Owner.BackColor = Theme.Surface;
        if (item is ToolStripMenuItem mi)
        {
            mi.DropDown.BackColor = Theme.Surface;
            if (mi.DropDown is ToolStripDropDownMenu dd)
            {
                dd.ShowImageMargin = false;
                dd.ShowCheckMargin = true;
                dd.Renderer = new DarkMenuRenderer();
            }
            foreach (ToolStripItem child in mi.DropDownItems) ApplyDark(child);
        }
    }

    void RefreshAutostartItem()
    {
        if (!_isAdmin) return;
        Task.Run(() =>
        {
            bool on = Autostart.IsEnabled();
            BeginInvokeSafe(() => _autostartItem.Checked = on);
        });
    }

    void ToggleAutostart() => Task.Run(() =>
    {
        bool ok = Autostart.IsEnabled() ? Autostart.Disable() : Autostart.Enable();
        BeginInvokeSafe(() =>
        {
            RefreshAutostartItem();
            if (!ok) MessageBox.Show("Couldn't update the startup task.", "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        });
    });

    void RestartElevated()
    {
        try
        {
            Program.ReleaseSingleInstance();
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, Startup.OpenArg) { UseShellExecute = true, Verb = "runas" });
            Exit();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Program.AcquireSingleInstance(); // user declined UAC; keep running as we are
        }
    }

    void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        Program.KillIfStillRunning(TimeSpan.FromSeconds(15));
        _placementTimer.Stop();
        Theme.Changed -= OnThemeChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _hotkeys.Dispose();
        _awayWatcher?.Dispose();
        foreach (var icon in _icons.Values)
        {
            icon.Visible = false;
            icon.Dispose();
        }
        foreach (var h in _hIcons.Values) TrayIconRenderer.Destroy(h.Handle);
        _icons.Clear();
        _hIcons.Clear();
        if (_logo != null)
        {
            _logo.Visible = false;
            _logo.Dispose();
            TrayIconRenderer.Destroy(_logoHandle);
        }
        _settingsForm?.Close();
        foreach (var editor in _editors.Values.ToList()) editor.Close();
        foreach (var extra in _extraWidgets.Values)
        {
            extra.AllowClose = true;
            extra.Close();
            extra.Dispose();
        }
        _extraWidgets.Clear();
        foreach (var panel in _panels)
        {
            panel.AllowClose = true;
            panel.Close();
            panel.Dispose();
        }
        _panels.Clear();
        _widget.AllowClose = true;
        _dash.AllowClose = true;
        if (!_widget.IsDisposed) _widget.Close();
        _widget.Dispose();
        _hw.Dispose();
        _recorder?.Dispose();
        _latency?.Dispose();
        if (!_dash.IsDisposed) _dash.Close();
        _dash.Dispose();
        ExitThread();
    }
}

sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new ThemeColors()) => RoundedEdges = false;

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Text : Theme.TextFaint;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Theme.TextDim;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        using var pen = new Pen(Theme.Cpu, Math.Max(1.5f, r.Height / 8f));
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.55f),
            new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.75f),
            new PointF(r.Left + r.Width * 0.8f, r.Top + r.Height * 0.28f),
        });
    }

    sealed class ThemeColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.SurfaceHover;
        public override Color MenuItemSelected => Theme.SurfaceHover;
        public override Color MenuItemSelectedGradientBegin => Theme.SurfaceHover;
        public override Color MenuItemSelectedGradientEnd => Theme.SurfaceHover;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Border;
        public override Color CheckBackground => Theme.Surface;
        public override Color CheckSelectedBackground => Theme.SurfaceHover;
        public override Color CheckPressedBackground => Theme.SurfaceHover;
        public override Color ButtonSelectedBorder => Theme.SurfaceHover;
    }
}
