using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PCVitals.Core;

/// <summary>A card's PCI Express connection: what it runs at and what the card itself could do.</summary>
/// <param name="Gen">Generation negotiated with the slot.</param>
/// <param name="NowGen">Generation this second, where known (NVIDIA, dashboard open): cards slow the link down when idle.</param>
public sealed record PcieLink(int Gen, int Width, int MaxGen, int MaxWidth, int? NowGen = null, int? NowWidth = null)
{
    static string Version(int gen) => gen == 1 ? "1.1" : $"{gen}.0";
    static string Text(int gen, int width) => $"{Version(gen)} ×{width}";

    /// <summary>"5.0 ×16", with the momentary speed when it is lower: "5.0 ×16 (now 2.0)", or "(now 2.0 ×8)" when the width drops too.</summary>
    public string Current => Text(Gen, Width) + (NowGen is { } g && NowWidth is { } w && (g < Gen || w < Width)
        ? $" (now {(w < Width ? Text(g, w) : Version(g))})" : "");

    /// <summary>What the card supports, when the slot, riser or board gives it less; else null.</summary>
    public string? CardSupports => MaxGen > Gen || MaxWidth > Width ? Text(Math.Max(MaxGen, Gen), Math.Max(MaxWidth, Width)) : null;

    /// <summary>Adds a live reading. Windows' value is from when the device started, so a faster live one corrects it.</summary>
    public PcieLink WithLive(int gen, int width) =>
        gen <= 0 || width <= 0 ? this with { NowGen = null, NowWidth = null }
            : this with { Gen = Math.Max(Gen, gen), Width = Math.Max(Width, width), NowGen = gen, NowWidth = width };
}

/// <summary>
/// Driver version and PCI Express link of a GPU, from what Windows recorded about the device. Nothing here
/// talks to the driver, so it works the same for every vendor and can't wake a sleeping card.
/// </summary>
public sealed record GpuDetails(string? Driver, DateTime? DriverDate, PcieLink? Pcie)
{
    /// <summary>"621.47 (28 Nov 2026)".</summary>
    public string? DriverText => Driver == null ? null : DriverDate is { } d ? $"{Driver} ({d.ToString("d MMM yyyy", CultureInfo.InvariantCulture)})" : Driver;

    /// <summary>
    /// The version as the vendor writes it: NVIDIA's is the last five digits of Windows' (32.0.16.2147 → 621.47),
    /// AMD keeps its own next to it, Intel uses Windows' as it is.
    /// </summary>
    internal static string? VendorVersion(uint vendor, string? windowsVersion, string? radeonVersion = null)
    {
        if (vendor == 0x1002 && !string.IsNullOrWhiteSpace(radeonVersion)) return radeonVersion.Trim();
        if (vendor != 0x10DE || windowsVersion?.Split('.') is not { Length: 4 } parts) return windowsVersion;
        var digits = parts[2] + parts[3].PadLeft(4, '0');
        return digits.Length >= 5 && digits.All(char.IsAsciiDigit) ? $"{digits[^5..^2]}.{digits[^2..]}" : windowsVersion;
    }

    static readonly Guid PciDevice = new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");  // DEVPKEY_PciDevice_*
    static readonly Guid DriverInfo = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6"); // DEVPKEY_Device_Driver{Date,Version}
    static readonly Guid Device = new("a45c254e-df1c-4efd-8020-67d146a850e0");     // DEVPKEY_Device_*

    // DEVPKEY_PciDevice_DeviceType values.
    const uint UpstreamSwitchPort = 9, DownstreamSwitchPort = 10;

