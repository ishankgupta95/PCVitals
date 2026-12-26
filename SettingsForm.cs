using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PCVitals;

/// <summary>What the settings window needs from the running app.</summary>
interface ISettingsHost
{
    AppSettings Settings { get; }
    bool IsAdmin { get; }
    Snapshot? Latest { get; }
    string? WidgetFitNote { get; }
    bool GpuPowerEstimated { get; }
    IReadOnlyDictionary<string, float> PowerRatios { get; }
    /// <summary>Settings were changed: save, apply, redraw.</summary>
    void SettingsChanged();
    void RecalibrateGpuPower();
    /// <summary>Writes the one-minute history as CSV; returns the number of rows.</summary>
    int ExportHistory(string path);
    /// <summary>Saved history, when it is switched on.</summary>
    HistoryArchive? Archive { get; }
    long HistorySizeBytes { get; }
    Task DeleteHistoryAsync();
    AlertLog AlertLog { get; }
    /// <summary>When a rule last went off since PC Vitals started.</summary>
    DateTime? LastFired(string ruleId);
    /// <summary>Carries out a rule's actions now, as if it had gone off.</summary>
    void TestAlert(AlertRule rule);
    /// <summary>Rebuilds the settings window (after a reset or theme change) on the given page.</summary>
    void ReopenSettings(string page);
    /// <summary>Opens the layout editor for a panel (by <see cref="PanelLayout.Id"/>).</summary>
    void EditPanel(string id);
}

/// <summary>
/// Settings window: sidebar navigation, a page of cards per
/// topic, toggle switches, and live previews. Every change applies immediately.
/// </summary>
sealed class SettingsForm : TitleBarForm
{
    readonly ISettingsHost _host;
    readonly AppSettings _s;
    readonly NavList _nav = new();
    readonly TitleStrip? _bar;
    protected override ITitleBar? Bar => _bar;
    readonly Panel _content = new() { Dock = DockStyle.Fill };
    readonly Dictionary<string, FlowLayoutPanel> _pages = new();
    readonly List<Control> _live = new();
    Label? _usage;
    FlowLayoutPanel? _itemsHost;
    CardDragger? _itemDragger;

    public string CurrentPage => _nav.Selected;

