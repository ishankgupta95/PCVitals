using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PCVitals;

/// <summary>
/// Makes sure a start by hand always puts something on screen: whether to open the dashboard, a window while the
/// administrator prompt is unanswered, and a message when the app hangs before its own window is up.
/// </summary>
static class Startup
{
    /// <summary>Start quietly, on the taskbar and in the tray only.</summary>
    public const string BackgroundArg = "--background";
    /// <summary>Started by hand; passed on when PC Vitals restarts itself as administrator.</summary>
    public const string OpenArg = "--open";

    /// <summary>
    /// Quiet when asked to be, or when Task Scheduler started us ("Start with Windows"; its task passes no argument, and
    /// tasks made by earlier versions must keep working). Everything else is someone starting the app to see it.
    /// </summary>
    internal static bool IsQuiet(string[] args, bool byScheduler) =>
        args.Contains(BackgroundArg) || (!args.Contains(OpenArg) && byScheduler);

    /// <summary>
    /// Whether the process that started this one is the Task Scheduler service. Compared by process id: other services
    /// run in a svchost.exe too, and Windows starts apps the user clicked through some of them.
    /// </summary>
    public static bool StartedByScheduler() => ParentId() is { } parent && parent != 0 && parent == ServiceProcessId("Schedule");

    internal static int? ParentId()
    {
        using var me = Process.GetCurrentProcess();
        var info = new PROCESS_BASIC_INFORMATION();
        return NtQueryInformationProcess(me.Handle, 0, ref info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0
            ? (int)info.InheritedFromUniqueProcessId : null;
    }

    /// <summary>The process a Windows service runs in, or null if it isn't running or can't be asked.</summary>
    internal static int? ServiceProcessId(string service)
    {
        var manager = OpenSCManager(null, null, 1 /* SC_MANAGER_CONNECT */);
        if (manager == IntPtr.Zero) return null;
        var handle = OpenService(manager, service, 4 /* SERVICE_QUERY_STATUS */);
        try
        {
            var status = new int[9]; // SERVICE_STATUS_PROCESS; the process id is the eighth field
            return handle != IntPtr.Zero && QueryServiceStatusEx(handle, 0, status, 36, out _) && status[7] != 0 ? status[7] : null;
        }
        finally
        {
            if (handle != IntPtr.Zero) CloseServiceHandle(handle);
            CloseServiceHandle(manager);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode)]
    static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode)]
    static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll")]
    static extern bool QueryServiceStatusEx(IntPtr service, int level, [Out] int[] status, int size, out int needed);

    [DllImport("advapi32.dll")]
    static extern bool CloseServiceHandle(IntPtr handle);

    // ---- Another copy that is already running ------------------------------------------------

    /// <summary>Other PC Vitals processes of this Windows session.</summary>
    static List<Process> Others()
    {
        using var me = Process.GetCurrentProcess();
        return Process.GetProcessesByName(me.ProcessName).Where(p => p.Id != me.Id && p.SessionId == me.SessionId).ToList();
    }

    /// <summary>The version of a running copy that isn't this one's, or null if they are all the same (or can't be read).</summary>
    public static string? OtherVersionRunning()
    {
        string? found = null;
        foreach (var p in Others())
            using (p)
                if (PathOf(p.Id) is { } path && VersionOf(path) is { } v && v != VersionOf(Environment.ProcessPath!)) found ??= v;
        return found;
    }

    static string? VersionOf(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path) is { FileMajorPart: var a, FileMinorPart: var b, FileBuildPart: var c } ? $"{a}.{b}.{c}" : null; }
        catch (FileNotFoundException) { return null; }
    }

    /// <summary>Process.MainModule can't read an elevated process from a normal one; this can.</summary>
    static string? PathOf(int pid)
    {
        var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            int length = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Ends copies that didn't exit when asked to.</summary>
    public static void EndOthers()
    {
        foreach (var p in Others())
            using (p)
            {
                try
                {
                    p.Kill();
                    Program.Log($"Ended a PC Vitals that didn't exit when asked (process {p.Id}).");
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Program.Log($"Couldn't end process {p.Id}: {ex.Message}");
                }
            }
    }

    [DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process, uint flags, [Out] char[] path, ref int length);

    /// <summary>
    /// Lets Explorer tell an elevated PC Vitals that the taskbar was created again (after Explorer restarts), which
    /// Windows blocks by default. NotifyIcon needs that message to put the tray icon back.
    /// </summary>
    public static void AllowTaskbarCreated() => ChangeWindowMessageFilter(RegisterWindowMessage("TaskbarCreated"), 1 /* MSGFLT_ADD */);

    [DllImport("user32.dll")]
    static extern bool ChangeWindowMessageFilter(uint message, uint flag);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref PROCESS_BASIC_INFORMATION info, int size, out int returned);

    /// <summary>
    /// Runs <paramref name="elevate"/> (it blocks until the administrator prompt is answered). The prompt can wait
    /// behind other windows or never come; after <paramref name="patience"/> a window says so and offers to go on
    /// without. Returns its result, or false when the user went on without.
    /// </summary>
    public static bool Elevate(Func<bool> elevate, TimeSpan patience)
    {
        bool result = false;
        var worker = new Thread(() => result = elevate()) { IsBackground = true, Name = "Administrator prompt" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (worker.Join(patience)) return result;

        Program.Log("The administrator prompt is still unanswered.");
        using var form = new Form
        {
            Text = "PC Vitals", Icon = TrayIconRenderer.AppIcon, StartPosition = FormStartPosition.CenterScreen, AutoScaleMode = AutoScaleMode.Dpi,
            AutoScaleDimensions = new SizeF(96, 96), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            ClientSize = new Size(440, 150), Font = new Font("Segoe UI", 9.5f),
        };
        var text = new Label
        {
            Text = "Waiting for you to answer the Windows administrator prompt. If you can't see it, look for a flashing shield on the taskbar.\n\n" +
                   "Without it PC Vitals still works, but can't read CPU temperature and power, fans or drives.",
            Location = new Point(16, 14), Size = new Size(408, 90),
        };
        var skip = new Button { Text = "Continue without", Location = new Point(284, 108), Size = new Size(140, 30), DialogResult = DialogResult.Cancel };
        form.Controls.Add(text);
        form.Controls.Add(skip);
        form.CancelButton = skip;
        using var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (_, _) => { if (!worker.IsAlive) form.Close(); };
        timer.Start();
        form.ShowDialog();
        return !worker.IsAlive && result;
    }

    static readonly ManualResetEventSlim Up = new(false);
    static volatile string _step = "starting";

    /// <summary>Notes what the UI thread is about to do, for the message if it never comes back.</summary>
    public static void Step(string step) => _step = step;

    /// <summary>The UI is up and handling messages.</summary>
    public static void Done() => Up.Set();

    /// <summary>Unless <see cref="Done"/> is called within <paramref name="limit"/>, logs where the start hangs and shows it.</summary>
    public static void Watch(TimeSpan limit) =>
        new Thread(() =>
        {
            if (Up.Wait(limit)) return;
            var step = _step;
            Program.Log($"The window isn't up after {limit.TotalSeconds:0} s (stuck at: {step}).");
            // A plain message box on this thread: the UI thread is the one that's stuck.
            MessageBoxW(IntPtr.Zero, $"PC Vitals is having trouble starting (stuck at: {step}).\n\nIf nothing appears, please report it and attach this file:\n{Program.LogPath}",
                        "PC Vitals", 0x30 /* MB_ICONWARNING */ | 0x10000 /* MB_SETFOREGROUND */);
        }) { IsBackground = true, Name = "Start watchdog" }.Start();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