    /// <summary>The display adapter on PCI bus <paramref name="bus"/>, to tell a vendor's cards apart when the device path is unknown.</summary>
    public static string? InstanceOnBus(uint vendor, uint bus, IReadOnlyList<string> displayInstances)
    {
        var matches = displayInstances.Where(i => i.Contains($"VEN_{vendor:X4}&", StringComparison.OrdinalIgnoreCase) &&
                                                  Locate(i) is { } node && UInt(node, Device, 23 /* BusNumber */) == bus).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    public static GpuDetails? Read(string instanceId, uint vendor)
    {
        if (Locate(instanceId) is not { } node) return null;
        string? radeon = null;
        if (vendor == 0x1002 && Text(node, Device, 11 /* Driver: "{class}\0001" */) is { } driverKey)
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driverKey);
            radeon = key?.GetValue("RadeonSoftwareVersion") as string;
        }
        return new GpuDetails(VendorVersion(vendor, Text(node, DriverInfo, 3), radeon), Date(node, DriverInfo, 2), Link(node, vendor));
    }

    static PcieLink? Link(uint node, uint vendor)
    {
        node = SlotSide(node, vendor);
        return UInt(node, PciDevice, 9) is { } gen and > 0 && UInt(node, PciDevice, 10) is { } width and > 0
            ? new PcieLink((int)gen, (int)width, (int)(UInt(node, PciDevice, 11) ?? gen), (int)(UInt(node, PciDevice, 12) ?? width)) : null;
    }

    /// <summary>
    /// Many Radeon and Arc cards have a PCI Express switch on the card: the GPU itself always reports the short hop
    /// to that switch. The switch's upstream port (same vendor) is the end that sits in the slot.
    /// </summary>
    static uint SlotSide(uint node, uint vendor)
    {
        var ven = $"VEN_{vendor:X4}&";
        if (Parent(node, ven) is not { } down || UInt(down, PciDevice, 1) != DownstreamSwitchPort) return node;
        return Parent(down, ven) is { } up && UInt(up, PciDevice, 1) == UpstreamSwitchPort ? up : node;
    }

    static unsafe uint? Parent(uint node, string vendor)
    {
        const int Length = 201; // MAX_DEVICE_ID_LEN + 1
        var id = stackalloc char[Length];
        if (CM_Get_Parent(out uint parent, node, 0) != 0 || CM_Get_Device_IDW(parent, id, Length, 0) != 0) return null;
        return new string(id).Contains(vendor, StringComparison.OrdinalIgnoreCase) ? parent : null;
    }

    static uint? Locate(string instanceId) => CM_Locate_DevNodeW(out uint node, instanceId, 0) == 0 ? node : null;

    static unsafe uint? UInt(uint node, Guid format, uint id)
    {
        uint value, size = sizeof(uint);
        var key = new DevPropKey { FormatId = format, PropertyId = id };
        return CM_Get_DevNode_PropertyW(node, ref key, out uint type, &value, ref size, 0) == 0 && type == 7 /* UINT32 */ ? value : null;
    }

    static unsafe DateTime? Date(uint node, Guid format, uint id)
    {
        long value;
        uint size = sizeof(long);
        var key = new DevPropKey { FormatId = format, PropertyId = id };
        if (CM_Get_DevNode_PropertyW(node, ref key, out uint type, &value, ref size, 0) != 0 || type != 16 /* FILETIME */ || value <= 0) return null;
        return DateTime.FromFileTimeUtc(value); // midnight UTC of the driver's date
    }

    static unsafe string? Text(uint node, Guid format, uint id)
    {
        const int Chars = 512;
        var buffer = stackalloc char[Chars];
        uint size = Chars * sizeof(char);
        var key = new DevPropKey { FormatId = format, PropertyId = id };
        if (CM_Get_DevNode_PropertyW(node, ref key, out uint type, buffer, ref size, 0) != 0 || type != 18 /* STRING */ || size < 2) return null;
        return new string(buffer, 0, (int)size / sizeof(char)).TrimEnd('\0');
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DevPropKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    static extern int CM_Get_Parent(out uint parent, uint node, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    static extern unsafe int CM_Get_Device_IDW(uint node, char* buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    static extern unsafe int CM_Get_DevNode_PropertyW(uint node, ref DevPropKey key, out uint type, void* buffer, ref uint size, uint flags);
}
