using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;

namespace PCVitals.Core;

/// <summary>The most recent time Windows went down without shutting down properly.</summary>
/// <param name="Time">When it happened, as near as Windows recorded it (local time).</param>
/// <param name="StopCode">The blue screen's code; null for a power loss, reset or freeze.</param>
/// <param name="WasLast">It is what ended the previous session: the PC has not been restarted normally since.</param>
public sealed record ShutdownError(DateTime Time, string Reason, uint? StopCode, bool WasLast)
{
    public string Text => $"{Time.ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture)}  ·  {Reason}";
}

/// <summary>What <see cref="ShutdownLog"/> found; no error is good news.</summary>
public sealed record ShutdownReport(ShutdownError? Error)
{
    public static readonly ShutdownReport Clean = new((ShutdownError?)null);
    public string Text => Error?.Text ?? "None in the Windows log";
}

/// <summary>
/// Finds the last unexpected shutdown in the Windows System log: Kernel-Power 41 (restarted without shutting
/// down), EventLog 6008 (when it went down) and the blue screen report (1001). Read on demand, off the UI and
/// poll threads, only while the dashboard is showing it.
/// </summary>
public static class ShutdownLog
{
    /// <summary>One relevant event. <paramref name="Data"/> holds its fields by name, or by position ("0", "1"…) when unnamed.</summary>
    internal sealed record Entry(int Id, DateTime Time, IReadOnlyDictionary<string, string> Data);

    const string Query =
        "*[System[(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or " +
        "(Provider[@Name='EventLog'] and EventID=6008) or " +
        "(Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001)]]";

    /// <summary>Events about one crash are all written while Windows starts again.</summary>
    static readonly TimeSpan SameStart = TimeSpan.FromMinutes(10);

    const long RefreshMs = 10 * 60 * 1000;
    static ShutdownReport? _latest;
    static long _readAt = long.MinValue / 2;
    static int _busy;

    /// <summary>
    /// The report, or null until it has been read. Starts a background read when there is none or it is old
    /// (the blue screen report can arrive minutes after sign-in); <paramref name="ready"/> runs on that thread.
    /// </summary>
    public static ShutdownReport? Current(Action ready)
    {
        if (Environment.TickCount64 - Volatile.Read(ref _readAt) > RefreshMs && Interlocked.Exchange(ref _busy, 1) == 0)
            Task.Run(() =>
            {
                try
                {
                    Volatile.Write(ref _latest, Read());
                    ready();
                }
                catch (Exception ex)
                {
                    HardwareService.LogOnce("shutdown-log", "Couldn't read shutdowns from the Windows log: " + ex.Message);
                }
                finally
                {
                    Volatile.Write(ref _readAt, Environment.TickCount64);
                    Volatile.Write(ref _busy, 0);
                }
            });
        return Volatile.Read(ref _latest);
    }

