using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCVitals;

/// <summary>
/// Looks for a newer release on GitHub: when the user asks, or once a day if they switched that on (it is off by default).
/// Only tells; nothing is ever downloaded or installed. The request carries nothing about the PC or its user.
/// </summary>
static class UpdateCheck
{
    const string Api = "https://api.github.com/repos/ishankgupta95/PCVitals/releases/latest";
    /// <summary>Fixed, rather than taken from the answer.</summary>
    public const string DownloadPage = "https://github.com/ishankgupta95/PCVitals/releases/latest";
    static readonly TimeSpan Every = TimeSpan.FromDays(1);

    public static Version Current => Normal(typeof(UpdateCheck).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>The newest release. Throws when GitHub can't be reached or its answer makes no sense.</summary>
    public static async Task<Version> LatestAsync(CancellationToken cancel = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1 << 20 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PCVitals"); // GitHub refuses requests without one
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        var json = await http.GetStringAsync(Api, cancel).ConfigureAwait(false);
        return Parse(json) ?? throw new InvalidDataException("GitHub's answer had no version in it.");
    }

    /// <summary>The version in GitHub's description of a release ("tag_name": "v1.5.1"), or null.</summary>
    internal static Version? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
                   && Regex.Match(tag.GetString()!, @"^v?(\d{1,5}\.\d{1,5}(\.\d{1,5})?)$") is { Success: true } m
                ? Normal(Version.Parse(m.Groups[1].Value)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Whether the daily check is on and due. A time in the future (the clock was changed) counts as due.</summary>
    internal static bool IsDue(AppSettings settings, DateTime utcNow) =>
        settings.CheckForUpdates && (settings.UpdateCheckedUtc is not { } last || utcNow - last >= Every || last > utcNow + TimeSpan.FromMinutes(5));

    /// <summary>Whether to show a notification: a newer version that hasn't been announced yet.</summary>
    internal static bool ShouldAnnounce(AppSettings settings, Version latest, Version current) =>
        latest > current && settings.UpdateAnnounced != latest.ToString(3);

    public static void OpenDownloadPage() => DesktopShell.Open(DownloadPage);
}
