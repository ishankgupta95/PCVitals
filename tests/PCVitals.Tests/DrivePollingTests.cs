using Xunit;

namespace PCVitals.Tests;

public class DrivePollingTests
{
    [Theory]
    [InlineData(true, true, false, false)]   // internal NVMe
    [InlineData(false, true, false, false)]  // SATA SSD
    [InlineData(false, false, false, true)]  // internal hard drive
    [InlineData(false, false, true, true)]   // USB hard drive
    [InlineData(true, true, true, true)]     // NVMe in a USB enclosure
    public void Hard_drives_and_usb_drives_are_read_gently(bool nvme, bool ssd, bool usb, bool gentle) =>
        Assert.Equal(gentle, DrivePolling.IsGentle(nvme, ssd, usb));

    [Theory]
    [InlineData(1_000, true, true, false, false)]    // the dashboard's every-second refresh doesn't reach the drive
    [InlineData(59_999, true, true, false, false)]
    [InlineData(60_000, true, false, false, true)]   // on screen
    [InlineData(60_000, false, true, false, true)]   // in the background, but the drive is in use anyway
    [InlineData(3_600_000, false, false, false, false)] // idle and unwatched: left alone
    [InlineData(3_600_000, true, true, true, false)] // powered down: never woken
    public void Smart_data_is_read_rarely(long sinceMs, bool watched, bool used, bool asleep, bool due) =>
        Assert.Equal(due, DrivePolling.SmartDue(sinceMs, watched, used, () => asleep));

    [Fact]
    public void The_library_still_has_the_activity_counters() => Assert.True(DrivePolling.ActivityAvailable);

    [Fact]
    public void The_apps_own_read_does_not_count_as_use()
    {
        var drive = new DrivePolling.State();
        bool Due(int seconds) => drive.Due(seconds * 1000L, watched: false, () => false);
        drive.ReadInFull(0);
        drive.Activity(traffic: true);   // the full read itself, seen by the next look at the counters
        for (int s = 30; s <= 3600; s += 30)
        {
            Assert.False(Due(s), $"idle drive read again after {s} s");
            drive.Activity(traffic: false);
        }
        drive.Activity(traffic: true);   // someone opens a file
        Assert.True(Due(3630));
        drive.ReadInFull(3630 * 1000L);
        drive.Activity(traffic: true);
        Assert.False(Due(3690));
    }
}
