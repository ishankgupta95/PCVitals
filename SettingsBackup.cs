using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace PCVitals;

/// <summary>
/// Settings → General → "Back up": every setting and the desktop panels' pictures in one file (a zip), to keep or to move
/// to another PC. Saved history isn't in it (History has its own export).
/// </summary>
static class SettingsBackup
{
    public const string Extension = ".pcvbackup";
    public const string SaveFilter = "PC Vitals backup (*.pcvbackup)|*.pcvbackup";
    /// <summary>A plain settings file can be restored too, such as the one kept when resetting.</summary>
    public const string OpenFilter = "PC Vitals backup or settings file|*.pcvbackup;*.json;*.bad";

    const string SettingsEntry = "settings.json", PictureFolder = "panels/";
    const long MaxSettings = 8 << 20, MaxPicture = 64 << 20;
    const int MaxPictures = 500;

    public static void Save(AppSettings settings, string path)
    {
        var tmp = path + ".tmp";
        using (var file = File.Create(tmp))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            using (var entry = zip.CreateEntry(SettingsEntry).Open())
                JsonSerializer.Serialize(entry, settings, AppSettings.Json);
            foreach (var name in PanelImages.UsedBy(settings.Panels))
            {
                var source = Path.Combine(PanelImages.Dir, name);
                if (PanelImages.IsOwnName(name) && File.Exists(source)) zip.CreateEntryFromFile(source, PictureFolder + name, CompressionLevel.NoCompression);
            }
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// The settings in a backup, made safe to use, with its pictures put back in the panels folder. Throws
    /// <see cref="InvalidDataException"/> with a reason to show when it isn't one. Alerts that run a program as administrator
    /// come back unapproved unless that was approved on this PC (see <see cref="AdminApprovals"/>).
    /// </summary>
    public static AppSettings Load(string path)
    {
        using var file = File.OpenRead(path);
        if (file.ReadByte() != 'P' || file.ReadByte() != 'K')
        {
            file.Position = 0;
            return Parse(ReadText(file));
        }
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var entry = zip.GetEntry(SettingsEntry) ?? throw new InvalidDataException("The file isn't a PC Vitals backup.");
        AppSettings settings;
        using (var stream = entry.Open()) settings = Parse(ReadText(stream));

        // Only pictures the restored panels use, under names PC Vitals itself gives them: a name from a file is never a path.
        foreach (var name in PanelImages.UsedBy(settings.Panels).Take(MaxPictures))
        {
            if (!PanelImages.IsOwnName(name) || zip.GetEntry(PictureFolder + name) is not { } picture) continue;
            var target = Path.Combine(PanelImages.Dir, name);
            if (File.Exists(target)) continue;
            Directory.CreateDirectory(PanelImages.Dir);
            bool complete;
            using (var from = picture.Open())
            using (var to = File.Create(target)) complete = CopyAtMost(from, to, MaxPicture);
            if (!complete) File.Delete(target);
        }
        return settings;
    }

    static AppSettings Parse(string json)
    {
        try
        {
            // Any JSON would "work" (every setting has a default), so look for one that is always written.
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(nameof(AppSettings.WidgetItems), out _))
                throw new InvalidDataException("The file has no PC Vitals settings in it.");
            return AppSettings.Parse(json, out _);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The settings in this file are damaged: " + ex.Message, ex);
        }
    }

    static string ReadText(Stream stream)
    {
        using var copy = new MemoryStream();
        if (!CopyAtMost(stream, copy, MaxSettings)) throw new InvalidDataException("The file is too large to be PC Vitals settings.");
        copy.Position = 0;
        using var reader = new StreamReader(copy, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    static bool CopyAtMost(Stream from, Stream to, long max)
    {
        var buffer = new byte[81920];
        long total = 0;
        for (int n; (n = from.Read(buffer)) > 0;)
        {
            if ((total += n) > max) return false;
            to.Write(buffer, 0, n);
        }
        return true;
    }
}
