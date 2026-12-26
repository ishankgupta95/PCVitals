using LibreHardwareMonitor.Hardware;
using Xunit;

namespace PCVitals.Tests;

/// <summary>Driver version, PCI Express link and network link speed.</summary>
public class DetailsTests
{
    [Theory]
    [InlineData(0x10DEu, "32.0.16.2147", null, "621.47")]
    [InlineData(0x10DEu, "31.0.15.3623", null, "536.23")]
    [InlineData(0x10DEu, "27.21.14.5671", null, "456.71")]
    [InlineData(0x10DEu, "32.0.16.47", null, "600.47")]              // Windows drops leading zeros
    [InlineData(0x10DEu, "unexpected", null, "unexpected")]
    [InlineData(0x1002u, "32.0.21030.2001", "25.10.2", "25.10.2")]   // AMD's own version
    [InlineData(0x1002u, "32.0.21030.2001", null, "32.0.21030.2001")] // driver installed by Windows Update
    [InlineData(0x8086u, "32.0.101.6078", null, "32.0.101.6078")]
    public void Driver_versions_read_as_the_vendor_writes_them(uint vendor, string windows, string? radeon, string expected) =>
        Assert.Equal(expected, GpuDetails.VendorVersion(vendor, windows, radeon));

    [Fact]
    public void Driver_text_has_the_date_when_known()
    {
        Assert.Equal("621.47 (28 Nov 2026)", new GpuDetails("621.47", new DateTime(2026, 11, 28), null).DriverText);
        Assert.Equal("621.47", new GpuDetails("621.47", null, null).DriverText);
        Assert.Null(new GpuDetails(null, new DateTime(2026, 11, 28), null).DriverText);
    }

    [Fact]
    public void Pcie_link_at_full_speed_says_only_that()
    {
        var link = new PcieLink(5, 16, 5, 16);
        Assert.Equal("5.0 ×16", link.Current);
        Assert.Null(link.CardSupports);
        Assert.Equal("5.0 ×16", link.WithLive(5, 16).Current);
    }

    [Fact]
    public void An_idle_link_shows_the_momentary_speed_too()
    {
        var idle = new PcieLink(5, 16, 5, 16).WithLive(2, 16);
        Assert.Equal("5.0 ×16 (now 2.0)", idle.Current);
        Assert.Equal("4.0 ×16 (now 1.1 ×8)", new PcieLink(4, 16, 4, 16).WithLive(1, 8).Current);
        Assert.Null(idle.CardSupports);                             // idling is not a slot problem
        Assert.Equal("5.0 ×16", idle.WithLive(0, 0).Current);       // dashboard closed: no live reading
    }

    [Fact]
    public void A_slower_slot_shows_what_the_card_supports()
    {
        Assert.Equal("5.0 ×16", new PcieLink(4, 8, 5, 16).CardSupports);
        Assert.Equal("4.0 ×16", new PcieLink(4, 8, 4, 16).CardSupports);
        Assert.Equal("1.1 ×4", new PcieLink(1, 4, 1, 4).Current);
    }

    [Fact]
    public void A_link_recorded_while_slow_is_corrected_by_a_faster_live_one() =>
        Assert.Equal("4.0 ×16", new PcieLink(1, 16, 4, 16).WithLive(4, 16).Current);

    [Fact]
    public void Feed_lines_carry_the_live_link()
    {
        var r = NvmlFeed.ParseLine("NVIDIA GeForce RTX 5080\t10\t20\t45500\t2\t16");
        Assert.Equal("NVIDIA GeForce RTX 5080", r!.Value.Key);
        Assert.Equal((45.5f, 10240f, 20480f, 2, 16), (r.Value.Reading.Watts, r.Value.Reading.RxBytes, r.Value.Reading.TxBytes, r.Value.Reading.PcieGen, r.Value.Reading.PcieWidth));
        Assert.Null(NvmlFeed.ParseLine("half a line\t1"));
        Assert.Null(NvmlFeed.ParseLine(null));
    }

