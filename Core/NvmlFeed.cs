using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PCVitals.Core;

/// <summary>
/// Streams NVML readings (PCIe throughput and link, exact board power) from a helper process while the
/// dashboard is open. NVML commits ~20 MB on init and never releases it, so keeping it in a
/// short-lived child means the tray app's memory drops back as soon as the dashboard closes.
/// </summary>
sealed class NvmlFeed
{
    /// <param name="PcieGen">PCI Express generation right now (0 if the card doesn't say); drops when idle.</param>
    public readonly record struct Reading(float Watts, float RxBytes, float TxBytes, int PcieGen = 0, int PcieWidth = 0);

    readonly Dictionary<string, Reading> _latest = new();
    Process? _child;
    /// <summary>Counts helpers, so a late line from one that was stopped isn't taken for the current one's.</summary>
    int _generation;
    long _startedAt, _retryAt;
    int _quickExits;
    /// <summary>The clock and the helper's command line; swapped by the tests.</summary>
    internal Func<long> Now = () => Environment.TickCount64;
    internal Func<ProcessStartInfo> Command = () => new ProcessStartInfo(Environment.ProcessPath!, $"--nvml-feed {Environment.ProcessId}");
    internal int Starts { get; private set; }

    public bool TryGet(string gpuName, out Reading reading)
    {
        lock (_latest) return _latest.TryGetValue(gpuName, out reading);
    }

    public void SetWanted(bool wanted, bool hasNvidia)
    {
        if (!wanted)
        {
            if (_child != null) Stop();
            return;
        }
        if (_child is { HasExited: false }) return;
        if (_child != null)
        {
            // It ended by itself. Without a working NVML it does so at once, every time: wait longer and longer (up to
            // ten minutes) before trying again, instead of starting a process at every refresh.
            long now = Now();
            _quickExits = now - _startedAt < 60_000 ? _quickExits + 1 : 0;
            _retryAt = now + Math.Min(600_000, 5_000L << Math.Min(_quickExits, 7));
            Stop();
        }
        if (hasNvidia && Now() >= _retryAt) Start();
    }

    void Start()
    {
        int generation;
        lock (_latest)
        {
            _latest.Clear();
            generation = ++_generation;
        }
        _startedAt = Now();
        Starts++;
        try
        {
            var info = Command();
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            var p = new Process { StartInfo = info };
            p.OutputDataReceived += (_, e) => Parse(e.Data, generation);
            p.Start();
            p.BeginOutputReadLine();
            _child = p;
        }
        catch
        {
            _child = null;
            _retryAt = Now() + 600_000;
        }
    }

    void Stop()
    {
        try
        {
            if (_child is { HasExited: false }) _child.Kill();
        }
        catch
        {
        }
        _child?.Dispose();
        _child = null;
        lock (_latest)
        {
            _generation++;
            _latest.Clear();
        }
    }

    void Parse(string? line, int generation)
    {
        if (ParseLine(line) is not { } r) return;
        lock (_latest)
            if (generation == _generation) _latest[r.Key] = r.Reading;
    }

