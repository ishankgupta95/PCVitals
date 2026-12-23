using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace PCVitals;

/// <summary>
/// The text of "Copy diagnostics": what a bug report needs (version, Windows, driver, every reading, the end of the log),
/// without the user's name, the PC's name, the Wi-Fi network or the pinged host.
/// </summary>
static class Diagnostics
{
    const int LogTail = 12_000;

    /// <summary>Takes a few seconds: the readings come from a separate process (as for "Save sensor report"), so a stuck driver can't hold up the app.</summary>
    public static string Collect()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"PC Vitals {UpdateCheck.Current.ToString(3)}");
        sb.AppendLine($"Windows {Environment.OSVersion.Version}, {(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")}, .NET {Environment.Version}");
        sb.AppendLine($"Administrator: {(Program.IsAdmin() ? "yes" : "no")}");
        var (installed, version) = HardwareService.PawnIoStatus();
        sb.AppendLine($"PawnIO: {installed switch { true => "installed " + version, false => "not installed", _ => "unknown" }}");
        sb.AppendLine($"Displays: {string.Join(", ", Screen.AllScreens.Select(s => $"{s.Bounds.Width}x{s.Bounds.Height}{(s.Primary ? " (main)" : "")}"))}");
        sb.AppendLine().AppendLine("--- Readings ---").AppendLine(Readings().Trim());
        sb.AppendLine().AppendLine("--- Log ---").AppendLine(ReadLog().Trim());
        return Redact(sb.ToString(), Environment.UserName, Environment.MachineName);
    }

    static string Readings()
    {
        var file = Path.Combine(Path.GetTempPath(), $"pcvitals-report-{Guid.NewGuid():N}.txt");
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--dump", file }, UseShellExecute = false, CreateNoWindow = true })!;
            if (!proc.WaitForExit(40_000))
            {
                proc.Kill();
                return "The sensors didn't answer within 40 seconds.";
            }
            return File.Exists(file) ? File.ReadAllText(file) : $"No readings (exit code {proc.ExitCode}).";
        }
        catch (Exception ex)
        {
            return "Couldn't read the sensors: " + ex.Message;
        }
        finally
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static string ReadLog()
    {
        try
        {
            var text = File.Exists(Program.LogPath) ? File.ReadAllText(Program.LogPath) : "";
            if (text.Length < LogTail / 4 && File.Exists(Program.OldLogPath)) text = File.ReadAllText(Program.OldLogPath) + text;
            return text.Length == 0 ? "(empty)" : text.Length <= LogTail ? text : "…" + text[^LogTail..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Couldn't read the log: " + ex.Message;
        }
    }

    /// <summary>Takes out what identifies the user: names, the Wi-Fi network, the host being pinged.</summary>
    internal static string Redact(string text, string user, string machine)
    {
        text = Regex.Replace(text, @"^WIFI (?!not connected).* signal ", "WIFI <network> signal ", RegexOptions.Multiline);
        text = Regex.Replace(text, @"^PING (?!off|no replies).*?: avg ", "PING <host>: avg ", RegexOptions.Multiline);
        text = Regex.Replace(text, @"(\\Users\\)[^\\\r\n:*?""<>|]+", "$1<user>", RegexOptions.IgnoreCase);
        foreach (var (name, shown) in new[] { (machine, "<PC>"), (user, "<user>") })
            if (name.Length > 1) text = Regex.Replace(text, $@"(?<!\w){Regex.Escape(name)}(?!\w)", shown, RegexOptions.IgnoreCase);
        return text;
    }
}