    static Snapshot SnapshotOf(bool integrated = false, GpuDetails? details = null, params NetworkLink[] links)
    {
        SensorReading S(string hw, string name, SensorType type, float v) => new($"{hw}/{name}", name, type, v, v, v);
        var gpu = new HardwareReading("/gpu/0", "Test GPU", HardwareType.GpuNvidia, new[] { S("/gpu/0", "GPU Core", SensorType.Load, 5) });
        var nic = new HardwareReading("/nic/0", "Ethernet", HardwareType.Network,
                                      new[] { S("/nic/0", "Download Speed", SensorType.Throughput, 10), S("/nic/0", "Data Downloaded", SensorType.Data, 1) });
        var all = new[] { gpu, nic };
        var summary = HardwareService.Summarize(all, null, new Dictionary<string, DriveDetails>(), new Dictionary<string, bool?> { ["/gpu/0"] = integrated },
                                                new HashSet<string>(), gpuDetails: new Dictionary<string, GpuDetails?> { ["/gpu/0"] = details }, links: links);
        return new Snapshot(DateTime.Now, all, summary, new Dictionary<string, float[]>(), all);
    }

    static string? Row(ItemView? v, string label) => v?.Rows.FirstOrDefault(r => r.Label == label)?.Value;

    [Fact]
    public void The_gpu_page_lists_driver_and_link()
    {
        var view = Vitals.Build(WidgetKind.Gpu, null, SnapshotOf(details: new GpuDetails("621.47", null, new PcieLink(4, 16, 5, 16))));
        Assert.Equal("621.47", Row(view, "Driver"));
        Assert.Equal("4.0 ×16", Row(view, "PCIe link"));
        Assert.Equal("5.0 ×16", Row(view, "PCIe the card supports"));
    }

    [Fact]
    public void Unknown_details_add_no_rows()
    {
        var view = Vitals.Build(WidgetKind.Gpu, null, SnapshotOf());
        Assert.Null(Row(view, "Driver"));
        Assert.Null(Row(view, "PCIe link"));
    }

    [Fact]
    public void Wired_link_speed_is_on_the_network_page()
    {
        var one = Vitals.Build(WidgetKind.Network, null, SnapshotOf(links: new NetworkLink("/nic/0", "Ethernet", 1_000_000_000, 1_000_000_000)));
        Assert.Equal("1 Gbps", Row(one, "Link speed"));
        var two = Vitals.Build(WidgetKind.Network, null, SnapshotOf(links: new[]
        {
            new NetworkLink("/nic/0", "Ethernet", 2_500_000_000, 2_500_000_000), new NetworkLink("/nic/1", "Ethernet 2", 100_000_000, 100_000_000),
        }));
        Assert.Equal("2.5 Gbps", Row(two, "Link speed · Ethernet"));
        Assert.Equal("100 Mbps", Row(two, "Link speed · Ethernet 2"));
    }

    [Fact]
    public void Uneven_links_show_both_directions() =>
        Assert.Equal("↓ 1.2 Gbps  ↑ 866.7 Mbps", new NetworkLink("", "", 1_200_000_000, 866_700_000).Text);

    [Fact]
    public void The_interface_is_found_in_the_device_id()
    {
        Assert.Equal(Guid.Parse("7FD493BD-3F1F-4CA4-8DFD-978F79598FB1"), NetworkLinks.InterfaceOf("/nic/%7B7FD493BD-3F1F-4CA4-8DFD-978F79598FB1%7D"));
        Assert.Null(NetworkLinks.InterfaceOf("/nic/0"));
    }

    /// <summary>The offsets into Windows' MIB_IF_ROW2, checked against .NET's own reading of this PC's adapters.</summary>
    [Fact]
    public void Link_rows_agree_with_dotnet()
    {
        foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!Guid.TryParse(n.Id, out var guid) || NetworkLinks.Row(guid) is not { } row) continue;
            bool up = n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up;
            Assert.Equal(up, row.Up);
            Assert.Equal(n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211, row.Wifi);
            // Wi-Fi rates move from second to second; the size is enough to show the offset is right.
            if (up && n.Speed > 0) Assert.InRange((double)row.Transmit, n.Speed / 20.0, n.Speed * 20.0);
        }
    }
}

public class ShutdownLogTests
{
    static readonly DateTime Boot = new(2026, 10, 9, 20, 43, 50);

    static ShutdownLog.Entry Event(int id, DateTime time, params (string Key, string Value)[] data) => new(id, time, data.ToDictionary(d => d.Key, d => d.Value));

