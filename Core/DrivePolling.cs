using System.Reflection;
using System.Runtime.InteropServices;
using DiskInfoToolkit.Enums.Interop;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Storage;
using Microsoft.Win32.SafeHandles;

namespace PCVitals.Core;

/// <summary>
/// Reads hard drives and USB drives without keeping them busy or awake (poll thread only).
/// A full update asks the drive itself for its SMART data, and for USB drives the library first reads a sector to wake
/// them: once a second with the dashboard open, that kept external drives permanently active. So these drives are read
/// in full at most once a minute, and in between only the activity counters Windows keeps in memory are read. Internal
/// SSDs don't spin or sleep like that and are read in full every time.
/// (DiskInfoToolkit 1.1.3 can switch the wake-up read off, but its BlackSharp.Core 1.0.10 lacks a type that
/// LibreHardwareMonitor 0.9.6 needs, so no drive would load.)
/// </summary>
internal sealed class DrivePolling
{
    public const int SmartEveryMs = 60_000;

    static readonly MethodInfo? ActivityMethod = typeof(StorageDevice).GetMethod("UpdatePerformanceSensors", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>False when a library update moved the counters; read and write rates then only update once a minute.</summary>
    public static bool ActivityAvailable => ActivityMethod != null;

    /// <summary>When a gentle drive was last read in full, and whether anything else has used it since.</summary>
    internal sealed class State
    {
        long _lastSmart;
        bool _used, _ownRead;

        public bool Due(long now, bool watched, Func<bool> asleep) => SmartDue(now - _lastSmart, watched, _used, asleep);

        public void ReadInFull(long now)
        {
            _lastSmart = now;
            _used = false;
            _ownRead = true;
        }

        /// <summary>
        /// Notes the traffic since the previous reading. The first one after a full read includes that read itself, which
        /// must not count as use, or an idle drive would be read (and woken) every minute for ever.
        /// </summary>
        public void Activity(bool traffic)
        {
            _used |= traffic && !_ownRead;
            _ownRead = false;
        }
    }

    readonly System.Runtime.CompilerServices.ConditionalWeakTable<StorageDevice, State> _states = new();

    /// <summary>Drives that spin or sit behind a USB bridge.</summary>
    internal static bool IsGentle(bool nvme, bool ssd, bool usb) => usb || (!nvme && !ssd);

    /// <summary>
    /// Whether to ask a gentle drive for its SMART data now: once a minute, while its readings are on screen (or alerted
    /// on) or it has been used since the last time. An unwatched idle drive is left alone so it can spin down, and one
    /// that is powered down is never asked.
    /// </summary>
    internal static bool SmartDue(long sinceLastMs, bool watched, bool usedSince, Func<bool> asleep) =>
        sinceLastMs >= SmartEveryMs && (watched || usedSince) && !asleep();

    /// <summary>
    /// True when the caller should update the drive in full. Otherwise its activity counters have been updated here.
    /// </summary>
    public bool NeedsFullUpdate(IHardware hw, bool first, bool watched)
    {
        if (hw is not StorageDevice { Storage: { } storage } drive) return true;
        if (!IsGentle(storage.IsNVMe, storage.IsSSD, storage.BusType == StorageBusType.BusTypeUsb)) return true;

        var state = _states.GetOrCreateValue(drive);
        long now = Environment.TickCount64;
        if (first || state.Due(now, watched, () => IsPoweredDown(storage.PhysicalPath)))
        {
            state.ReadInFull(now);
            return true;
        }
        if (ActivityMethod == null)
        {
            HardwareService.LogOnce("drive-activity", "Drive activity counters unavailable (LibreHardwareMonitor internals changed?); hard drive and USB drive rates update once a minute.");
            return false;
        }
        ActivityMethod.Invoke(drive, null);
        state.Activity(drive.Sensors.Any(s => s.SensorType == SensorType.Throughput && s.Value > 0));
        return false;
    }

    /// <summary>Whether Windows has powered the drive down. Opened without read or write access, so asking doesn't wake it.</summary>
    static bool IsPoweredDown(string path)
    {
        using var handle = CreateFile(path, 0, 3 /* share read + write */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        return !handle.IsInvalid && GetDevicePowerState(handle, out bool on) && !on;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDevicePowerState(SafeFileHandle device, [MarshalAs(UnmanagedType.Bool)] out bool on);
}
