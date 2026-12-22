using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PCVitals.Core;

/// <summary>What a connected wired (or USB, mobile…) adapter negotiated, in bits per second. Wi-Fi has <see cref="WifiStatus"/>.</summary>
public sealed record NetworkLink(string HardwareId, string Name, long ReceiveBps, long TransmitBps)
{
    /// <summary>"1 Gbps", "2.5 Gbps", "100 Mbps"; both directions when they differ.</summary>
    public string Text => ReceiveBps == TransmitBps ? Format(ReceiveBps) : $"↓ {Format(ReceiveBps)}  ↑ {Format(TransmitBps)}";

    internal static string Format(long bps) => bps >= 1_000_000_000 ? $"{bps / 1e9:0.##} Gbps" : $"{bps / 1e6:0.#} Mbps";
}

/// <summary>Reads the link speed Windows has for an adapter: one small local query each, no network traffic.</summary>
static class NetworkLinks
{
    static readonly Regex Id = new("[0-9A-F]{8}(-[0-9A-F]{4}){3}-[0-9A-F]{12}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The interface GUID in a LibreHardwareMonitor network device id ("/nic/%7B…%7D").</summary>
    internal static Guid? InterfaceOf(string hardwareId) => Id.Match(hardwareId) is { Success: true } m ? Guid.Parse(m.Value) : null;

    /// <summary>The adapter's link, or null when it is down, Wi-Fi, or not real hardware (VPN, virtual switch).</summary>
    public static NetworkLink? Read(string hardwareId, string name)
    {
        if (InterfaceOf(hardwareId) is not { } guid || Row(guid) is not { } row) return null;
        return row is { Up: true, Hardware: true, Wifi: false } && Known(row.Receive) && Known(row.Transmit)
            ? new NetworkLink(hardwareId, name, (long)row.Receive, (long)row.Transmit) : null;
    }

    /// <summary>Drivers that don't know report 0 or all ones.</summary>
    static bool Known(ulong bps) => bps is > 0 and < 10_000_000_000_000;

    internal readonly record struct IfRow(bool Up, bool Hardware, bool Wifi, ulong Receive, ulong Transmit);

    internal static unsafe IfRow? Row(Guid guid)
    {
        // MIB_IF_ROW2, 1352 bytes; the fields used here by offset.
        const int Size = 1352, Type = 1128, Flags = 1152, OperStatus = 1156, TransmitLinkSpeed = 1192, ReceiveLinkSpeed = 1200;
        var row = stackalloc ulong[Size / sizeof(ulong)];
        new Span<ulong>(row, Size / sizeof(ulong)).Clear();
        if (ConvertInterfaceGuidToLuid(guid, out row[0]) != 0 || GetIfEntry2(row) != 0) return null;
        var b = (byte*)row;
        return new IfRow(*(int*)(b + OperStatus) == 1, (b[Flags] & 1) != 0, *(int*)(b + Type) == 71 /* IEEE 802.11 */,
                         *(ulong*)(b + ReceiveLinkSpeed), *(ulong*)(b + TransmitLinkSpeed));
    }

    [DllImport("iphlpapi.dll")]
    static extern int ConvertInterfaceGuidToLuid(in Guid guid, out ulong luid);

    [DllImport("iphlpapi.dll")]
    static extern unsafe int GetIfEntry2(ulong* row);
}