    // The 6008 event of a real unexpected shutdown on 8 October 2026 at 21:26:46.
    const string DownAt = "EA070A000400080015001A002E006201EA070A00040008000F0038002E006201600900003C000000010000006009000001000000B00400000100000000000000";

    [Fact]
    public void An_empty_log_is_clean()
    {
        var r = ShutdownLog.Find(Array.Empty<ShutdownLog.Entry>(), Boot);
        Assert.Null(r.Error);
        Assert.Equal("None in the Windows log", r.Text);
    }

    [Fact]
    public void A_power_loss_has_the_time_it_happened_not_the_next_start()
    {
        var error = ShutdownLog.Find(new[]
        {
            Event(6008, Boot.AddSeconds(23), ("Binary", DownAt)),
            Event(41, Boot.AddSeconds(13), ("BugcheckCode", "0"), ("SleepInProgress", "0"), ("PowerButtonTimestamp", "0"), ("ConnectedStandbyInProgress", "false")),
        }, Boot).Error!;
        Assert.Equal(new DateTime(2026, 10, 8, 21, 26, 46), error.Time);
        Assert.Null(error.StopCode);
        Assert.True(error.WasLast);
        Assert.Equal("8 Oct 2026, 21:26  ·  Lost power, was reset or froze (no error code)", error.Text);
    }

    [Theory]
    [InlineData("PowerButtonTimestamp", "134336143097455163", "power button")]
    [InlineData("LongPowerButtonPressDetected", "true", "power button")]
    [InlineData("SleepInProgress", "6", "asleep")]
    [InlineData("ConnectedStandbyInProgress", "true", "asleep")]
    public void Other_causes_are_told_apart(string field, string value, string expected) =>
        Assert.Contains(expected, ShutdownLog.Find(new[] { Event(41, Boot, ("BugcheckCode", "0"), (field, value)) }, Boot).Error!.Reason);

    [Fact]
    public void Blue_screens_are_named()
    {
        var error = ShutdownLog.Find(new[] { Event(41, Boot, ("BugcheckCode", "307")) }, Boot).Error!;
        Assert.Equal((uint?)0x133, error.StopCode);
        Assert.Equal("Blue screen 0x133 DPC_WATCHDOG_VIOLATION", error.Reason);
        Assert.Equal("Blue screen 0xABCD", ShutdownLog.Find(new[] { Event(41, Boot, ("BugcheckCode", "43981")) }, Boot).Error!.Reason);
    }

    [Fact]
    public void The_code_can_come_from_the_blue_screen_report()
    {
        var error = ShutdownLog.Find(new[]
        {
            Event(1001, Boot.AddMinutes(3), ("param1", "0x0000009f (0x0000000000000003, 0xffffd003f8efb060)")),
            Event(41, Boot, ("BugcheckCode", "0")),
        }, Boot).Error!;
        Assert.Equal("Blue screen 0x9F DRIVER_POWER_STATE_FAILURE", error.Reason);
    }

    [Fact]
    public void Only_the_newest_crash_counts_and_a_clean_start_since_is_noticed()
    {
        var error = ShutdownLog.Find(new[]
        {
            Event(41, Boot.AddDays(-9), ("BugcheckCode", "307")),
            Event(41, Boot.AddDays(-2), ("BugcheckCode", "0")),
        }, Boot).Error!;
        Assert.Null(error.StopCode);
        Assert.False(error.WasLast);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense, but long enough to be read as hex digits")]
    [InlineData("00000000000000000000000000000000")]
    public void A_damaged_time_is_ignored(string? hex) => Assert.Null(ShutdownLog.DownTime(hex));

    [Fact]
    public void Event_fields_are_read_by_name_position_and_binary()
    {
        var fields = ShutdownLog.Fields("""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System/><EventData>
            <Data Name="BugcheckCode">0</Data><Data>second</Data><Binary>EA07</Binary></EventData></Event>
            """);
        Assert.Equal(("0", "second", "EA07"), (fields["BugcheckCode"], fields["1"], fields["Binary"]));
        Assert.Empty(ShutdownLog.Fields("<Event/>"));
    }
}

public class DashTextTests : IDisposable
{
    public void Dispose()
    {
        DashText.Apply(new AppSettings());
        Theme.Apply(ThemeMode.Dark);
    }

