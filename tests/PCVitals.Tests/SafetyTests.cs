using System.IO.Compression;
using Microsoft.Win32;
using Xunit;

namespace PCVitals.Tests;

/// <summary>Administrator approvals, the startup task, backups, update checks and what diagnostics leave out.</summary>
public sealed class SafetyTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "pcvitals-safety-" + Guid.NewGuid().ToString("N"));
    readonly string _key = @"Software\PCVitals-tests-" + Guid.NewGuid().ToString("N");
    readonly string _pictures = PanelImages.Dir;

    public SafetyTests()
    {
        Directory.CreateDirectory(_dir);
        PanelImages.Dir = Path.Combine(_dir, "panels");
        (AdminApprovals.Root, AdminApprovals.BasePath) = (Registry.CurrentUser, _key);
    }

    public void Dispose()
    {
        PanelImages.Dir = _pictures;
        (AdminApprovals.Root, AdminApprovals.BasePath) = (Registry.LocalMachine, @"SOFTWARE\PC Vitals\Approved alert programs");
        Registry.CurrentUser.DeleteSubKeyTree(_key, throwOnMissingSubKey: false);
        Directory.Delete(_dir, recursive: true);
    }

    AlertRule Rule(string name = "run.cmd", string? args = null)
    {
        var file = Path.Combine(_dir, name);
        if (!File.Exists(file)) File.WriteAllText(file, "echo " + name);
        return new AlertRule { Series = "cputemp", RunAsAdmin = true, RunProgram = file, RunArguments = args };
    }

    // ---- Approvals ----

    [Fact]
    public void Only_the_approved_program_with_its_arguments_runs()
    {
        var rule = Rule(args: "/a");
        Assert.False(AdminApprovals.IsApproved(rule));
        Assert.True(AdminApprovals.Approve(rule));
        Assert.True(AdminApprovals.IsApproved(rule));
        Assert.False(AdminApprovals.IsApproved(Rule(args: "/b")));
        Assert.False(AdminApprovals.IsApproved(Rule("other.cmd", "/a")));

        string? started = null;
        Assert.True(AdminApprovals.RunIfApproved(rule, p => started = p));
        Assert.Equal(rule.RunProgram, started);
    }

    [Fact]
    public void A_program_that_changed_needs_approval_again()
    {
        var rule = Rule();
        AdminApprovals.Approve(rule);
        File.WriteAllText(rule.RunProgram!, "echo something else");
        Assert.False(AdminApprovals.IsApproved(rule));
        Assert.False(AdminApprovals.RunIfApproved(rule, _ => Assert.Fail("it ran")));
    }

    [Fact]
    public void The_program_cant_be_swapped_while_it_is_started()
    {
        var rule = Rule();
        AdminApprovals.Approve(rule);
        Assert.True(AdminApprovals.RunIfApproved(rule, p => Assert.Throws<IOException>(() => File.WriteAllText(p, "swapped"))));
    }

    [Fact]
    public void A_missing_program_is_never_approved()
    {
        var rule = new AlertRule { RunAsAdmin = true, RunProgram = Path.Combine(_dir, "missing.exe") };
        Assert.False(AdminApprovals.Approve(rule));
        Assert.False(AdminApprovals.RunIfApproved(rule, _ => Assert.Fail("it ran")));
        rule.RunProgram = "https://example.com/";
        Assert.False(AdminApprovals.IsApproved(rule));
    }

    [Fact]
    public void Approvals_no_alert_uses_are_dropped()
    {
        var (kept, dropped) = (Rule("a.cmd"), Rule("b.cmd"));
        AdminApprovals.Approve(kept);
        AdminApprovals.Approve(dropped);
        AdminApprovals.Tidy(new[] { kept });
        Assert.True(AdminApprovals.IsApproved(kept));
        Assert.False(AdminApprovals.IsApproved(dropped));
    }

    // ---- Startup task ----

    [Fact]
    public void The_task_says_what_it_runs()
    {
        var xml = Autostart.TaskXml(@"C:\Tools & more\PCVitals.exe", @"PC\me");
        Assert.Equal(@"C:\Tools & more\PCVitals.exe", Autostart.CommandOf(xml));
        Assert.Equal("PCVitals", System.Xml.Linq.XDocument.Parse(xml).Descendants().Single(e => e.Name.LocalName == "Command").Value.Split('\\')[^1].Split('.')[0]);
        Assert.False(Autostart.IsSwitchedOff(xml));
        Assert.True(Autostart.IsSwitchedOff(xml.Replace("<Settings>", "<Settings><Enabled>false</Enabled>")));
    }

    [Theory]
    [InlineData("1.5.2", "1.5.1", false, true)]
    [InlineData("1.5.2", "1.5.2", false, true)]
    [InlineData("1.5.2", "1.5.2", true, false)]
    [InlineData("1.5.1", "1.5.2", false, false)]
    [InlineData("1.5.1", null, false, true)]
    public void The_startup_copy_only_moves_forward(string own, string? installed, bool same, bool expected) =>
        Assert.Equal(expected, Autostart.IsUpdate(Version.Parse(own), installed == null ? null : Version.Parse(installed), same));

    // ---- Backup ----

    AppSettings Sample(out string picture)
    {
        var source = Path.Combine(_dir, "p.png");
        using (var bmp = new Bitmap(4, 4)) bmp.Save(source);
        picture = PanelImages.Import(source)!;
        var s = AppSettings.CreateDefault();
        s.IntervalMs = 2000;
        s.UpdateSensor("/cpu/0", p => p.DisplayName = "My CPU");
        s.Panels.Add(new PanelLayout { Name = "Mine", Style = { BackgroundImage = picture }, Tiles = { new PanelTile { Source = "cpu" } } });
        return s;
    }

    [Fact]
    public void A_backup_brings_settings_and_pictures_back()
    {
        var file = Path.Combine(_dir, "b.pcvbackup");
        SettingsBackup.Save(Sample(out var picture), file);
        File.Delete(Path.Combine(PanelImages.Dir, picture));

        var current = AppSettings.CreateDefault();
        current.CopyFrom(SettingsBackup.Load(file));
        Assert.Equal(2000, current.IntervalMs);
        Assert.Equal("My CPU", current.SensorName("/cpu/0", "CPU"));
        Assert.Equal("Mine", Assert.Single(current.Panels).Name);
        Assert.True(File.Exists(Path.Combine(PanelImages.Dir, picture)));
    }

    [Fact]
    public void A_plain_settings_file_can_be_restored_and_other_files_cant()
    {
        var file = Path.Combine(_dir, "settings.before-reset.json");
        Sample(out _).SaveTo(file);
        Assert.Equal(2000, SettingsBackup.Load(file).IntervalMs);
        foreach (var other in new[] { "", "hello", "{}", "[1]", "{ \"Layout\": {} }" })
        {
            File.WriteAllText(file, other);
            Assert.Throws<InvalidDataException>(() => SettingsBackup.Load(file));
        }
    }

    [Fact]
    public void A_backup_cant_write_outside_the_pictures_folder()
    {
        var s = AppSettings.CreateDefault();
        s.Panels.Add(new PanelLayout { Style = { BackgroundImage = @"..\evil.png" }, Tiles = { new PanelTile { Kind = PanelTileKind.Image, Image = "../evil2.png" } } });
        var file = Path.Combine(_dir, "evil.pcvbackup");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("settings.json").Open())) w.Write(System.Text.Json.JsonSerializer.Serialize(s, AppSettings.Json));
            foreach (var name in new[] { @"panels/..\evil.png", "panels/../evil2.png" })
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write("x");
        }
        SettingsBackup.Load(file);
        Assert.Empty(Directory.GetFiles(_dir, "evil*.png", SearchOption.AllDirectories));
    }

    // ---- Updates ----

    [Theory]
    [InlineData("""{ "tag_name": "v1.5.2" }""", "1.5.2")]
    [InlineData("""{ "tag_name": "2.0" }""", "2.0.0")]
    [InlineData("""{ "tag_name": "v1.5.2-beta" }""", null)]
    [InlineData("""{ "message": "rate limited" }""", null)]
    [InlineData("[]", null)]
    [InlineData("<html>", null)]
    public void Reads_the_version_of_a_release(string json, string? expected) => Assert.Equal(expected, UpdateCheck.Parse(json)?.ToString(3));

    [Fact]
    public void Updates_are_only_looked_for_when_asked_and_announced_once()
    {
        var s = AppSettings.CreateDefault();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.False(UpdateCheck.IsDue(s, now)); // off by default
        s.CheckForUpdates = true;
        Assert.True(UpdateCheck.IsDue(s, now));
        s.UpdateCheckedUtc = now;
        Assert.False(UpdateCheck.IsDue(s, now.AddHours(23)));
        Assert.True(UpdateCheck.IsDue(s, now.AddHours(25)));

        var (mine, newer) = (new Version(1, 5, 2), new Version(1, 6, 0));
        Assert.False(UpdateCheck.ShouldAnnounce(s, mine, mine));
        Assert.True(UpdateCheck.ShouldAnnounce(s, newer, mine));
        s.UpdateAnnounced = "1.6.0";
        Assert.False(UpdateCheck.ShouldAnnounce(s, newer, mine));
    }

    // ---- Diagnostics ----

    [Fact]
    public void Diagnostics_leave_out_who_and_where()
    {
        var text = Diagnostics.Redact("""
            WIFI Smith family 5G signal 80% link 866/866 Mbps
            PING home.smith.net: avg 5.0 ms jitter 1.0 ms loss 0% (9 pings)
            Couldn't open C:\Users\Jane Smith\AppData\Roaming\PCVitals\settings.json on JANES-PC for jane
            CPU  AMD Ryzen 7
            """, "jane", "JANES-PC");
        Assert.DoesNotContain("smith", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("jane", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("signal 80%", text);
        Assert.Contains("avg 5.0 ms", text);
        Assert.Contains(@"\Users\<user>\AppData", text);
        Assert.Contains("AMD Ryzen 7", text);
    }
}
