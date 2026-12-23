using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace PCVitals;

/// <summary>
/// "Start with Windows" via a logon scheduled task. A Run-key entry can't start an elevated
/// process without a UAC prompt every logon; a task with highest privileges can.
/// <para>
/// Because of that, the task never runs the downloaded exe: anything running as the user could replace that file and be
/// started as administrator at the next sign-in. It runs a copy in Program Files, which only administrators can change.
/// </para>
/// </summary>
static class Autostart
{
    const string TaskName = "PC Vitals";

    static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PC Vitals");
    /// <summary>The copy the task runs. Same file name as always: a new version ends older ones by process name.</summary>
    public static readonly string InstalledExe = Path.Combine(InstallDir, "PCVitals.exe");

    /// <summary>A development build is an exe with its DLLs beside it, which can't be copied alone; its task runs it where it is.</summary>
#pragma warning disable IL3000 // an empty location is exactly what is being asked
    static bool SingleFile => typeof(Autostart).Assembly.Location.Length == 0;
#pragma warning restore IL3000

    static string TaskExe => SingleFile ? InstalledExe : Environment.ProcessPath!;

    public static bool IsEnabled() => Schtasks($"/Query /TN \"{TaskName}\"", out _) == 0;

    public static bool Enable()
    {
        try
        {
            if (SingleFile) CopyToProgramFiles();
            return CreateTask();
        }
        catch (Exception ex)
        {
            Program.Log("Couldn't set up starting with Windows: " + ex);
            return false;
        }
    }

    public static bool Disable()
    {
        if (Schtasks($"/Delete /TN \"{TaskName}\" /F", out _) != 0) return false;
        // The copy can't be deleted while it is what's running; then it stays (it does nothing on its own).
        try
        {
            if (SingleFile && Directory.Exists(InstallDir) && !IsInstalledExe(Environment.ProcessPath)) Directory.Delete(InstallDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log($"Couldn't delete {InstallDir}: {ex.Message}");
        }
        return true;
    }

    /// <summary>
    /// At an administrator start with the task on: brings the copy up to this version, and points a task made by an older
    /// version (or before a development build was moved) at the right exe.
    /// </summary>
    public static void Repair()
    {
        try
        {
            if (Schtasks($"/Query /TN \"{TaskName}\" /XML", out var xml) != 0 || IsSwitchedOff(xml)) return;
            // A development build leaves the task of an installed version alone.
            if (!SingleFile) return;
            CopyToProgramFiles();
            if (string.Equals(CommandOf(xml), InstalledExe, StringComparison.OrdinalIgnoreCase)) return;
            Program.Log(CreateTask() ? $"\"Start with Windows\" now runs {InstalledExe}." : "Couldn't update the \"Start with Windows\" task.");
        }
        catch (Exception ex)
        {
            Program.Log("Couldn't update what starts with Windows: " + ex);
        }
    }

    /// <summary>The exe a task's XML runs.</summary>
    internal static string? CommandOf(string xml) =>
        Regex.Match(xml, @"<Command>\s*(.*?)\s*</Command>", RegexOptions.Singleline) is { Success: true } m ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim('"') : null;

    /// <summary>Disabled by the user in Task Scheduler (the trigger has an Enabled of its own).</summary>
    internal static bool IsSwitchedOff(string xml) =>
        Regex.Match(xml, @"<Settings>.*?</Settings>", RegexOptions.Singleline).Value.Contains("<Enabled>false</Enabled>");

    static bool IsInstalledExe(string? path) => string.Equals(path, InstalledExe, StringComparison.OrdinalIgnoreCase);

    static void CopyToProgramFiles()
    {
        var own = Environment.ProcessPath!;
        if (IsInstalledExe(own)) return;
        Directory.CreateDirectory(InstallDir); // gets Program Files' permissions
        if (File.Exists(InstalledExe) && !IsUpdate(VersionOf(own), VersionOf(InstalledExe), SameContent(own, InstalledExe))) return;
        File.Copy(own, InstalledExe + ".new", overwrite: true);
        File.Move(InstalledExe + ".new", InstalledExe, overwrite: true);
    }

    /// <summary>Whether to replace the copy: with a newer version, or a different build of the same one, but not with an older one.</summary>
    internal static bool IsUpdate(Version? own, Version? installed, bool same) => !same && (installed == null || own == null || own >= installed);

    static Version? VersionOf(string exe) => Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out var v) ? v : null;

    static bool SameContent(string a, string b)
    {
        using var x = File.OpenRead(a);
        using var y = File.OpenRead(b);
        return x.Length == y.Length && System.Security.Cryptography.SHA256.HashData(x).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(y));
    }

    internal static string TaskXml(string exe, string user) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Shows PC vitals on the taskbar.</Description></RegistrationInfo>
          <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{SecurityElement.Escape(user)}</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>
          <Principals><Principal id="Author"><UserId>{SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>7</Priority>
          </Settings>
          <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command></Exec></Actions>
        </Task>
        """;

    static bool CreateTask()
    {
        // Written where only administrators can write: in the user's temp folder it could be swapped before schtasks reads it.
        bool made = !Directory.Exists(InstallDir);
        Directory.CreateDirectory(InstallDir);
        var file = Path.Combine(InstallDir, $"task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, TaskXml(TaskExe, WindowsIdentity.GetCurrent().Name), Encoding.Unicode);
            return Schtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", out _) == 0;
        }
        finally
        {
            File.Delete(file);
            if (made && !SingleFile) Directory.Delete(InstallDir);
        }
    }

    static int Schtasks(string args, out string output)
    {
        output = "";
        try
        {
            // By full path: a bare name is looked for in the app's own folder first.
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var error = p.StandardError.ReadToEndAsync();
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(10000))
            {
                p.Kill();
                return -1;
            }
            output = read.Result;
            _ = error.Result;
            return p.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