    internal static (string Key, Reading Reading)? ParseLine(string? line)
    {
        var parts = line?.Split('\t');
        if (parts is not { Length: 6 }) return null;
        if (!float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var rxKb) ||
            !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var txKb) ||
            !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var mw) ||
            !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gen) ||
            !int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)) return null;
        return (parts[0], new Reading(mw / 1000f, rxKb * 1024, txKb * 1024, gen, width));
    }

    /// <summary>
    /// How a card is known to the feed and to power calibration: its name, plus its PCI bus when
    /// another card has the same name. Unique names stay plain, so saved calibrations keep working.
    /// </summary>
    public static string Key(string name, uint? busWhenShared) => busWhenShared is { } bus ? $"{name} (bus {bus})" : name;

    /// <summary>The helper: "key, rx KB/s, tx KB/s, mW, PCIe generation, PCIe width" per GPU per second until the parent exits.</summary>
    public static unsafe int RunChild(int parentPid)
    {
        if (!NativeLibrary.TryLoad("nvml.dll", typeof(NvmlFeed).Assembly, DllImportSearchPath.System32, out var lib)) return 1;
        var init = (delegate* unmanaged<int>)NativeLibrary.GetExport(lib, "nvmlInit_v2");
        var count = (delegate* unmanaged<uint*, int>)NativeLibrary.GetExport(lib, "nvmlDeviceGetCount_v2");
        var byIndex = (delegate* unmanaged<uint, IntPtr*, int>)NativeLibrary.GetExport(lib, "nvmlDeviceGetHandleByIndex_v2");
        var getName = (delegate* unmanaged<IntPtr, byte*, uint, int>)NativeLibrary.GetExport(lib, "nvmlDeviceGetName");
        var pcie = (delegate* unmanaged<IntPtr, int, uint*, int>)NativeLibrary.GetExport(lib, "nvmlDeviceGetPcieThroughput");
        var power = (delegate* unmanaged<IntPtr, uint*, int>)NativeLibrary.GetExport(lib, "nvmlDeviceGetPowerUsage");
        IntPtr Optional(string name) => NativeLibrary.TryGetExport(lib, name, out var export) ? export : IntPtr.Zero;
        var linkGen = (delegate* unmanaged<IntPtr, uint*, int>)Optional("nvmlDeviceGetCurrPcieLinkGeneration");
        var linkWidth = (delegate* unmanaged<IntPtr, uint*, int>)Optional("nvmlDeviceGetCurrPcieLinkWidth");
        if (init() != 0) return 1;

        uint n = 0;
        if (count(&n) != 0) return 1;
        var devices = new List<(IntPtr Handle, string Name)>();
        var buf = stackalloc byte[96];
        for (uint i = 0; i < n; i++)
        {
            IntPtr dev;
            if (byIndex(i, &dev) != 0) continue;
            string name = getName(dev, buf, 96) == 0 ? Marshal.PtrToStringUTF8((IntPtr)buf) ?? $"GPU {i}" : $"GPU {i}";
            devices.Add((dev, name));
        }
        // Identical cards: tell them apart by PCI bus (nvmlPciInfo_t: domain at 16, bus at 20; 68 bytes).
        if (devices.GroupBy(d => d.Name).Any(g => g.Count() > 1) && NativeLibrary.TryGetExport(lib, "nvmlDeviceGetPciInfo_v3", out var pciExport))
        {
            var pciInfo = (delegate* unmanaged<IntPtr, byte*, int>)pciExport;
            var info = stackalloc byte[68];
            for (int i = 0; i < devices.Count; i++)
            {
                var (dev, name) = devices[i];
                if (devices.Count(d => d.Name == name) > 1 && pciInfo(dev, info) == 0)
                    devices[i] = (dev, Key(name, *(uint*)(info + 20)));
            }
        }

        Process? parent = null;
        try { parent = Process.GetProcessById(parentPid); } catch { return 0; }
        using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        var sw = new Stopwatch();
        while (!parent.HasExited)
        {
            sw.Restart();
            foreach (var (dev, name) in devices)
            {
                uint tx = 0, rx = 0, mw = 0, gen = 0, width = 0;
                pcie(dev, 0 /* TX */, &tx); // each call samples the bus for ~20 ms
                pcie(dev, 1 /* RX */, &rx);
                power(dev, &mw);
                if (linkGen != null && linkGen(dev, &gen) != 0) gen = 0;
                if (linkWidth != null && linkWidth(dev, &width) != 0) width = 0;
                try
                {
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name}\t{rx}\t{tx}\t{mw}\t{gen}\t{width}"));
                }
                catch (IOException)
                {
                    return 0; // parent closed the pipe
                }
            }
            Thread.Sleep(Math.Max(100, 1000 - (int)sw.ElapsedMilliseconds));
        }
        return 0;
    }
}