    /// <summary>Reads the log now.</summary>
    public static ShutdownReport Read()
    {
        var entries = new List<Entry>();
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, Query) { ReverseDirection = true });
        // One crash writes up to three events, so the newest few are enough.
        while (entries.Count < 6 && reader.ReadEvent() is { } record)
            using (record)
                if (record.TimeCreated is { } time) entries.Add(new Entry(record.Id, time, Fields(record.ToXml())));
        return Find(entries, DateTime.Now.AddMilliseconds(-Environment.TickCount64));
    }

    internal static IReadOnlyDictionary<string, string> Fields(string eventXml)
    {
        var fields = new Dictionary<string, string>();
        var data = XDocument.Parse(eventXml).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "EventData");
        int i = 0;
        foreach (var e in data?.Elements() ?? Enumerable.Empty<XElement>())
        {
            bool binary = e.Name.LocalName == "Binary";
            fields[binary ? "Binary" : e.Attribute("Name")?.Value ?? i.ToString(CultureInfo.InvariantCulture)] = e.Value;
            if (!binary) i++;
        }
        return fields;
    }

    /// <param name="entries">Relevant events in any order.</param>
    /// <param name="booted">When Windows last started.</param>
    internal static ShutdownReport Find(IReadOnlyList<Entry> entries, DateTime booted)
    {
        if (entries.Count == 0) return ShutdownReport.Clean;
        var newest = entries.Max(e => e.Time);
        var same = entries.Where(e => newest - e.Time <= SameStart).ToList();
        IReadOnlyDictionary<string, string>? Data(int id) => same.FirstOrDefault(e => e.Id == id)?.Data;
        var power = Data(41);
        var bugcheck = Data(1001);

        var code = StopCode(power?.GetValueOrDefault("BugcheckCode"))
                   ?? StopCode(bugcheck?.GetValueOrDefault("param1") ?? bugcheck?.GetValueOrDefault("0"));
        var time = DownTime(Data(6008)?.GetValueOrDefault("Binary")) ?? same.Min(e => e.Time);
        var reason = code is { } c ? $"Blue screen {BugChecks.Describe(c)}" : Reason(power);
        return new ShutdownReport(new ShutdownError(time, reason, code, WasLast: newest >= booted.AddMinutes(-1)));
    }

    static string Reason(IReadOnlyDictionary<string, string>? power)
    {
        bool Set(string field) => power?.GetValueOrDefault(field) is { Length: > 0 } v && v != "0" && !v.Equals("false", StringComparison.OrdinalIgnoreCase);
        if (Set("PowerButtonTimestamp") || Set("LongPowerButtonPressDetected")) return "Switched off with the power button";
        if (Set("SleepInProgress") || Set("ConnectedStandbyInProgress")) return "Lost power or froze while asleep";
        return "Lost power, was reset or froze (no error code)";
    }

    /// <summary>"159", "0x0000009f" or "0x0000009f (0x3, …)"; null for none or zero.</summary>
    internal static uint? StopCode(string? text)
    {
        text = text?.Trim().Split(' ')[0];
        if (string.IsNullOrEmpty(text)) return null;
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return uint.TryParse(hex ? text[2..] : text, hex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v != 0 ? v : null;
    }

    /// <summary>Event 6008's text is localised, but its binary data starts with the local time as a SYSTEMTIME.</summary>
    internal static DateTime? DownTime(string? hex)
    {
        if (hex is not { Length: >= 32 }) return null;
        try
        {
            var b = Convert.FromHexString(hex[..32]);
            int W(int i) => BitConverter.ToUInt16(b, i * 2);
            return new DateTime(W(0), W(1), W(3), W(4), W(5), W(6), DateTimeKind.Local); // W(2) is the day of the week
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>Names of the stop codes people actually meet.</summary>
static class BugChecks
{
    static readonly Dictionary<uint, string> Names = new()
    {
        [0x01] = "APC_INDEX_MISMATCH", [0x0A] = "IRQL_NOT_LESS_OR_EQUAL", [0x18] = "REFERENCE_BY_POINTER", [0x1A] = "MEMORY_MANAGEMENT",
        [0x1E] = "KMODE_EXCEPTION_NOT_HANDLED", [0x24] = "NTFS_FILE_SYSTEM", [0x3B] = "SYSTEM_SERVICE_EXCEPTION", [0x4E] = "PFN_LIST_CORRUPT",
        [0x50] = "PAGE_FAULT_IN_NONPAGED_AREA", [0x74] = "BAD_SYSTEM_CONFIG_INFO", [0x7A] = "KERNEL_DATA_INPAGE_ERROR",
        [0x7B] = "INACCESSIBLE_BOOT_DEVICE", [0x7E] = "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED", [0x7F] = "UNEXPECTED_KERNEL_MODE_TRAP",
        [0x9C] = "MACHINE_CHECK_EXCEPTION", [0x9F] = "DRIVER_POWER_STATE_FAILURE", [0xA0] = "INTERNAL_POWER_ERROR",
        [0xBE] = "ATTEMPTED_WRITE_TO_READONLY_MEMORY", [0xC2] = "BAD_POOL_CALLER", [0xC4] = "DRIVER_VERIFIER_DETECTED_VIOLATION",
        [0xC5] = "DRIVER_CORRUPTED_EXPOOL", [0xD1] = "DRIVER_IRQL_NOT_LESS_OR_EQUAL", [0xE2] = "MANUALLY_INITIATED_CRASH",
        [0xEF] = "CRITICAL_PROCESS_DIED", [0xF4] = "CRITICAL_OBJECT_TERMINATION", [0xF7] = "DRIVER_OVERRAN_STACK_BUFFER",
        [0xFC] = "ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY", [0xFE] = "BUGCODE_USB_DRIVER", [0x101] = "CLOCK_WATCHDOG_TIMEOUT",
        [0x109] = "CRITICAL_STRUCTURE_CORRUPTION", [0x10E] = "VIDEO_MEMORY_MANAGEMENT_INTERNAL", [0x113] = "VIDEO_DXGKRNL_FATAL_ERROR",
        [0x116] = "VIDEO_TDR_FAILURE", [0x119] = "VIDEO_SCHEDULER_INTERNAL_ERROR", [0x124] = "WHEA_UNCORRECTABLE_ERROR",
        [0x133] = "DPC_WATCHDOG_VIOLATION", [0x139] = "KERNEL_SECURITY_CHECK_FAILURE", [0x13A] = "KERNEL_MODE_HEAP_CORRUPTION",
        [0x154] = "UNEXPECTED_STORE_EXCEPTION", [0x1CA] = "SYNTHETIC_WATCHDOG_TIMEOUT",
    };

    /// <summary>"0x133 DPC_WATCHDOG_VIOLATION", or just the code.</summary>
    public static string Describe(uint code) => Names.TryGetValue(code, out var name) ? $"0x{code:X} {name}" : $"0x{code:X}";
}