    public SettingsForm(ISettingsHost host, string? page = null)
    {
        _host = host;
        _s = host.Settings;

        // WinForms applies DPI auto-scaling when layout resumes, so build inside Suspend/Resume
        // (the pattern designer-generated code uses); otherwise the window stays at 96 DPI size.
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "PC Vitals settings";
        Font = DashText.Points(BodyPoints);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(960, 720);
        MinimumSize = new Size(800, 520);
        MaximizeBox = true;
        MinimizeBox = true;
        Icon = TrayIconRenderer.AppIcon; // otherwise the taskbar shows the generic window icon

        _nav.Dock = DockStyle.Left;
        _nav.Width = 240;
        _content.BackColor = Theme.Bg;
        Controls.Add(_content);
        Controls.Add(_nav);
        _bar = new TitleStrip("PC Vitals settings", _nav);
        _bar.Pressed += Press;
        Controls.Add(_bar); // last, so it is placed first: across the whole top

        AddPage("taskbar", "Taskbar", "", BuildTaskbar);
        AddPage("panel", "Desktop panel", "", BuildPanel);
        AddPage("tray", "Tray icons", "", BuildTray);
        AddPage("graphics", "Graphics", "", BuildGraphics);
        AddPage("alerts", "Alerts", "", BuildAlerts);
        AddPage("appearance", "Appearance", "", BuildAppearance);
        AddPage("general", "General", "", BuildGeneral);
        AddPage("about", "About", "", BuildAbout);

        _results = NewPage("Search results");
        _results.Resize += (_, _) => Stretch(_results);
        _content.Controls.Add(_results);
        _nav.Search.TextChanged += (_, _) => RunSearch();
        _nav.Search.FieldKeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _hits.Count > 0)
            {
                e.SuppressKeyPress = true;
                GoTo(_hits[0]);
            }
            else if (e.KeyCode == Keys.Escape && _nav.Search.Value.Length > 0)
            {
                e.SuppressKeyPress = true;
                _nav.Search.Value = "";
            }
        };

        _nav.SelectionChanged += ShowPageInternal;
        _nav.Select(page != null && _pages.ContainsKey(page) ? page : "taskbar");
        ResumeLayout(false);
        PerformLayout();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData is (Keys.Control | Keys.F) or (Keys.Control | Keys.E))
        {
            _nav.Search.FocusText();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---- Search -----------------------------------------------------------------------------

    readonly FlowLayoutPanel _results;
    readonly List<SearchHit> _hits = new();
    string _beforeSearch = "taskbar";

    /// <summary>A setting found by search: its card, and where it lives.</summary>
    internal sealed record SearchHit(string Page, string PageTitle, string Section, Card Card, int Score);

    /// <summary>Words people search for that the settings call something else.</summary>
    static readonly Dictionary<string, string[]> Synonyms = new()
    {
        ["color"] = new[] { "colour" }, ["colors"] = new[] { "colour" }, ["gray"] = new[] { "grey" },
        ["animation"] = new[] { "motion", "moving", "glide", "fps", "frame rate" }, ["animate"] = new[] { "motion", "moving" },
        ["animations"] = new[] { "motion", "moving", "glide" }, ["fps"] = new[] { "frame rate" }, ["framerate"] = new[] { "frame rate" },
        ["speed"] = new[] { "refresh", "frame rate", "interval" }, ["refresh"] = new[] { "interval", "every" },
        ["startup"] = new[] { "start with windows" }, ["boot"] = new[] { "start with windows" }, ["autostart"] = new[] { "start with windows" },
        ["dark"] = new[] { "theme" }, ["light"] = new[] { "theme" }, ["theme"] = new[] { "appearance" },
        ["temp"] = new[] { "temperature" }, ["celsius"] = new[] { "temperature unit", "°c" }, ["fahrenheit"] = new[] { "temperature unit", "°f" },
        ["notification"] = new[] { "alert" }, ["notify"] = new[] { "alert" }, ["warning"] = new[] { "alert" },
        ["hotkey"] = new[] { "shortcut" }, ["key"] = new[] { "shortcut" },
        ["gpu"] = new[] { "graphics" }, ["monitor"] = new[] { "display" }, ["screen"] = new[] { "display" },
        ["transparent"] = new[] { "see-through", "opacity" }, ["transparency"] = new[] { "see-through", "opacity" }, ["opacity"] = new[] { "see-through" },
        ["widget"] = new[] { "taskbar", "panel" }, ["overlay"] = new[] { "panel", "on top" }, ["case"] = new[] { "fill the display", "panel" },
        ["image"] = new[] { "picture" }, ["images"] = new[] { "picture" }, ["photo"] = new[] { "picture" }, ["wallpaper"] = new[] { "picture", "background" },
        ["glass"] = new[] { "see-through" }, ["blur"] = new[] { "see-through" }, ["card"] = new[] { "tile" },
                ["font"] = new[] { "text" }, ["size"] = new[] { "small", "large" }, ["glow"] = new[] { "glow" }, ["gradient"] = new[] { "gradient", "shaded" },
    };

    void RunSearch()
    {
        if (_clearingSearch) return;
        var query = _nav.Search.Value.Trim();
        if (query.Length == 0)
        {
            // Back to the page that was open before searching.
            _results.Visible = false;
            _nav.Select(_beforeSearch);
            ShowPageInternal(_beforeSearch);
            return;
        }
        if (_nav.Selected.Length > 0) _beforeSearch = _nav.Selected;
        _hits.Clear();
        _hits.AddRange(Search(query));

        _results.SuspendLayout();
        while (_results.Controls.Count > 1)
        {
            var old = _results.Controls[^1];
            _results.Controls.Remove(old);
            old.Dispose();
        }
        _results.Controls.Add(Hint(_hits.Count == 0
            ? $"No settings match “{query}”. Try other words, such as colour, startup, alerts or graphs."
            : $"{_hits.Count} setting{(_hits.Count == 1 ? "" : "s")} match “{query}”. Press Enter to go to the first."));
        foreach (var hit in _hits.Take(40))
        {
            var where = hit.Section.Length > 0 ? $"{hit.PageTitle} › {hit.Section}" : hit.PageTitle;
            var desc = hit.Card.Description is { } d ? $"{where}  ·  {d}" : where;
            var go = new PillButton("Show", () => GoTo(hit)) { AccessibleName = $"Show {hit.Card.Title} in {hit.PageTitle}" };
            _results.Controls.Add(new Card(hit.Card.Title, desc, go, ""));
        }
        _results.ResumeLayout();
        FitText(_results);

        foreach (var p in _pages.Values) p.Visible = false;
        _nav.ClearSelection();
        _results.Visible = true;
        _results.AutoScrollPosition = Point.Empty;
        Stretch(_results);
    }

    /// <summary>Every setting card whose words (title, description, section, page and choices) contain all the query's words.</summary>
    internal IEnumerable<SearchHit> Search(string query)
    {
        var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<SearchHit>();
        foreach (var (key, page) in _pages)
        {
            var pageTitle = _nav.TitleOf(key);
            string section = "";
            Collect(page.Controls, key, pageTitle, ref section, words, hits);
        }
        // Title matches first, then by page order.
        return hits.OrderByDescending(h => h.Score);
    }

    static void Collect(Control.ControlCollection controls, string key, string pageTitle, ref string section, string[] words, List<SearchHit> hits)
    {
        foreach (Control c in controls)
        {
            switch (c)
            {
                case Label { Name: SectionName } label:
                    section = label.Text; // a Section() heading
                    break;
                case Card card:
                {
                    var title = card.Title.ToLowerInvariant();
                    var all = string.Join(' ', new[] { title, card.Description ?? "", section, pageTitle }.Concat(Choices(card))).ToLowerInvariant();
                    if (!words.All(w => Matches(all, w))) break;
                    var heading = section.ToLowerInvariant();
                    int score = words.Count(w => Matches(title, w)) * 10 + (words.Any(w => Matches(heading, w)) ? 2 : 0);
                    hits.Add(new SearchHit(key, pageTitle, section, card, score));
                    break;
                }
                case FlowLayoutPanel list when c is not AccessoryRow:
                    Collect(list.Controls, key, pageTitle, ref section, words, hits); // cards inside lists (taskbar items)
                    break;
            }
        }
    }

    /// <summary>The text of a card's dropdown choices and buttons, so "60 fps" or "Radial" find their setting.</summary>
    static IEnumerable<string> Choices(Control c)
    {
        foreach (Control child in c.Controls)
        {
            if (child is Dropdown d) foreach (var item in d.Items) yield return item;
            else if (child is PillButton b) yield return b.Text;
            foreach (var s in Choices(child)) yield return s;
        }
    }

    static bool Matches(string text, string word)
    {
        if (text.Contains(word)) return true;
        if (Synonyms.TryGetValue(word, out var alt) && alt.Any(text.Contains)) return true;
        // "alerts" finds "alert", "gradients" finds "gradient".
        return word.Length > 3 && word.EndsWith('s') && text.Contains(word[..^1]);
    }

    void GoTo(SearchHit hit)
    {
        _beforeSearch = hit.Page;
        _nav.Search.Value = ""; // shows that page again (RunSearch)
        _nav.Select(hit.Page);
        ShowPageInternal(hit.Page);
        if (hit.Card.IsDisposed) return;
        // Bring it near the top of the page (with its section heading still in view), not just onto the bottom edge.
        var page = _pages[hit.Page];
        page.PerformLayout();
        int top = page.PointToClient(hit.Card.Parent!.PointToScreen(hit.Card.Location)).Y - page.AutoScrollPosition.Y;
        page.AutoScrollPosition = new Point(0, Math.Max(0, top - Ui.S(page, 90)));
        hit.Card.Flash();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        foreach (var p in _pages.Values) ApplyScrollbarTheme(p);
        ApplyScrollbarTheme(_results);
    }

    /// <summary>
    /// Switches the open window to the current palette in place. Owner-drawn controls read the
    /// theme when they paint; the few standard controls and the title bar are recoloured here.
    /// </summary>
    public void ApplyTheme()
    {
        SuspendLayout();
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Recolor(this);
        ResumeLayout(false);
        if (IsHandleCreated)
        {
            Native.ApplyRoundedDarkFrame(Handle);
            Native.RefreshFrame(Handle);
            foreach (var p in _pages.Values) ApplyScrollbarTheme(p);
            ApplyScrollbarTheme(_results);
        }
        Invalidate(invalidateChildren: true);
    }

    static void Recolor(Control parent)
    {
        foreach (Control c in parent.Controls)
        {
            switch (c)
            {
                case NavList:
                    c.BackColor = Theme.Rail;
                    break;
                case Card or AccessoryRow:
                    c.BackColor = Theme.Surface;
                    break;
                case TextBox box:
                    box.BackColor = Theme.SurfaceHover;
                    box.ForeColor = Theme.Text;
                    break;
                case Label label:
                    label.ForeColor = label.Tag as string == "dim" ? Theme.TextDim : Theme.Text;
                    break;
                case Panel: // pages, the item list, the theme swatch row
                    c.BackColor = Theme.Bg;
                    break;
            }
            Recolor(c);
        }
    }

    /// <summary>Refreshes previews and live values with a new sensor reading.</summary>
    public void SetSnapshot(Snapshot snap)
    {
        foreach (var c in _live) if (c.Visible) c.Invalidate();
        if (_usage is { Visible: true }) _usage.Text = SelfUsage();
    }

    // ---- Text size --------------------------------------------------------------------------
    // Standard labels and fields take the window's font; the drawn controls size themselves (ITextSized).

    const float BodyPoints = 9.75f, SectionPoints = 10.5f, TitlePoints = 20f;
    const string SectionName = "section", TitleName = "title";
    (int Percent, string? Font) _textStyle = (DashText.ScalePercent, DashText.Font);

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitText(this);
        Stretch(_pages[CurrentPage]);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        BeginInvoke(() => FitText(this));
    }

    /// <summary>Sizes the drawn controls in <paramref name="parent"/> for the text size (also after adding some).</summary>
    void FitText(Control parent)
    {
        if (!IsHandleCreated) return; // not at its final scale yet: OnLoad does it
        foreach (Control c in parent.Controls)
        {
            FitText(c); // first what is inside: a card's height depends on it
            (c as ITextSized)?.FitText();
        }
    }

    /// <summary>The text size or font was changed: applies it here too, keeping the setting where it is on screen.</summary>
    void ApplyTextStyle()
    {
        if (IsDisposed || _textStyle == (DashText.ScalePercent, DashText.Font)) return;
        _textStyle = (DashText.ScalePercent, DashText.Font);
        var anchor = ActiveControl is { } active && _content.Contains(active) ? active : null;
        int before = anchor?.PointToScreen(Point.Empty).Y ?? 0;
        SuspendLayout();
        Font = DashText.Points(BodyPoints);
        void Headings(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is Label { Name: SectionName }) c.Font = DashText.Points(SectionPoints, strong: true);
                else if (c is Label { Name: TitleName }) c.Font = DashText.Points(TitlePoints, strong: true);
                Headings(c);
            }
        }
        Headings(this);
        FitText(this);
        ResumeLayout(true);
        if (_pages.TryGetValue(CurrentPage, out var page))
        {
            Stretch(page);
            page.PerformLayout();
            if (anchor != null)
                page.AutoScrollPosition = new Point(0, Math.Max(0, -page.AutoScrollPosition.Y + anchor.PointToScreen(Point.Empty).Y - before));
        }
        Invalidate(invalidateChildren: true);
    }

    // ---- Page plumbing ----------------------------------------------------------------------

    void AddPage(string key, string title, string glyph, Action<FlowLayoutPanel> build)
    {
        _nav.Add(key, title, glyph);
        var page = NewPage(title);
        build(page);
        page.Resize += (_, _) => Stretch(page);
        _pages[key] = page;
        _content.Controls.Add(page);
    }

    static SettingsPage NewPage(string title)
    {
        var page = new SettingsPage
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(36, 26, 36, 36),
            BackColor = Theme.Bg,
            Visible = false,
        };
        page.Controls.Add(new Label
        {
            Text = title,
            AutoSize = true,
            Name = TitleName,
            Font = DashText.Points(TitlePoints, strong: true),
            ForeColor = Theme.Text,
            Margin = new Padding(0, 0, 0, 18),
        });
        return page;
    }

    /// <summary>
    /// For the layout check in --preview: shows each page scrolled to its end and reports whether its
    /// last control is fully in view.
    /// </summary>
    internal string ScrollReport()
    {
        var lines = new List<string>();
        foreach (var key in _pages.Keys.ToList())
        {
            _nav.Select(key);
            var page = _pages[key];
            page.PerformLayout();
            Application.DoEvents();
            page.AutoScrollPosition = new Point(0, int.MaxValue);
            Application.DoEvents();
            var last = page.Controls.Cast<Control>().Where(c => c.Visible).MaxBy(c => c.Bottom);
            int gap = page.ClientSize.Height - (last?.Bottom ?? 0);
            lines.Add($"{key}: last control ends {(gap >= 0 ? $"{gap}px above" : $"{-gap}px BELOW")} the bottom of the view");
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal void ShowAtEnd(string key)
    {
        _nav.Select(key);
        _pages[key].AutoScrollPosition = new Point(0, int.MaxValue);
    }

    void ShowPageInternal(string key)
    {
        if (!_pages.ContainsKey(key)) return;
        // Picking a page in the sidebar ends a search.
        _results.Visible = false;
        if (_nav.Search.Value.Length > 0)
        {
            _clearingSearch = true;
            _nav.Search.Value = "";
            _clearingSearch = false;
        }
        foreach (var (k, p) in _pages) p.Visible = k == key;
        Stretch(_pages[key]);
    }

    bool _clearingSearch;

    /// <summary>FlowLayoutPanel doesn't stretch children; size full-width cards to the page.</summary>
    static void Stretch(FlowLayoutPanel page)
    {
        int width = page.ClientSize.Width - page.Padding.Horizontal - 2;
        page.SuspendLayout();
        foreach (Control c in page.Controls)
            if (c.Tag as string == "stretch" && c.Width != width) c.Width = Math.Max(300, width);
            else if (c is FlowLayoutPanel { Tag: "stretch-list" } list)
            {
                list.Width = Math.Max(300, width);
                foreach (Control child in list.Controls) child.Width = list.Width;
            }
        page.ResumeLayout();
    }

    static void ApplyScrollbarTheme(Control c)
    {
        try { SetWindowTheme(c.Handle, Theme.IsLight ? "Explorer" : "DarkMode_Explorer", null); }
        catch { }
    }

    void Changed()
    {
        _s.Save();
        _host.SettingsChanged();
        foreach (var c in _live) c.Invalidate();
        // After this click: the control that was used is one of those that change size.
        if (IsHandleCreated && _textStyle != (DashText.ScalePercent, DashText.Font)) BeginInvoke(ApplyTextStyle);
    }

    // ---- Factories --------------------------------------------------------------------------

    static Label Section(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Name = SectionName,
        Font = DashText.Points(SectionPoints, strong: true),
        ForeColor = Theme.Text,
        Margin = new Padding(0, 18, 0, 8),
    };

    static Label Hint(string text, int width = 640) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(width, 0),
        ForeColor = Theme.TextDim,
        Tag = "dim",
        Margin = new Padding(0, 0, 0, 10),
    };

    ToggleSwitch Toggle(bool value, Action<bool> onChange)
    {
        var t = new ToggleSwitch { Checked = value };
        t.CheckedChanged += (_, _) =>
        {
            onChange(t.Checked);
            Changed();
        };
        return t;
    }

    Dropdown Combo(string[] items, int selected, int width, Action<int> onChange)
    {
        var c = new Dropdown(items, selected, width);
        c.SelectedIndexChanged += (_, _) =>
        {
            onChange(c.SelectedIndex);
            Changed();
        };
        return c;
    }

    // ---- Taskbar ----------------------------------------------------------------------------

    void BuildTaskbar(FlowLayoutPanel p)
    {
        var preview = new LivePreview(c =>
        {
            if (_host.Latest is not { } snap) return (null, null);
            var views = _s.WidgetItems.Where(i => i.Enabled).Select(i => Vitals.ForItem(i, snap, _s))
                .Where(v => v != null).Select(v => v!).ToList();
            if (views.Count == 0) return (null, "No items are turned on.");
            float scale = c.DeviceDpi / 96f * _s.WidgetScale / 100f;
            int height = (int)Math.Round(48 * c.DeviceDpi / 96f);
            var bmp = TaskbarWidget.RenderStrip(views, height, scale, Theme.TaskbarIsLight(), _s.WidgetGraphs, -1, out _);
            return (bmp, _s.WidgetEnabled ? _host.WidgetFitNote : "The taskbar strip is turned off.");
        }, 120);
        _live.Add(preview);
        p.Controls.Add(preview);

        p.Controls.Add(new Card("Show stats on the taskbar", "Labelled readouts next to the clock. Hover for details, click for the dashboard, drag to move.",
                                Toggle(_s.WidgetEnabled, v => _s.WidgetEnabled = v), ""));

        p.Controls.Add(Section("Items"));
        p.Controls.Add(Hint("Turn items on or off, rename their labels (leave empty for none), and drag them (or use the arrows) to reorder. Items at the end are the first to be hidden if the taskbar runs out of room."));
        _itemsHost = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            BackColor = Theme.Bg,
            Margin = new Padding(0, 0, 0, 4),
            Tag = "stretch-list",
        };
        p.Controls.Add(_itemsHost);
        _itemDragger = new CardDragger(_itemsHost, ItemDropped);
        BuildItemRows();
        var addSensor = new PillButton("Add sensor…", AddSensor) { Margin = new Padding(0, 4, 0, 8), AccessibleName = "Add a sensor to the taskbar" };
        p.Controls.Add(addSensor);
        p.Controls.Add(Hint("Any reading from the dashboard can go on the taskbar too: pick one here, or right-click a sensor in the dashboard."));

        p.Controls.Add(Section("Layout"));
        var sizes = new[] { 85, 100, 115 };
        p.Controls.Add(new Card("Size", "Text and graph size on the taskbar. The strip still shrinks automatically if it would cover the app icons.",
                                Combo(new[] { "Small", "Medium", "Large" }, Math.Max(0, Array.IndexOf(sizes, _s.WidgetScale)), 160,
                                      i => _s.WidgetScale = sizes[i]), ""));
        p.Controls.Add(new Card("Mini history graphs", "A small bar graph of the last minute next to each item.",
                                Toggle(_s.WidgetGraphs, v => _s.WidgetGraphs = v), ""));
        var position = Combo(new[] { "Next to the system tray", "Left side of the taskbar" }, (int)_s.WidgetPosition, 220, i =>
        {
            _s.WidgetPosition = (WidgetPosition)i;
            _s.WidgetOffset = 0;
        });
        var reset = new PillButton("Reset", () =>
        {
            _s.WidgetOffset = 0;
            Changed();
        });
        p.Controls.Add(new Card("Position", "Where the strip sits. You can also drag it sideways on the taskbar.",
                                new AccessoryRow(position, reset), ""));
        p.Controls.Add(new Card("Show on all displays", "Also show the stats on the taskbar of every other monitor (needs \"Show my taskbar on all displays\" in Windows settings).",
                                Toggle(_s.ShowOnAllDisplays, v => _s.ShowOnAllDisplays = v), ""));
        p.Controls.Add(new Card("Keep visible when the taskbar auto-hides", "Shows the stats as a small floating bar at the bottom of the screen while an auto-hiding taskbar is tucked away.",
                                Toggle(_s.FloatWhenTaskbarHidden, v => _s.FloatWhenTaskbarHidden = v), ""));
    }

    // ---- Desktop panel ----------------------------------------------------------------------

    FlowLayoutPanel? _panelPage;

    // Which of the panels this page shows (there can be several).
    int _panelIndex;

    /// <summary>The panel being edited, created from the Compact preset the first time something is changed.</summary>
    PanelLayout EditedPanel
    {
        get
        {
            PanelPresets.EnsurePanel(_s, _host.Latest);
            _panelIndex = Math.Clamp(_panelIndex, 0, _s.Panels.Count - 1);
            return _s.Panels[_panelIndex];
        }
    }

    /// <summary>The panel's settings to show, without creating one just by looking.</summary>
    PanelLayout PanelOrDefault => _s.Panels.Count > 0 ? _s.Panels[Math.Clamp(_panelIndex, 0, _s.Panels.Count - 1)] : PanelPresets.Build("compact", _host.Latest);

    /// <summary>Shows a panel's settings on this page (after the editor or the tray changed which exist).</summary>
    public void ShowPanel(string id)
    {
        int i = _s.Panels.FindIndex(p => p.Id == id);
        if (i >= 0) _panelIndex = i;
        PanelChanged();
    }

    /// <summary>The panel was changed from its menu or the tray: show the new values.</summary>
    public void PanelChanged()
    {
        if (_panelPage is not { IsDisposed: false } page) return;
        BeginInvoke(() =>
        {
            page.SuspendLayout();
            while (page.Controls.Count > 1)
            {
                var c = page.Controls[^1];
                page.Controls.Remove(c);
                c.Dispose();
            }
            _live.RemoveAll(c => c.IsDisposed);
            BuildPanelBody(page);
            page.ResumeLayout();
            FitText(page);
            Stretch(page);
        });
    }

    void AddPanel()
    {
        PanelPresets.EnsurePanel(_s, _host.Latest);
        var panel = PanelPresets.Build("compact", _host.Latest);
        panel.Enabled = true;
        panel.Name = $"Panel {_s.Panels.Count + 1}";
        // Down and to the left of the first, rather than on top of it.
        panel.Position = new Point(40 + 40 * _s.Panels.Count, 80 + 40 * _s.Panels.Count);
        _s.Panels.Add(panel);
        _panelIndex = _s.Panels.Count - 1;
        Changed();
        PanelChanged();
    }

    void RemovePanel()
    {
        if (_s.Panels.Count == 0) return;
        var panel = EditedPanel;
        if (MessageBox.Show(this, $"Remove the panel \"{panel.Name}\"? Its layout is deleted (export it first to keep a copy).", "PC Vitals",
                            MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _s.Panels.Remove(panel);
        _panelIndex = Math.Max(0, _panelIndex - 1);
        Changed();
        PanelChanged();
    }

    void ImportPanel()
    {
        using var dialog = new OpenFileDialog { Filter = PanelExchange.FileFilter, Title = "Import a panel layout" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var layout = PanelExchange.Import(dialog.FileName);
            if (_s.Panels.Count > 0 && MessageBox.Show(this, $"Add \"{layout.Name}\" as a new panel? Choose No to replace the layout of \"{EditedPanel.Name}\".",
                                                        "PC Vitals", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.No)
                EditedPanel.ApplyPreset(layout);
            else
            {
                _s.Panels.Add(layout);
                _panelIndex = _s.Panels.Count - 1;
            }
            Changed();
            PanelChanged();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't import the layout", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void BuildPanel(FlowLayoutPanel p)
    {
        _panelPage = p;
        BuildPanelBody(p);
    }

    /// <summary>Scenes: while the PC is busy, this panel shows another panel's layout (see <see cref="SceneSwitcher"/>).</summary>
    void AddSceneSettings(FlowLayoutPanel p, PanelLayout current)
    {
        if (_s.Panels.Count == 0) return;
        p.Controls.Add(Section("Scenes"));
        var others = _s.Panels.Where(x => x != current).ToList();
        var choices = new[] { "Off" }.Concat(others.Select(x => x.Name)).ToArray();
        int chosen = Math.Max(0, others.FindIndex(x => x.Id == current.SceneId) + 1);
        p.Controls.Add(new Card("Switch layout when busy", "Make a second panel with the layout you want, then pick it here. This panel keeps its own place on screen, and shows that layout while the PC is busy.",
                                Combo(choices, chosen, 220, i => EditedPanel.SceneId = i == 0 ? null : others[i - 1].Id), ""));
        if (others.Count == 0)
            p.Controls.Add(Hint("There is no other panel yet: use Add panel at the top of this page."));
        var triggers = new[] { SceneTrigger.GpuUsage, SceneTrigger.CpuUsage, SceneTrigger.Fullscreen };
        p.Controls.Add(new Card("When", "Switches after it has held for 5 seconds, and back once it has been calm for 15.",
                                Combo(new[] { "GPU usage above", "CPU usage above", "Fullscreen game or video" }, Math.Max(0, Array.IndexOf(triggers, current.SceneTrigger)), 220,
                                      i => EditedPanel.SceneTrigger = triggers[i]), ""));
        var thresholds = new[] { 50, 60, 70, 80 };
        p.Controls.Add(new Card("Threshold", "For GPU and CPU usage. A fullscreen game or video is one that covers the main display.",
                                Combo(thresholds.Select(t => t + "%").ToArray(), Math.Max(0, Array.IndexOf(thresholds, current.SceneThreshold)), 100,
                                      i => EditedPanel.SceneThreshold = thresholds[i]), ""));
    }

    void BuildPanelBody(FlowLayoutPanel p)
    {
        var current = PanelOrDefault;
        if (_s.Panels.Count > 0)
        {
            var panelNames = _s.Panels.Select((x, i) => $"{i + 1}. {x.Name}{(x.Enabled ? "" : " (hidden)")}").ToArray();
            var choose = new Dropdown(panelNames, Math.Clamp(_panelIndex, 0, panelNames.Length - 1), 190);
            choose.SelectedIndexChanged += (_, _) =>
            {
                _panelIndex = choose.SelectedIndex;
                PanelChanged();
            };
            var add = new PillButton("Add panel", AddPanel) { AccessibleName = "Add another desktop panel" };
            var remove = new PillButton("Remove", RemovePanel) { AccessibleName = "Remove this desktop panel" };
            p.Controls.Add(new Card("Panel", "Each panel has its own layout and place on screen.", new AccessoryRow(choose, add, remove), ""));
        }
        var preview = new LivePreview(c =>
        {
            var layout = PanelOrDefault;
            float scale = c.DeviceDpi / 96f * Math.Clamp(layout.Scale, 50, 300) / 100f;
            var size = PanelGrid.PanelSize(layout, scale);
            // On a wallpaper-like backdrop, so a see-through panel looks as it will on the desktop.
            int pad = (int)(16 * c.DeviceDpi / 96f);
            var bmp = new Bitmap(size.Width + pad * 2, size.Height + pad * 2);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                PanelBackdrop.Paint(g, new Rectangle(0, 0, bmp.Width - 1, bmp.Height - 1), pad / 2);
                using var panel = PanelRenderer.Render(layout, _host.Latest, scale, _s);
                g.DrawImageUnscaled(panel, pad, pad);
            }
            return (bmp, layout.Enabled && _s.Panels.Count > 0 ? null : "The desktop panel is turned off.");
        }, 200);
        _live.Add(preview);
        p.Controls.Add(preview);

        p.Controls.Add(new Card("Show the desktop panel", "A floating panel of readings to leave on screen. Drag it to move it; right-click it for options; click a reading to open its page in the dashboard.",
                                Toggle(current.Enabled && _s.Panels.Count > 0, v => EditedPanel.Enabled = v), ""));

        p.Controls.Add(Section("Layout"));
        p.Controls.Add(new Card("Edit the layout", "Choose any readings, drag tiles around and resize them, mix numbers, bars, gauges and graphs, add text, a clock or pictures. Layouts can be exported and imported.",
                                new AccessoryRow(new PillButton("Edit layout…", () =>
                                {
                                    var id = EditedPanel.Id;
                                    Changed(); // so the app has the panel before the editor opens it
                                    _host.EditPanel(id);
                                }) { Accent = true }, new PillButton("Import…", ImportPanel) { AccessibleName = "Import a panel layout from a file" }), ""));
        p.Controls.Add(Hint("Or start from a ready-made layout (replaces this panel's tiles). Readings for devices this PC doesn't have are left out."));
        var gallery = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Theme.Bg, Margin = new Padding(0, 4, 0, 4), MaximumSize = new Size(Ui.S(p, 680), 0) };
        var cards = new List<(PresetCard Card, string Id)>();
        foreach (var (id, name, description) in PanelPresets.All)
        {
            var card = new PresetCard(name, description, () => PanelPresets.Build(id, _host.Latest), () => _host.Latest, () =>
            {
                EditedPanel.ApplyPreset(PanelPresets.Build(id, _host.Latest));
                foreach (var (c, cid) in cards) { c.Selected = cid == id; c.Invalidate(); }
                Changed();
            }) { Selected = current.Preset == id };
            cards.Add((card, id));
            _live.Add(card);
            gallery.Controls.Add(card);
        }
        p.Controls.Add(gallery);

        AddSceneSettings(p, current);

        p.Controls.Add(Section("Window"));
        var modes = new[] { PanelMode.AlwaysOnTop, PanelMode.Normal, PanelMode.Desktop };
        p.Controls.Add(new Card("Placement", "On the desktop, the panel stays behind your windows and comes back into view when you show the desktop (Windows+D).",
                                Combo(new[] { "On top of windows", "Among windows", "On the desktop" }, Math.Max(0, Array.IndexOf(modes, current.Mode)), 200,
                                      i => EditedPanel.Mode = modes[i]), ""));
        p.Controls.Add(new Card("Lock", "Clicks go through the panel to the windows underneath, so it can't be moved by accident. Unlock it from the tray icon's menu.",
                                Toggle(current.Locked, v => EditedPanel.Locked = v), ""));
        p.Controls.Add(new Card("Hide during fullscreen games and videos", null,
                                Toggle(current.HideInFullscreen, v => EditedPanel.HideInFullscreen = v), ""));

        var screens = Screen.AllScreens;
        var names = screens.Select((s, i) => $"Display {i + 1} ({s.Bounds.Width} × {s.Bounds.Height}{(s.Primary ? ", main" : "")})").ToArray();
        int screenIndex = Math.Max(0, Array.FindIndex(screens, s => s.DeviceName == current.Monitor));
        if (current.Monitor == null) screenIndex = Math.Max(0, Array.FindIndex(screens, s => s.Primary));
        var display = Combo(names, screenIndex, 260, i =>
        {
            EditedPanel.Monitor = screens[i].DeviceName;
            EditedPanel.MonitorSize = screens[i].Bounds.Size;
            EditedPanel.Position = null;
        });
        var reset = new PillButton("Reset position", () =>
        {
            EditedPanel.Position = null;
            Changed();
        });
        p.Controls.Add(new Card("Display", "Which monitor the panel is on. You can also drag it to another one.", new AccessoryRow(display, reset), ""));
        p.Controls.Add(new Card("Fill the display", "Covers the whole monitor, sized to fit: for a small screen mounted in or on the case.",
                                Toggle(current.FillDisplay, v => EditedPanel.FillDisplay = v), ""));
        var sizes = new[] { 85, 100, 125, 150, 200 };
        p.Controls.Add(new Card("Size", null,
                                Combo(new[] { "Small", "Medium", "Large", "Extra large", "Huge" }, Math.Max(0, Array.IndexOf(sizes, current.Scale)), 160,
                                      i => EditedPanel.Scale = sizes[i]), ""));

        p.Controls.Add(Section("Background"));
        p.Controls.Add(Hint("Automatic colours follow the app theme (Appearance). Choosing a layout keeps what you set here only until you pick another layout."));
        var opacities = new[] { 100, 88, 75, 50, 25, 0 };
        var opacity = Combo(new[] { "Solid", "Slightly see-through", "See-through", "Half", "Faint", "None" },
                            Math.Max(0, Array.IndexOf(opacities, current.Style.BackgroundOpacity)), 190, i => EditedPanel.Style.BackgroundOpacity = opacities[i]);
        p.Controls.Add(new Card("Background", null, new AccessoryRow(opacity, ColorSetting(current.Style.Background, () => Theme.Bg, c => EditedPanel.Style.Background = c)), ""));
        var angles = new[] { 0, 45, 90, 135, 180, 225, 270, 315 };
        var gradient = Combo(new[] { "None", "Linear", "Radial" }, (int)current.Style.Gradient, 120, i => EditedPanel.Style.Gradient = (PanelGradient)i);
        p.Controls.Add(new Card("Background gradient", "Shades the background from its colour to this one.",
                                new AccessoryRow(gradient, ColorSetting(current.Style.GradientColor,
                                    () => PanelColor.GradientEnd(new PanelStyle(), PanelColor.Parse(current.Style.Background) ?? Theme.Bg),
                                    c => EditedPanel.Style.GradientColor = c)), ""));
        var directions = new[] { "Left to right", "Down to the right", "Top to bottom", "Down to the left", "Right to left", "Up to the left", "Bottom to top", "Up to the right" };
        p.Controls.Add(new Card("Gradient direction", "For linear gradients.",
                                Combo(directions, Math.Max(0, Array.IndexOf(angles, current.Style.GradientAngle)), 190, i => EditedPanel.Style.GradientAngle = angles[i]), ""));
        p.Controls.Add(new Card("Background picture", current.Style.BackgroundImage == null
                                    ? "A picture behind the readings (PNG, JPG, BMP or GIF). An animated GIF plays on the panel when drawing with the graphics card and Motion is not Off. The background colour tints it if it has see-through parts."
                                    : "Shown behind the readings. Fit decides how it covers the panel.",
                                PictureSetting(current), ""));
        // Solid cards hide whatever is behind them; see-through lets a gradient or picture show around the numbers.
        int tileMode = !current.Style.TileBackgrounds ? 2 : current.Style.TileOpacity < 100 ? 1 : 0;
        p.Controls.Add(new Card("Tile backgrounds", "A card behind each reading. See-through lets the background colour, gradient or picture show through.",
                                Combo(new[] { "Solid", "See-through", "Off" }, tileMode, 160, i =>
                                {
                                    EditedPanel.Style.TileBackgrounds = i != 2;
                                    EditedPanel.Style.TileOpacity = i == 1 ? SeeThroughTiles : 100;
                                }), ""));
        p.Controls.Add(TileBordersCard(current));

        p.Controls.Add(Section("Colours"));
        p.Controls.Add(new Card("Labels", null, ColorSetting(current.Style.LabelColor, () => Theme.TextDim, c => EditedPanel.Style.LabelColor = c), ""));
        p.Controls.Add(new Card("Numbers", "Temperatures still turn amber and red when hot.", ColorSetting(current.Style.ValueColor, () => Theme.Text, c => EditedPanel.Style.ValueColor = c), ""));
        p.Controls.Add(new Card("Bars, rings and graphs", "Automatic uses each device's colour (CPU blue, GPU green, memory purple…).",
                                ColorSetting(current.Style.AccentColor, () => Theme.Cpu, c => EditedPanel.Style.AccentColor = c), ""));
        p.Controls.Add(new PillButton("Reset colours", () =>
        {
            var style = EditedPanel.Style;
            style.Background = style.LabelColor = style.ValueColor = style.AccentColor = style.TileBackground = style.GradientColor = null;
            style.BackgroundOpacity = new PanelStyle().BackgroundOpacity;
            style.TileBackgrounds = true;
            style.TileOpacity = 100;
            style.Gradient = PanelGradient.None;
            Changed();
            PanelChanged();
        }) { Margin = new Padding(0, 8, 0, 8), AccessibleName = "Reset background and colours" });

        p.Controls.Add(Section("Motion and effects"));
        p.Controls.Add(Hint("Drawn by your graphics card. A still panel draws nothing between readings; animations only run while something moves."));
        p.Controls.Add(new Card("Draw with the graphics card", "Needed for animations, glow and moving backgrounds. Turn off to draw with the processor as before (no animations).",
                                Toggle(current.Accelerated, v => EditedPanel.Accelerated = v), ""));
        var motions = new[] { PanelMotion.Off, PanelMotion.Smooth, PanelMotion.Full };
        p.Controls.Add(new Card("Motion", "Smooth: numbers, bars and gauges glide to each new reading. Full: graphs also scroll continuously.",
                                Combo(new[] { "Off", "Smooth", "Full" }, Math.Max(0, Array.IndexOf(motions, current.Style.Motion)), 140,
                                      i => EditedPanel.Style.Motion = motions[i]), ""));
        var rates = new[] { 30, 60 };
        p.Controls.Add(new Card("Frame rate", "While something moves. 30 uses about half the processor time of 60.",
                                Combo(new[] { "30 fps", "60 fps" }, Math.Max(0, Array.IndexOf(rates, current.Style.FrameRate)), 140,
                                      i => EditedPanel.Style.FrameRate = rates[i]), ""));
        p.Controls.Add(new Card("Moving background", "The gradient slowly turns (linear) or drifts (radial). Keeps the panel drawing at its frame rate.",
                                Toggle(current.Style.AnimateBackground, v => EditedPanel.Style.AnimateBackground = v), ""));
        p.Controls.Add(new Card("Glow", "A soft glow around bars, gauges and graph lines.",
                                Toggle(current.Style.Glow, v => EditedPanel.Style.Glow = v), ""));
        p.Controls.Add(new Card("Shaded bars and gauges", "Bars and gauges shade from dim at the empty end to full colour at the reading.",
                                Toggle(current.Style.GradientFills, v => EditedPanel.Style.GradientFills = v), ""));
        p.Controls.Add(new Card("Pause when away", "Stops drawing while the screen is locked or the display is off, and carries on the moment you are back. Readings keep being collected.",
                                Toggle(current.Style.PauseWhenAway, v => EditedPanel.Style.PauseWhenAway = v), ""));
    }

    /// <summary>Outline around each tile card: none, the theme's border colour, or each tile's own colour, and how thick.</summary>
    Card TileBordersCard(PanelLayout current)
    {
        var widths = new[] { 1, 2, 3, 4 };
        var kind = Combo(new[] { "None", "Subtle", "Accent colour" }, (int)current.Style.TileBorder, 150, i => EditedPanel.Style.TileBorder = (PanelTileBorder)i);
        kind.AccessibleName = "Tile border style";
        var width = Combo(widths.Select(w => w + " px").ToArray(), Math.Max(0, Array.IndexOf(widths, current.Style.TileBorderWidth)), 90,
                          i => EditedPanel.Style.TileBorderWidth = widths[i]);
        width.AccessibleName = "Tile border thickness";
        return new Card("Tile borders", "An outline around each reading. Subtle uses the theme's border colour; Accent colour uses each reading's own colour (CPU blue, GPU green…).",
                        new AccessoryRow(kind, width), "");
    }

    /// <summary>Tile card opacity for "See-through" (percent of the solid card).</summary>
    const int SeeThroughTiles = 45;

    static readonly string[] PictureFits = { "Fill (crop)", "Fit (show all)", "Stretch", "Tile", "Centre" };

    /// <summary>Choose / Remove for the panel's background picture, and how it fits.</summary>
    AccessoryRow PictureSetting(PanelLayout current)
    {
        var choose = new PillButton(current.Style.BackgroundImage == null ? "Choose picture…" : "Change…", () =>
        {
            using var dialog = new OpenFileDialog { Filter = PanelImages.FileFilter, Title = "Choose a background picture" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (PanelImages.Import(dialog.FileName) is not { } name)
            {
                MessageBox.Show(this, "That file couldn't be read as a picture.", "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var style = EditedPanel.Style;
            style.BackgroundImage = name;
            // Solid tile cards would cover most of it.
            if (style.TileBackgrounds && style.TileOpacity >= 100) style.TileOpacity = SeeThroughTiles;
            Changed();
            PanelChanged();
        }) { AccessibleName = "Choose a background picture" };
        if (current.Style.BackgroundImage == null) return new AccessoryRow(choose);
        var fit = Combo(PictureFits, (int)current.Style.BackgroundFit, 150, i => EditedPanel.Style.BackgroundFit = (PanelImageFit)i);
        fit.AccessibleName = "Picture fit";
        var remove = new PillButton("Remove", () =>
        {
            EditedPanel.Style.BackgroundImage = null;
            Changed();
            PanelChanged();
        }) { AccessibleName = "Remove the background picture" };
        return new AccessoryRow(fit, choose, remove);
    }

    /// <summary>A colour picker with a button that goes back to the automatic colour.</summary>
    AccessoryRow ColorSetting(string? value, Func<Color> automatic, Action<string?> set)
    {
        var picker = new ColorPicker(PanelColor.Parse(value), automatic);
        picker.ValueChanged += () =>
        {
            set(picker.Value is { } c ? PanelColor.ToHex(c) : null);
            Changed();
        };
        var auto = new PillButton("Automatic", () =>
        {
            picker.Value = null;
            set(null);
            Changed();
        });
        return new AccessoryRow(picker, auto);
    }

    static string Describe(WidgetKind k) => k switch
    {
        WidgetKind.Cpu => "Usage, temperature and power",
        WidgetKind.Gpu => "Primary graphics card: usage, temperature, power",
        WidgetKind.SecondGpu => "The other GPU (usually integrated graphics)",
        WidgetKind.Memory => "Usage and amount in use",
        WidgetKind.Network => "Upload and download speed",
        WidgetKind.Power => "CPU + graphics card power draw",
        WidgetKind.Board => "Chipset, VRM and system temperatures",
        WidgetKind.Disk => "Hottest drive, read and write speed",
        WidgetKind.Battery => "Charge, charging or discharging watts, time left",
        _ => "",
    };

    void BuildItemRows()
    {
        var host = _itemsHost!;
        host.SuspendLayout();
        foreach (Control c in host.Controls.Cast<Control>().ToList()) c.Dispose();
        host.Controls.Clear();
        for (int i = 0; i < _s.WidgetItems.Count; i++)
        {
            var item = _s.WidgetItems[i];
            int index = i;
            var label = new InputBox(item.Label, "No label", 110, 8);
            label.TextChanged += (_, _) =>
            {
                item.Label = label.Value.Trim();
                Changed();
            };
            var (name, description) = item.Kind == WidgetKind.Sensor ? DescribeSensor(item) : (Vitals.DisplayName(item.Kind), Describe(item.Kind));
            label.FieldName = $"Label for {name}";
            label.AccessibleName = $"Label for {name}";
            var up = new PillButton("", () => MoveItem(index, -1), 34) { Glyph = "", Enabled = i > 0, AccessibleName = $"Move {name} up" };
            var down = new PillButton("", () => MoveItem(index, +1), 34) { Glyph = "", Enabled = i < _s.WidgetItems.Count - 1, AccessibleName = $"Move {name} down" };
            var toggle = Toggle(item.Enabled, v => item.Enabled = v);
            toggle.AccessibleName = $"Show {name} on the taskbar";
            var controls = new List<Control> { label, up, down };
            if (item.Kind == WidgetKind.Sensor)
                controls.Add(new PillButton("", () => RemoveItem(index), 34) { Glyph = "", AccessibleName = $"Remove {name}" });
            controls.Add(toggle);
            var card = new Card(name, description, new AccessoryRow(controls.ToArray()), glyph: "") { Cursor = Cursors.SizeNS };
            _itemDragger?.Attach(card);
            host.Controls.Add(card);
        }
        host.ResumeLayout();
        FitText(host);
        if (host.Parent is FlowLayoutPanel page) Stretch(page);
    }

    /// <summary>Saves a drag-and-drop reorder of the taskbar items (the arrow buttons do it from the keyboard).</summary>
    void ItemDropped(int from, int to)
    {
        if (from < 0 || from >= _s.WidgetItems.Count) return;
        var item = _s.WidgetItems[from];
        _s.WidgetItems.RemoveAt(from);
        _s.WidgetItems.Insert(Math.Min(to, _s.WidgetItems.Count), item);
        // Rebuild after the mouse-up finishes; the dropped card is one of the controls being replaced.
        BeginInvoke(() =>
        {
            BuildItemRows();
            Changed();
        });
    }

    (string Name, string Description) DescribeSensor(WidgetItem item)
    {
        var key = item.Sensor!;
        var entry = _host.Latest?.FindSensor(key);
        var name = _s.SensorName(entry?.Id ?? key.Id, key.SensorName);
        var device = HardwareService.ShortName(entry?.Hardware.Name ?? key.HardwareName);
        return (name, entry == null ? $"{device} · not available right now" : $"{device} · {DashboardView.GroupName(key.SensorType).ToLowerInvariant()}");
    }

    void AddSensor()
    {
        var entry = SensorPicker.Pick(this, () => _host.Latest, _s, "Add a sensor to the taskbar", "Add to taskbar");
        if (entry == null) return;
        _s.PinSensor(entry.Key, SensorFormat.DefaultLabel(_s.SensorName(entry.Id, entry.Sensor.Name)));
        BuildItemRows();
        Changed();
    }

    void RemoveItem(int index)
    {
        if (index < 0 || index >= _s.WidgetItems.Count || _s.WidgetItems[index].Kind != WidgetKind.Sensor) return;
        _s.WidgetItems.RemoveAt(index);
        BeginInvoke(() =>
        {
            BuildItemRows();
            Changed();
        });
    }

    /// <summary>Sensor items were pinned or removed elsewhere (the dashboard).</summary>
    public void SensorItemsChanged()
    {
        if (_itemsHost != null) BuildItemRows();
    }

    void MoveItem(int index, int delta)
    {
        int target = index + delta;
        if (target < 0 || target >= _s.WidgetItems.Count) return;
        (_s.WidgetItems[index], _s.WidgetItems[target]) = (_s.WidgetItems[target], _s.WidgetItems[index]);
        // Rebuild after this click finishes; the clicked button is one of the controls being replaced.
        BeginInvoke(() =>
        {
            BuildItemRows();
            Changed();
        });
    }

    // ---- Tray -------------------------------------------------------------------------------

    void BuildTray(FlowLayoutPanel p)
    {
        var preview = new LivePreview(c =>
        {
            var metrics = _s.TrayMetrics.OrderBy(m => (int)m).ToList();
            if (metrics.Count == 0) return (null, "With no metric icons on, a single PC Vitals icon is shown in the tray.");
            int size = (int)Math.Round(32 * c.DeviceDpi / 96f);
            var s = _host.Latest?.Summary;
            var bmp = new Bitmap(metrics.Count * (size + size / 2), size);
            using (var g = Graphics.FromImage(bmp))
            {
                bool light = Theme.TaskbarIsLight();
                for (int i = 0; i < metrics.Count; i++)
                {
                    var (label, value, accent, temp) = metrics[i] switch
                    {
                        TrayMetric.CpuTemp => ("CPU", s?.CpuTemp, Theme.DarkPalette.Cpu, true),
                        TrayMetric.CpuLoad => ("CPU%", s?.CpuLoad, Theme.DarkPalette.Cpu, false),
                        TrayMetric.GpuTemp => ("GPU", s?.Gpu?.Temp, Theme.DarkPalette.Gpu, true),
                        TrayMetric.GpuLoad => ("GPU%", s?.Gpu?.Load, Theme.DarkPalette.Gpu, false),
                        TrayMetric.RamLoad => ("RAM%", s?.RamLoad, Theme.DarkPalette.Ram, false),
                        _ => ("WATT", s?.TotalPower, Theme.DarkPalette.Power, false),
                    };
                    var shown = temp && value is { } v ? Fmt.TempValue(v) : value;
                    var fg = light ? Color.FromArgb(20, 20, 24) : Color.White;
                    var h = TrayIconRenderer.Render(_s.TrayStyle == TrayIconStyle.LabelAndNumber ? label : null,
                                                    shown is { } x ? Math.Min(x, 999).ToString("0") : "--", fg,
                                                    Theme.OnTaskbar(accent, light), _s.TrayStyle == TrayIconStyle.NumberOnly ? (value ?? 0) / 100 : null, size);
                    using (var icon = Icon.FromHandle(h)) g.DrawIcon(icon, new Rectangle(i * (size + size / 2), 0, size, size));
                    TrayIconRenderer.Destroy(h);
                }
            }
            return (bmp, null);
        }, 100);
        _live.Add(preview);
        p.Controls.Add(preview);

        p.Controls.Add(Hint("Optional extra icons in the notification area, each showing one number. On Windows 11, new icons start in the overflow (^) menu; drag them onto the taskbar to keep them visible."));
        var names = new (TrayMetric Metric, string Name, string Glyph)[]
        {
            (TrayMetric.CpuTemp, "CPU temperature", ""), (TrayMetric.CpuLoad, "CPU usage", ""),
            (TrayMetric.GpuTemp, "GPU temperature", ""), (TrayMetric.GpuLoad, "GPU usage", ""),
            (TrayMetric.RamLoad, "Memory usage", ""), (TrayMetric.Power, "CPU + GPU power", ""),
        };
        foreach (var (metric, name, glyph) in names)
        {
            p.Controls.Add(new Card(name, null, Toggle(_s.TrayMetrics.Contains(metric), v =>
            {
                _s.TrayMetrics.Remove(metric);
                if (v) _s.TrayMetrics.Add(metric);
            }), glyph));
        }
        p.Controls.Add(Section("Style"));
        p.Controls.Add(new Card("Icon style", "A small label above the number makes icons easy to tell apart.",
                                Combo(new[] { "Label above number", "Number only" }, (int)_s.TrayStyle, 200, i => _s.TrayStyle = (TrayIconStyle)i), ""));
    }

    // ---- Graphics ---------------------------------------------------------------------------

    void BuildGraphics(FlowLayoutPanel p)
    {
        var gpus = _host.Latest?.Summary.Gpus ?? Array.Empty<GpuSummary>();
        p.Controls.Add(Hint("Choose which GPU is shown as \"GPU\" on the taskbar, tray and dashboard. The other one is available as the \"Second GPU\" taskbar item."));

        var cards = new List<(ChoiceCard Card, string? Id)>();
        void Select(string? id)
        {
            _s.PrimaryGpuId = id;
            foreach (var (card, cid) in cards) { card.Selected = cid == id; card.Invalidate(); }
            Changed();
        }
        var auto = new ChoiceCard(() => ("Automatic", "Prefers the discrete graphics card", null), () => Select(null)) { Selected = _s.PrimaryGpuId == null };
        cards.Add((auto, null));
        p.Controls.Add(auto);
        foreach (var gpu in gpus)
        {
            var id = gpu.Id;
            var card = new ChoiceCard(() =>
            {
                var live = _host.Latest?.Summary.Gpus.FirstOrDefault(x => x.Id == id) ?? gpu;
                var detail = $"{Vitals.Pct(live.Load)} usage  ·  {Fmt.Temp(live.Temp)}  ·  {Vitals.Watts(live.Power)}" +
                             (live.VramTotalMb is { } v && !live.Integrated ? $"  ·  {v / 1024:0} GB VRAM" : "");
                return (live.Name, detail, live.Integrated ? "INTEGRATED" : "DISCRETE");
            }, () => Select(id)) { Selected = _s.PrimaryGpuId == id };
            cards.Add((card, id));
            _live.Add(card);
            p.Controls.Add(card);
        }
        if (gpus.Count == 0) p.Controls.Add(Hint("No GPUs detected yet."));

        if (gpus.Any(g => !g.Integrated && g.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
        {
            p.Controls.Add(Section("NVIDIA power reading"));
            var ratios = _host.PowerRatios;
            string desc = _host.GpuPowerEstimated
                ? "To save about 20 MB of memory, PC Vitals doesn't keep NVIDIA's NVML library loaded. Board power is computed from the driver's power percentage " +
                  $"using a ratio measured on this PC{(ratios.Count > 0 ? $" ({string.Join(", ", ratios.Select(r => $"{r.Value:0.00} W per 1%"))})" : "")}. " +
                  "It is typically within 0.5 W. The dashboard reads exact values while it is open."
                : "Board power is read directly from NVIDIA's NVML library.";
            p.Controls.Add(new Card("Power measurement", desc, new PillButton("Recalibrate", () =>
            {
                _host.RecalibrateGpuPower();
                MessageBox.Show(this, "Recalibrating in the background; it takes a few seconds.", "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }), ""));
        }
    }

    // ---- Alerts -----------------------------------------------------------------------------

    void BuildAlerts(FlowLayoutPanel p)
    {
        p.Controls.Add(Hint("Get told when a reading stays above or below a limit: a notification, a sound, or a program of your choice. Click a notification to open the dashboard on that device. You can also add an alert from a sensor's menu in the dashboard."));
        _alertsHost = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            BackColor = Theme.Bg,
            Margin = new Padding(0, 0, 0, 4),
            Tag = "stretch-list",
        };
        p.Controls.Add(_alertsHost);
        p.Controls.Add(new PillButton("Add alert…", () => EditAlert(null)) { Margin = new Padding(0, 4, 0, 8), AccessibleName = "Add an alert" });

        p.Controls.Add(Section("Recent alerts"));
        _alertHistory = new Label { AutoSize = true, MaximumSize = new Size(760, 0), ForeColor = Theme.TextDim, Tag = "dim", Margin = new Padding(0, 0, 0, 8) };
        p.Controls.Add(_alertHistory);
        p.Controls.Add(new PillButton("Clear history", () =>
        {
            _host.AlertLog.Clear();
            AlertsChanged();
        }));
        BuildAlertRows();
    }

    FlowLayoutPanel? _alertsHost;
    Label? _alertHistory;

    void BuildAlertRows()
    {
        if (_alertsHost is not { } host) return;
        host.SuspendLayout();
        foreach (Control c in host.Controls.Cast<Control>().ToList()) c.Dispose();
        host.Controls.Clear();
        var snap = _host.Latest;
        foreach (var rule in _s.AlertRules.ToList())
        {
            var name = AlertText.Target(rule, snap, _s);
            var last = _host.LastFired(rule.Id) is { } t ? $" · went off at {t:HH:mm}" : "";
            var now = snap != null && rule.ValueIn(snap) is { } v ? $" · now {AlertText.Value(rule, v)}" : "";
            var edit = new PillButton("Edit…", () => EditAlert(rule)) { AccessibleName = $"Edit the {name} alert" };
            var test = new PillButton("Test", () => _host.TestAlert(rule)) { AccessibleName = $"Test the {name} alert" };
            var remove = new PillButton("", () => RemoveAlert(rule), 34) { Glyph = "", AccessibleName = $"Remove the {name} alert" };
            var toggle = Toggle(rule.Enabled, on => rule.Enabled = on);
            toggle.AccessibleName = $"{name} alert on";
            host.Controls.Add(new Card(name, $"{char.ToUpperInvariant(AlertText.Condition(rule)[0])}{AlertText.Condition(rule)[1..]}{now}{last}\n{AlertText.Actions(rule)}",
                                       new AccessoryRow(edit, test, remove, toggle)));
        }
        if (_s.AlertRules.Count == 0)
            host.Controls.Add(Hint("No alerts yet."));
        host.ResumeLayout();
        FitText(host);
        if (host.Parent is FlowLayoutPanel page) Stretch(page);
        UpdateAlertHistory();
    }

    void UpdateAlertHistory()
    {
        if (_alertHistory == null) return;
        var entries = _host.AlertLog.Entries;
        _alertHistory.Text = entries.Count == 0
            ? "Nothing yet."
            : string.Join("\n", entries.TakeLast(12).Reverse().Select(e => $"{e.Time:ddd d MMM HH:mm}   {e.Name}: {e.Text}"))
              + (entries.Count > 12 ? $"\n…and {entries.Count - 12} earlier (the last {AlertLog.Capacity} are kept)." : "");
    }

    void EditAlert(AlertRule? rule)
    {
        var edited = AlertEditor.Edit(this, rule ?? new AlertRule { Series = "cputemp", Threshold = 90 }, () => _host.Latest, _s, _host.TestAlert);
        if (edited == null) return;
        int i = rule == null ? -1 : _s.AlertRules.FindIndex(r => r.Id == rule.Id);
        if (i >= 0) _s.AlertRules[i] = edited;
        else _s.AlertRules.Add(edited);
        BuildAlertRows();
        Changed();
    }

    void RemoveAlert(AlertRule rule)
    {
        _s.AlertRules.RemoveAll(r => r.Id == rule.Id);
        // Rebuild after this click finishes; the clicked button is one of the controls being replaced.
        BeginInvoke(() =>
        {
            BuildAlertRows();
            Changed();
        });
    }

    /// <summary>An alert went off, was tested, or rules changed elsewhere (the dashboard).</summary>
    public void AlertsChanged() => BuildAlertRows();

    // ---- Appearance -------------------------------------------------------------------------

    void BuildAppearance(FlowLayoutPanel p)
    {
        p.Controls.Add(Section("Theme"));
        p.Controls.Add(Hint("Applies to the dashboard, hover cards, menus and this window. The taskbar strip always follows the taskbar's own light or dark setting."));
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Theme.Bg, Margin = new Padding(0, 4, 0, 8) };
        var swatches = new List<(ThemeSwatch Swatch, ThemeMode Mode)>();
        foreach (var (mode, name, palette) in new (ThemeMode, string, Palette?)[]
                 {
                     (ThemeMode.System, "System", null), (ThemeMode.Light, "Light", Theme.LightPalette),
                     (ThemeMode.Dark, "Dark", Theme.DarkPalette), (ThemeMode.Amoled, "AMOLED black", Theme.AmoledPalette),
                 })
        {
            var swatch = new ThemeSwatch(name, palette, () =>
            {
                if (_s.ColorTheme == mode) return;
                _s.ColorTheme = mode;
                foreach (var (sw, m) in swatches) sw.Selected = m == mode;
                Changed(); // the app applies the theme, which recolours this window in place
            }) { Selected = _s.ColorTheme == mode };
            swatches.Add((swatch, mode));
            row.Controls.Add(swatch);
        }
        p.Controls.Add(row);

        p.Controls.Add(Section("Text"));
        p.Controls.Add(new Card("Text size", "On the dashboard, the hover cards and in this window. Changes the text alone, not the tiles, graphs or icons. The taskbar strip has its own size, on the Taskbar page.",
                                Combo(DashText.Scales.Select(s => s == 100 ? "100% (normal)" : s + "%").ToArray(),
                                      Math.Max(0, Array.IndexOf(DashText.Scales, _s.DashboardTextScale)), 160, i => _s.DashboardTextScale = DashText.Scales[i]), "\uE8E9"));
        p.Controls.Add(new Card("Font", "Any font installed on this PC, for the same places.", DashboardFontSetting(), "\uE8D2"));
        p.Controls.Add(new Card("Main text colour", "Values and headings on the dashboard and hover cards. Temperatures still turn amber and red when hot. A colour that can't be read on the current theme is ignored.",
                                ColorSetting(_s.DashboardTextColor, () => Theme.Text, c => _s.DashboardTextColor = c), "\uE8D3"));
        p.Controls.Add(new Card("Secondary text colour", "Labels, captions and sensor names on the dashboard and hover cards. Pick a brighter one if they are hard to read.",
                                ColorSetting(_s.DashboardDimTextColor, () => Theme.TextDim, c => _s.DashboardDimTextColor = c), "\uE8D3"));

        p.Controls.Add(Section("Units"));
        p.Controls.Add(new Card("Temperature unit", null,
                                Combo(new[] { "Celsius (°C)", "Fahrenheit (°F)" }, _s.Fahrenheit ? 1 : 0, 180, i => _s.Fahrenheit = i == 1), ""));
    }

    /// <summary>A button showing the current font that opens the font chooser, and one that goes back to the default.</summary>
    AccessoryRow DashboardFontSetting()
    {
        const string Default = "Segoe UI";
        string Current() => string.IsNullOrWhiteSpace(_s.DashboardFont) ? Default : _s.DashboardFont;
        PillButton choose = null!;
        void Set(string font)
        {
            _s.DashboardFont = font == Default ? "" : font;
            choose.Text = Current();
            choose.AccessibleName = $"Choose a font, now {Current()}";
            choose.Invalidate();
            Changed();
        }
        choose = new PillButton(Current(), () =>
        {
            using var dialog = new FontDialog { ShowEffects = false, ShowColor = false, FontMustExist = true };
            try { dialog.Font = new Font(Current(), 12f); }
            catch (ArgumentException) { }
            if (dialog.ShowDialog(this) == DialogResult.OK) Set(dialog.Font.FontFamily.Name);
        }, 200) { AccessibleName = $"Choose a font, now {Current()}" };
        return new AccessoryRow(choose, new PillButton("Default", () => Set(Default)) { AccessibleName = "Use the default font" });
    }

    // ---- General ----------------------------------------------------------------------------

    void BuildGeneral(FlowLayoutPanel p)
    {
        var intervals = new[] { 500, 1000, 2000, 5000 };
        p.Controls.Add(new Card("Refresh every", "Slower refresh uses less CPU. Drives and memory modules are always read less often.",
                                Combo(new[] { "0.5 seconds", "1 second", "2 seconds", "5 seconds" }, Math.Max(0, Array.IndexOf(intervals, _s.IntervalMs)), 160,
                                      i => _s.IntervalMs = intervals[i]), ""));

        var autostart = new ToggleSwitch { Checked = _host.IsAdmin && Autostart.IsEnabled(), Enabled = _host.IsAdmin };
        bool revertingAutostart = false;
        autostart.CheckedChanged += (_, _) =>
        {
            if (revertingAutostart) return;
            if (autostart.Checked ? Autostart.Enable() : Autostart.Disable()) return;
            // Show what Windows has, not what was asked for.
            revertingAutostart = true;
            autostart.Checked = !autostart.Checked;
            revertingAutostart = false;
            MessageBox.Show(this, "Couldn't update the startup task.", "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        p.Controls.Add(new Card("Start with Windows",
                                _host.IsAdmin ? "Starts with administrator rights at sign-in, without a UAC prompt each time. Windows starts a copy in Program Files, which other programs can't replace without your permission."
                                              : "Restart PC Vitals as administrator to change this.", autostart, ""));

        var hotkeys = Hotkeys.Choices;
        p.Controls.Add(new Card("Keyboard shortcut", "Opens or closes the dashboard from anywhere.",
                                Combo(hotkeys, Math.Max(0, Array.IndexOf(hotkeys, _s.Hotkey)), 190, i => _s.Hotkey = hotkeys[i]), ""));
        p.Controls.Add(new Card("Show advanced sensors in the dashboard", "Per-engine GPU load, power connector pins, memory timings and sensor limits.",
                                Toggle(_s.ShowAdvancedSensors, v => _s.ShowAdvancedSensors = v), ""));

        p.Controls.Add(Section("Network"));
        p.Controls.Add(new Card("Wi-Fi signal on the taskbar", "Shows the Wi-Fi signal strength as the NET item's main value while you're on Wi-Fi. The network name, signal and link speed are always on the dashboard's Network page.",
                                Toggle(_s.NetShowsWifi, v => _s.NetShowsWifi = v), ""));
        var host = new InputBox(_s.PingHost, "Router (default gateway)", 200, 253) { FieldName = "Host to ping" };
        // Applied once typing stops (or the field is left), so half a name is never pinged.
        var typing = new System.Windows.Forms.Timer { Interval = 1200 };
        void ApplyHost()
        {
            typing.Stop();
            if (_s.PingHost == host.Value.Trim()) return;
            _s.PingHost = host.Value.Trim();
            Changed();
        }
        typing.Tick += (_, _) => ApplyHost();
        host.TextChanged += (_, _) => { typing.Stop(); typing.Start(); };
        host.Leave += (_, _) => ApplyHost();
        host.FieldKeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) ApplyHost(); };
        host.Disposed += (_, _) =>
        {
            if (typing.Enabled) // closed right after typing
            {
                _s.PingHost = host.Value.Trim();
                _s.Save();
                _host.SettingsChanged();
            }
            typing.Dispose();
        };
        p.Controls.Add(new Card("Measure latency (ping)",
                                "Off by default: PC Vitals sends nothing over the network unless you ask it to. Pings once every 5 seconds and shows the average, jitter and loss on the Network page (and can raise alerts). Leave the host empty to ping your router, so nothing leaves your local network.",
                                new AccessoryRow(host, Toggle(_s.PingEnabled, v => _s.PingEnabled = v)), ""));

        p.Controls.Add(Section("History"));
        p.Controls.Add(new Card("Save history", "Keeps one-minute readings on this PC (about 1–2 MB a day, never sent anywhere) for the 7- and 30-day graphs and exports. The 1 hour and 24 hour graphs also continue across restarts.",
                                Toggle(_s.HistoryEnabled, v => _s.HistoryEnabled = v), ""));
        var retention = new[] { 7, 30, 90 };
        p.Controls.Add(new Card("Keep history for", "Older days are deleted. Days older than a week are kept at 5-minute resolution.",
                                Combo(new[] { "7 days", "30 days", "90 days" }, Math.Max(0, Array.IndexOf(retention, _s.HistoryRetentionDays)), 160,
                                      i => _s.HistoryRetentionDays = retention[i]), ""));
        var used = new Label { AutoSize = true, ForeColor = Theme.TextDim, Tag = "dim", Text = Fmt.Bytes(_host.HistorySizeBytes), Margin = new Padding(8, 7, 0, 0) };
        var delete = new PillButton("Delete…", async () =>
        {
            if (MessageBox.Show(this, "Delete all saved history? The graphs keep what is in memory until PC Vitals restarts.", "PC Vitals",
                                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try
            {
                await _host.DeleteHistoryAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't delete everything: " + ex.Message, "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            used.Text = Fmt.Bytes(_host.HistorySizeBytes);
        });
        p.Controls.Add(new Card("Saved history", HistoryArchive.DefaultDir, new AccessoryRow(used,
            new PillButton("Export…", ExportHistory),
            new PillButton("Open folder", () =>
            {
                Directory.CreateDirectory(HistoryArchive.DefaultDir);
                Process.Start(new ProcessStartInfo(HistoryArchive.DefaultDir) { UseShellExecute = true });
            }),
            delete), ""));

        p.Controls.Add(Section("Backup and reset"));
        p.Controls.Add(new Card("Back up settings", "Saves every setting, your alerts, sensor names and desktop panels (with their pictures) to one file, to keep or to take to another PC. Saved history isn't included.",
                                new AccessoryRow(new PillButton("Back up…", BackUpSettings), new PillButton("Restore…", RestoreSettings) { AccessibleName = "Restore settings from a backup" }), "\uE74E"));
        p.Controls.Add(new Card("Reset all settings", "Puts everything back to how it was when first installed, desktop panels, alerts and sensor names included.", new PillButton("Reset…", () =>
        {
            if (MessageBox.Show(this, "Reset all PC Vitals settings to their defaults?\n\nThis also removes your desktop panels, alerts, favourites and sensor names. " +
                                      "The current settings are kept in settings.before-reset.json, which Restore can bring back.",
                                "PC Vitals", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            ReplaceSettings(AppSettings.CreateDefault());
        }), ""));
    }

    /// <summary>Puts other settings in place of the current ones, which are kept in a file first.</summary>
    void ReplaceSettings(AppSettings other)
    {
        _s.SaveTo(AppSettings.BeforeResetPath);
        _s.CopyFrom(other);
        Changed();
        // Rebuild so every control shows them.
        BeginInvoke(() => _host.ReopenSettings("general"));
    }

    void BackUpSettings()
    {
        using var dialog = new SaveFileDialog
        {
            FileName = $"PC Vitals {DateTime.Now:yyyy-MM-dd}{SettingsBackup.Extension}",
            Filter = SettingsBackup.SaveFilter,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            SettingsBackup.Save(_s, dialog.FileName);
            MessageBox.Show(this, "Your settings were backed up to\n" + dialog.FileName, "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Couldn't save the backup: " + ex.Message, "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void RestoreSettings()
    {
        using var dialog = new OpenFileDialog { Filter = SettingsBackup.OpenFilter, Title = "Restore settings" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var restored = SettingsBackup.Load(dialog.FileName);
            int admin = restored.AlertRules.Count(r => AdminApprovals.Wants(r) && !AdminApprovals.IsApproved(r));
            if (MessageBox.Show(this, $"Replace all current settings with the ones in {Path.GetFileName(dialog.FileName)}?\n\n" +
                                      "The current settings are kept in settings.before-reset.json, which Restore can bring back." +
                                      (admin == 0 ? "" : $"\n\n{admin} alert{(admin == 1 ? " runs a program" : "s run programs")} as administrator. That stays off until you open the alert and save it."),
                                "PC Vitals", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            ReplaceSettings(restored);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't restore the settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ---- About ------------------------------------------------------------------------------

    void BuildAbout(FlowLayoutPanel p)
    {
        var version = typeof(SettingsForm).Assembly.GetName().Version;
        p.Controls.Add(Hint($"PC Vitals {version?.ToString(3)}\nA lightweight system monitor for the Windows taskbar."));

        _usage = new Label { AutoSize = true, ForeColor = Theme.Text, Text = SelfUsage() }; // background comes from its card
        p.Controls.Add(new Card("Resource use", "What PC Vitals itself is using right now.", _usage, ""));

        var (pawnInstalled, pawnVersion) = HardwareService.PawnIoStatus();
        p.Controls.Add(new Card("PawnIO driver", pawnInstalled switch
        {
            true => $"Installed{(pawnVersion != null ? $" (version {pawnVersion})" : "")}. CPU temperature, power and motherboard sensors are available.",
            false => "Not installed. CPU temperature, power and motherboard sensors need this free, signed driver. Restart PC Vitals after installing it.",
            _ => "Couldn't check whether the driver is installed.",
        }, pawnInstalled == true ? null : new PillButton("Get PawnIO", () =>
        {
            try { Process.Start(new ProcessStartInfo(DashboardView.PawnIoUrl) { UseShellExecute = true }); }
            catch { }
        }) { Accent = true }, ""));

        var latest = new PillButton("Check now", () => { }, 110) { AccessibleName = "Check for a newer version now" };
        var updates = new Card("Check for updates", UpdateText, new AccessoryRow(latest, Toggle(_s.CheckForUpdates, v => _s.CheckForUpdates = v)), "\uE895");
        latest.Click += async (_, _) => await CheckForUpdates(latest);
        p.Controls.Add(updates);

        p.Controls.Add(Section("Files"));
        p.Controls.Add(new Card("Copy diagnostics", "For reporting a problem: the version, Windows, every sensor reading and the end of the log, copied as text to paste. Your user name, PC name and Wi-Fi name are left out. Nothing is sent.",
                                CopyDiagnosticsButton(), "\uE8C8"));
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCVitals");
        p.Controls.Add(new Card("Settings and logs", dir, new AccessoryRow(
            new PillButton("Open folder", () => Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })),
            new PillButton("Save sensor report…", SaveReport)), ""));
        p.Controls.Add(new Card("Export history", "CPU, GPU, memory, power, network, drive and favourite sensor readings as a CSV file for Excel or other tools: the last 24 hours, or everything saved when history is on (General).",
            new PillButton("Export CSV…", ExportHistory), ""));

        p.Controls.Add(Section("Credits"));
        p.Controls.Add(new Card("LibreHardwareMonitor", "Sensor access for CPUs, GPUs, motherboards, memory and drives. MPL-2.0 licence.", null, ""));
        p.Controls.Add(new Card("PawnIO", "Signed driver used for CPU and motherboard sensors.", null, ""));
    }

    const string UpdateText = "When on, asks GitHub once a day whether there is a newer version and tells you; nothing is downloaded or installed. Off by default, as PC Vitals doesn't use the internet unless you ask it to.";

    async Task CheckForUpdates(PillButton button)
    {
        if (!button.Enabled) return;
        button.Enabled = false;
        string message;
        bool newer = false;
        try
        {
            var latest = await UpdateCheck.LatestAsync();
            _s.UpdateCheckedUtc = DateTime.UtcNow;
            _s.Save();
            newer = latest > UpdateCheck.Current;
            message = newer ? $"PC Vitals {latest.ToString(3)} is available (you have {UpdateCheck.Current.ToString(3)}). Open the download page?"
                            : $"You have the newest version ({UpdateCheck.Current.ToString(3)}).";
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or IOException)
        {
            message = "Couldn't ask GitHub for the newest version: " + ex.Message;
        }
        if (IsDisposed) return;
        button.Enabled = true;
        button.Invalidate();
        if (MessageBox.Show(this, message, "PC Vitals", newer ? MessageBoxButtons.YesNo : MessageBoxButtons.OK, MessageBoxIcon.Information) == DialogResult.Yes)
            UpdateCheck.OpenDownloadPage();
    }

    PillButton CopyDiagnosticsButton()
    {
        PillButton button = null!;
        button = new PillButton("Copy", async () =>
        {
            if (!button.Enabled) return;
            button.Enabled = false;
            button.Text = "Collecting…";
            button.Invalidate();
            var text = await Task.Run(Diagnostics.Collect);
            if (IsDisposed) return;
            try
            {
                Clipboard.SetText(text);
                button.Text = "Copied";
            }
            catch (ExternalException) // another program is holding the clipboard
            {
                button.Text = "Try again";
            }
            button.Enabled = true;
            button.Invalidate();
        }, 110) { AccessibleName = "Copy diagnostics" };
        return button;
    }

    static string SelfUsage()
    {
        using var proc = Process.GetCurrentProcess();
        double cpu = proc.TotalProcessorTime.TotalMilliseconds / Math.Max(1, (DateTime.Now - proc.StartTime).TotalMilliseconds) * 100 / Environment.ProcessorCount;
        return $"{cpu:0.00}% CPU on average  ·  {proc.PrivateMemorySize64 / 1048576.0:0} MB memory";
    }

    void ExportHistory()
    {
        if (_host.Archive is { } archive)
        {
            ExportDialog.Show(this, archive, _host);
            return;
        }
        // History isn't saved: export what's in memory (the last 24 hours).
        using var dialog = new SaveFileDialog
        {
            FileName = $"PC Vitals history {DateTime.Now:yyyy-MM-dd HHmm}.csv",
            Filter = "CSV file|*.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            int rows = _host.ExportHistory(dialog.FileName);
            if (rows == 0)
                MessageBox.Show(this, "There's no history yet: one-minute averages start building up a minute after PC Vitals starts.",
                                "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                Process.Start(new ProcessStartInfo(DesktopShell.Explorer, $"/select,\"{dialog.FileName}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't export: " + ex.Message, "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void SaveReport()
    {
        using var dialog = new SaveFileDialog
        {
            FileName = $"PC Vitals sensors {DateTime.Now:yyyy-MM-dd HHmm}.txt",
            Filter = "Text file|*.txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--dump", dialog.FileName }, UseShellExecute = false })!;
            proc.WaitForExit(15000);
            Process.Start(new ProcessStartInfo(DesktopShell.Explorer, $"/select,\"{dialog.FileName}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't write the report: " + ex.Message, "PC Vitals", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);
}
