using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace PCVitals;

/// <summary>
/// Which alert programs may run as administrator. The rules themselves are in the user's settings file, which anything
/// running as the user can change; an elevated PC Vitals acting on it blindly would hand administrator rights to whatever
/// was written there. So a program only runs elevated when it was approved, by saving the rule in the editor of an elevated
/// PC Vitals, and approvals are kept in HKLM, where only administrators can write.
/// An approval is for that program file (path and contents) with those arguments.
/// </summary>
static class AdminApprovals
{
    /// <summary>Swapped by the tests.</summary>
    internal static RegistryKey Root = Registry.LocalMachine;
    internal static string BasePath = @"SOFTWARE\PC Vitals\Approved alert programs";

    /// <summary>Per user: one user's approval doesn't let another's settings run the same thing.</summary>
    static string KeyPath => BasePath + "\\" + WindowsIdentity.GetCurrent().User;

    /// <summary>Approved for a press of "Test" in the editor, before the rule is saved. In this process' memory only.</summary>
    static readonly HashSet<string> Session = new();

    /// <summary>The program's full path, with variables such as %windir% filled in.</summary>
    public static string PathOf(AlertRule rule) => Path.GetFullPath(Environment.ExpandEnvironmentVariables((rule.RunProgram ?? "").Trim()));

    /// <summary>Identifies the program (path and contents) and arguments; null when the file can't be read.</summary>
    static string? Fingerprint(AlertRule rule, FileStream? open = null)
    {
        try
        {
            var path = PathOf(rule);
            using var own = open == null ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            var content = SHA256.HashData(open ?? own!);
            var text = path.ToUpperInvariant() + "\n" + (rule.RunArguments ?? "") + "\n" + Convert.ToHexString(content);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static void ApproveForSession(AlertRule rule)
    {
        if (Fingerprint(rule) is { } id)
            lock (Session) Session.Add(id);
    }

    /// <summary>Remembers the user's approval; false when it couldn't be stored (no administrator rights, or no such file).</summary>
    public static bool Approve(AlertRule rule)
    {
        if (Fingerprint(rule) is not { } id) return false;
        try
        {
            using var key = Root.CreateSubKey(KeyPath, writable: true);
            key.SetValue(id, $"{PathOf(rule)} {rule.RunArguments}".Trim());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Program.Log("Couldn't store the approval of an alert's program: " + ex.Message);
            return false;
        }
    }

    public static bool IsApproved(AlertRule rule) => IsApproved(Fingerprint(rule));

    static bool IsApproved(string? id)
    {
        if (id == null) return false;
        lock (Session)
            if (Session.Contains(id)) return true;
        try
        {
            using var key = Root.OpenSubKey(KeyPath);
            return key?.GetValue(id) != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Runs <paramref name="start"/> if the rule is approved, holding the file open so it can't be swapped after the check.</summary>
    public static bool RunIfApproved(AlertRule rule, Action<string> start)
    {
        FileStream file;
        try { file = new FileStream(PathOf(rule), FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        using (file)
        {
            if (!IsApproved(Fingerprint(rule, file))) return false;
            start(PathOf(rule));
            return true;
        }
    }

    /// <summary>Drops approvals no rule uses any more.</summary>
    public static void Tidy(IEnumerable<AlertRule> rules)
    {
        try
        {
            using var key = Root.OpenSubKey(KeyPath, writable: true);
            if (key == null) return;
            // By what was approved, not by fingerprint: a program that was updated keeps its entry until it is approved again.
            var used = rules.Where(Wants).Select(r => $"{PathOf(r)} {r.RunArguments}".Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in key.GetValueNames())
                if (key.GetValue(name) is not string what || !used.Contains(what)) key.DeleteValue(name, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            Program.Log("Couldn't tidy the approved alert programs: " + ex.Message);
        }
    }

    /// <summary>The rule runs a program as administrator (and so needs approval).</summary>
    public static bool Wants(AlertRule rule) => rule.RunAsAdmin && !string.IsNullOrWhiteSpace(rule.RunProgram);
}
