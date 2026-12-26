using System.Runtime.InteropServices;

namespace PCVitals;

/// <summary>The window buttons, by Windows' hit-test codes.</summary>
enum TitleBarButton { Minimize = 8, Maximize = 9, Close = 20 }

/// <summary>What a title bar drawn by the window's own content looks like now.</summary>
sealed record TitleBarState(bool Active = true, bool Maximized = false, TitleBarButton? Hot = null, TitleBarButton? Pressed = null);

/// <summary>The control in a <see cref="TitleBarForm"/>'s top left corner whose top row is the window's title bar.</summary>
interface ITitleBar
{
    TitleBarState? TitleBar { get; set; }
    TitleBarButton? TitleBarButtonAt(Point p);
    /// <summary>Whether the window is dragged from here.</summary>
    bool IsTitleBar(Point p);
}

/// <summary>A window whose title bar is its content's top row, as in Windows 11's own apps.</summary>
abstract class TitleBarForm : Form
{
    /// <summary>Null until the subclass has made it.</summary>
    protected abstract ITitleBar? Bar { get; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.ApplyRoundedDarkFrame(Handle);
        Native.RefreshFrame(Handle); // have Windows ask for the frame again, now that WndProc answers
    }

    protected void Press(TitleBarButton button) => PostMessage(Handle, WM_SYSCOMMAND, button switch
    {
        TitleBarButton.Minimize => 0xF020,
        TitleBarButton.Maximize => WindowState == FormWindowState.Maximized ? 0xF120 : 0xF030,
        _ => 0xF060,
    }, 0);

    // ---- Title bar ----------------------------------------------------------------------------
    // The window keeps its normal frame (resizing, snapping, shadow, system menu) but gives the caption's space to its
    // content, whose top row draws the buttons. Windows is told which part of the
    // row is what, so dragging, double-clicking and Windows 11's snap layouts work as in any window.

    const int WM_NCCALCSIZE = 0x83, WM_NCHITTEST = 0x84, WM_NCMOUSEMOVE = 0xA0, WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONUP = 0xA2,
              WM_NCLBUTTONDBLCLK = 0xA3, WM_NCMOUSELEAVE = 0x2A2, WM_SYSCOMMAND = 0x112;
    const int HTCLIENT = 1, HTCAPTION = 2, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_NCCALCSIZE when m.WParam != 0 && !IsIconic(Handle):
            {
                int top = Marshal.ReadInt32(m.LParam, 4); // RECT.top of the window's new bounds
                base.WndProc(ref m);
                bool maximized = IsZoomed(Handle);
                // A maximised window hangs over the edges of the display by its frame.
                Marshal.WriteInt32(m.LParam, 4, maximized ? top + FrameHeight() : top);
                // Covering the whole display would keep an auto-hiding taskbar from coming up.
                if (maximized && Native.TaskbarAutoHides()) Marshal.WriteInt32(m.LParam, 12, Marshal.ReadInt32(m.LParam, 12) - 1);
                return;
            }
            case WM_NCHITTEST:
                base.WndProc(ref m);
                if (m.Result == HTCLIENT) m.Result = HitTest(PointToClient(new Point((short)(m.LParam & 0xFFFF), (short)((m.LParam >> 16) & 0xFFFF))));
                return;
            case WM_NCMOUSEMOVE:
                SetTitleBar(PartOf(m.WParam), Bar!.TitleBar!.Pressed);
                var track = new TRACKMOUSEEVENT { Size = Marshal.SizeOf<TRACKMOUSEEVENT>(), Flags = 0x12 /* LEAVE | NONCLIENT */, Window = Handle };
                TrackMouseEvent(ref track);
                break;
            case WM_NCMOUSELEAVE:
                SetTitleBar(null, null);
                break;
            case WM_NCLBUTTONDOWN or WM_NCLBUTTONDBLCLK when PartOf(m.WParam) is { } pressed:
                SetTitleBar(pressed, pressed);
                return; // Windows would draw its own old-style button here
            case WM_NCLBUTTONUP when PartOf(m.WParam) is { } released:
                bool click = Bar!.TitleBar!.Pressed == released;
                SetTitleBar(released, null);
                if (click) Press(released);
                return;
        }
        base.WndProc(ref m);
    }

    static TitleBarButton? PartOf(nint hit) => Enum.IsDefined((TitleBarButton)(int)hit) ? (TitleBarButton)(int)hit : null;

    int HitTest(Point p)
    {
        // The frame's top edge now lies inside the content.
        if (WindowState == FormWindowState.Normal && p.Y < FrameHeight())
            return p.X < FrameHeight() * 2 ? HTTOPLEFT : p.X >= ClientSize.Width - FrameHeight() * 2 ? HTTOPRIGHT : HTTOP;
        return Bar!.TitleBarButtonAt(p) is { } button ? (int)button : Bar!.IsTitleBar(p) ? HTCAPTION : HTCLIENT;
    }

    int FrameHeight() => GetSystemMetricsForDpi(33 /* SM_CYSIZEFRAME */, (uint)DeviceDpi) + GetSystemMetricsForDpi(92 /* SM_CXPADDEDBORDER */, (uint)DeviceDpi);

    void SetTitleBar(TitleBarButton? hot, TitleBarButton? pressed) =>
        Bar!.TitleBar = Bar!.TitleBar! with { Hot = hot, Pressed = pressed };

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        Bar!.TitleBar = Bar!.TitleBar! with { Active = true };
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Bar!.TitleBar = Bar!.TitleBar! with { Active = false };
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Bar?.TitleBar is { } bar) Bar!.TitleBar = bar with { Maximized = WindowState == FormWindowState.Maximized };
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TRACKMOUSEEVENT
    {
        public int Size, Flags;
        public IntPtr Window;
        public int HoverTime;
    }

    [DllImport("user32.dll")]
    static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);

    [DllImport("user32.dll")]
    static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hWnd, int msg, nint wParam, nint lParam);
}