    [Fact]
    public void Defaults_follow_the_theme()
    {
        foreach (var mode in new[] { ThemeMode.Dark, ThemeMode.Light, ThemeMode.Amoled })
        {
            Theme.Apply(mode);
            DashText.Apply(new AppSettings());
            Assert.Equal((Theme.Text, Theme.TextDim, Theme.TextFaint), (DashText.Text, DashText.TextDim, DashText.TextFaint));
        }
        Assert.Same(UiFonts.For(96), DashText.Fonts(96));
    }

    [Fact]
    public void Size_changes_the_text_and_not_the_layout()
    {
        DashText.Apply(new AppSettings { DashboardTextScale = 150 });
        Assert.Same(UiFonts.For(144), DashText.Fonts(96));
        // A 26 px row keeps its height until its text has outgrown it.
        Assert.Equal((26, 27, 54), (DashText.Fit(26, 17, 96), DashText.Fit(26, 18, 96), DashText.Fit(26, 18, 192)));
        DashText.Apply(new AppSettings { DashboardTextScale = 90 });
        Assert.Equal(26, DashText.Fit(26, 18, 96));
        DashText.Apply(new AppSettings { DashboardTextScale = 5000 });
        Assert.Equal(200, DashText.ScalePercent);
        DashText.Apply(new AppSettings { DashboardTextScale = 0 });
        Assert.Equal(90, DashText.ScalePercent);
    }

    [Fact]
    public void Chosen_colours_apply_and_captions_follow_the_secondary_one()
    {
        Theme.Apply(ThemeMode.Dark);
        DashText.Apply(new AppSettings { DashboardTextColor = "#FFE9B0", DashboardDimTextColor = "#D0D6E4" });
        Assert.Equal(Color.FromArgb(0xFF, 0xE9, 0xB0), DashText.Text);
        Assert.Equal(Color.FromArgb(0xD0, 0xD6, 0xE4), DashText.TextDim);
        Assert.True(DashText.Contrast(DashText.TextFaint, Theme.Surface) > DashText.Contrast(Theme.TextFaint, Theme.Surface));
    }

    [Fact]
    public void A_colour_that_would_vanish_falls_back_to_the_theme()
    {
        DashText.Apply(new AppSettings { DashboardTextColor = "#FFFFFF" });
        Theme.Apply(ThemeMode.Dark);
        Assert.Equal(Color.White.ToArgb(), DashText.Text.ToArgb());
        Theme.Apply(ThemeMode.Light); // white on white cards
        Assert.Equal(Theme.Text, DashText.Text);
        DashText.Apply(new AppSettings { DashboardTextColor = "not a colour" });
        Assert.Equal(Theme.Text, DashText.Text);
    }

    [Fact]
    public void Contrast_is_the_wcag_ratio()
    {
        Assert.Equal(21, DashText.Contrast(Color.Black, Color.White), 1);
        Assert.Equal(1, DashText.Contrast(Color.Red, Color.Red), 3);
    }

    [Fact]
    public void Fonts_change_family_but_not_the_icons_and_missing_ones_fall_back()
    {
        var verdana = UiFonts.For(96, "Verdana");
        Assert.Equal(("Verdana", FontStyle.Bold), (verdana.Big.Name, verdana.Big.Style)); // no semibold face
        Assert.Equal(UiFonts.For(96).Icon.Name, verdana.Icon.Name);
        Assert.Same(UiFonts.For(96), UiFonts.For(96, "No Such Font 123"));
        Assert.Equal("Segoe UI Semibold", UiFonts.For(96).Big.Name);
    }

    [Theory]
    [InlineData(100, 600, 1000, 100)]  // normal size
    [InlineData(150, 600, 1000, 150)]  // larger, fits
    [InlineData(200, 600, 1000, 165)]  // larger, reduced to fit
    [InlineData(200, 1200, 1000, 100)] // never below normal
    [InlineData(90, 1200, 1000, 90)]   // smaller by choice
    public void Hover_cards_stay_on_the_screen(int wanted, int height, int available, int expected) =>
        Assert.Equal(expected, HoverCard.FitPercent(wanted, available, percent => height * percent / 100));
}
