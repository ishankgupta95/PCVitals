using Xunit;

namespace PCVitals.Tests;

public sealed class StartupTests
{
    [Theory]
    [InlineData(false, false)]                 // double-click, or unknown: better a window too many than none
    [InlineData(true, true)]                   // Task Scheduler: "Start with Windows"
    [InlineData(true, false, "--open")]        // restarted as administrator after a start by hand
    [InlineData(false, true, "--background")]
    public void Only_background_starts_are_quiet(bool byScheduler, bool quiet, params string[] args) =>
        Assert.Equal(quiet, Startup.IsQuiet(args, byScheduler));

    [Fact]
    public void Only_the_scheduler_itself_counts_as_the_scheduler()
    {
        Assert.NotNull(Startup.ParentId());
        Assert.Equal("svchost", System.Diagnostics.Process.GetProcessById(Startup.ServiceProcessId("Schedule")!.Value).ProcessName);
        Assert.Null(Startup.ServiceProcessId("no-such-service"));
        Assert.False(Startup.StartedByScheduler());
    }

    [Theory]
    [InlineData(100, 100, true)]
    [InlineData(-1000, 200, false)]    // one column of pixels on the display
    [InlineData(1900, 200, false)]     // 20 pixels
    [InlineData(300, -700, false)]     // title bar above the top edge
    [InlineData(2000, 100, false)]     // on a display that is gone
    public void A_saved_position_needs_a_title_bar_you_can_reach(int x, int y, bool ok) =>
        Assert.Equal(ok, DashboardForm.Reachable(new Rectangle(x, y, 1001, 800), new[] { new Rectangle(0, 0, 1920, 1040) }));

    [Fact]
    public void An_answered_prompt_returns_its_answer()
    {
        Assert.True(Startup.Elevate(() => true, TimeSpan.FromSeconds(5)));
        Assert.False(Startup.Elevate(() => false, TimeSpan.FromSeconds(5)));
    }
}