/// <summary>Draws the window buttons, and passes the title bar's mouse input on to the window.</summary>
sealed class TitleBarButtons
{
    /// <summary>The row's height at 100%: the buttons are as tall as the row, as in Windows' own apps.</summary>
    public const int RowHeight = 40;

    readonly List<(TitleBarButton Button, Rectangle Rect, string Name)> _all = new();
    public IReadOnlyList<(TitleBarButton Button, Rectangle Rect, string Name)> All => _all;

    public TitleBarButton? At(Point p)
    {
        foreach (var (button, rect, _) in _all)
            if (rect.Contains(p)) return button;
        return null;
    }

    /// <summary>Returns where the buttons start.</summary>
    public int Draw(Graphics g, TitleBarState bar, int width, int dpi, Color text, Color faint)
    {
        _all.Clear();
        int w = 46 * dpi / 96, h = RowHeight * dpi / 96, x = width - 3 * w;
        foreach (var (button, glyph, name) in new[]
                 {
                     (TitleBarButton.Minimize, "\uE921", "Minimise"),
                     (TitleBarButton.Maximize, bar.Maximized ? "\uE923" : "\uE922", bar.Maximized ? "Restore" : "Maximise"),
                     (TitleBarButton.Close, "\uE8BB", "Close"),
                 })
        {
            var r = new Rectangle(x, 0, w, h);
            bool hot = bar.Hot == button, pressed = hot && bar.Pressed == button, close = button == TitleBarButton.Close;
            if (hot)
            {
                using var back = new SolidBrush(close ? Color.FromArgb(pressed ? 200 : 255, 196, 43, 28) : pressed ? Theme.Surface : Theme.SurfaceHover);
                g.FillRectangle(back, r);
            }
            var ink = hot && close ? Color.White : bar.Active || hot ? text : faint;
            Gfx.Text(g, glyph, UiFonts.For(dpi).Caption, ink, r, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            _all.Add((button, r, name));
            x += w;
        }
        return width - 3 * w;
    }

    /// <summary>
    /// Call after base.WndProc: leaves the title bar's parts to the window ("transparent" makes Windows ask it instead).
    /// </summary>
    public static void PassToWindow(ref Message m, Control control, ITitleBar row)
    {
        if (m.Msg != 0x84 /* WM_NCHITTEST */ || row.TitleBar is not { } bar || m.Result != 1 /* HTCLIENT */) return;
        var p = control.PointToClient(new Point((short)(m.LParam & 0xFFFF), (short)((m.LParam >> 16) & 0xFFFF)));
        bool edge = !bar.Maximized && p.Y < 8 * control.DeviceDpi / 96;
        if (edge || row.TitleBarButtonAt(p) != null || row.IsTitleBar(p)) m.Result = -1; // HTTRANSPARENT
    }
}

/// <summary>A title bar for windows made of ordinary controls: the app's icon, the window's name and its buttons.</summary>
sealed class TitleStrip : Control, ITitleBar
{
    readonly TitleBarButtons _buttons = new();
    readonly Control _rail;
    TitleBarState? _state = new();

    /// <param name="rail">The sidebar below, whose colour the row takes on above it.</param>
    public TitleStrip(string title, Control rail)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        Text = title;
        _rail = rail;
        Dock = DockStyle.Top;
        Height = TitleBarButtons.RowHeight;
    }

    /// <summary>Carries out a button used through a screen reader; the mouse goes to the window.</summary>
    public event Action<TitleBarButton>? Pressed;

    public TitleBarState? TitleBar
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            Invalidate();
        }
    }

    public TitleBarButton? TitleBarButtonAt(Point p) => _buttons.At(p);
    public bool IsTitleBar(Point p) => ClientRectangle.Contains(p) && _buttons.At(p) == null;

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        TitleBarButtons.PassToWindow(ref m, this, this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        using (var rail = new SolidBrush(Theme.Rail)) g.FillRectangle(rail, 0, 0, _rail.Width, Height);
        int size = Ui.S(this, 18), x = Ui.S(this, 16);
        Gfx.Logo(g, new Rectangle(x, (Height - size) / 2, size, size));
        Gfx.Text(g, Text, Ui.Fonts(this).Body, _state!.Active ? Theme.Text : Theme.TextFaint,
                 new Rectangle(x + size + Ui.S(this, 10), 0, Width, Height), TextFormatFlags.VerticalCenter);
        _buttons.Draw(g, _state, Width, DeviceDpi, Theme.Text, Theme.TextFaint);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new Accessible(this);

    sealed class Accessible(TitleStrip owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleRole Role => AccessibleRole.TitleBar;
        public override int GetChildCount() => owner._buttons.All.Count;
        public override AccessibleObject? GetChild(int index) => index >= 0 && index < GetChildCount() ? new Item(owner, index, this) : null;

        sealed class Item(TitleStrip strip, int index, AccessibleObject parent) : AccessibleObject
        {
            public override string? Name => strip._buttons.All[index].Name;
            public override AccessibleRole Role => AccessibleRole.PushButton;
            public override AccessibleObject? Parent => parent;
            public override Rectangle Bounds => strip.RectangleToScreen(strip._buttons.All[index].Rect);
            public override string DefaultAction => "Press";
            public override void DoDefaultAction() => strip.Pressed?.Invoke(strip._buttons.All[index].Button);
        }
    }
}
