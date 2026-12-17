using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace RumiCar.Mobile.Core;

/// <summary>One recording on the phone, as its session.json tells.</summary>
public sealed record Recording(string Directory, string Name, DateTimeOffset? Started, TimeSpan? Length, int Frames, int Images, string Scenario, long Bytes, bool InProgress = false)
{
    public string Title => (Started is DateTimeOffset s ? s.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : Name)
                           + (Scenario.Length > 0 ? "　" + Scenario : "");
    public string Details => (InProgress ? "収録中、" : Length is TimeSpan l ? $"{l.TotalSeconds:F0} 秒、" : "途中で終了、")
                             + (Frames > 0 ? $"{Frames} フレーム（画像 {Images} 枚）、" : "") + $"{Bytes / 1048576.0:F1} MB";
}

/// <summary>
/// The recordings on the phone: the folders that SessionWriter writes under
/// &lt;root&gt;/sessions, the same as on the PC (docs 6.3).  A recording goes to the
/// PC as a ZIP file that unpacks to its folder, to be put into RumiCarData/sessions.
/// </summary>
public static class Recordings
{
    public static string SessionsFolder(string root) => Path.Combine(root, "sessions");

    /// <summary>All recordings, newest first.</summary>
    /// <param name="current">The folder being recorded into, if any.</param>
    public static IReadOnlyList<Recording> List(string root, string? current = null)
    {
        var folder = SessionsFolder(root);
        if (!Directory.Exists(folder)) return Array.Empty<Recording>();
        return Directory.EnumerateDirectories(folder).Select(d => Read(d) with { InProgress = d == current })
            .OrderByDescending(r => r.Started ?? DateTimeOffset.MinValue).ThenByDescending(r => r.Name, StringComparer.Ordinal).ToList();
    }

    private static Recording Read(string directory)
    {
        var bytes = new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        DateTimeOffset? started = null, ended = null;
        int frames = 0, images = 0;
        var scenario = "";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "session.json")));
            var e = doc.RootElement;
            if (e.TryGetProperty("started", out var s) && s.TryGetDateTimeOffset(out var from)) started = from;
            if (e.TryGetProperty("ended", out var t) && t.ValueKind == JsonValueKind.String && t.TryGetDateTimeOffset(out var to)) ended = to;
            if (e.TryGetProperty("frames", out var f) && f.TryGetInt32(out var n)) frames = n;
            if (e.TryGetProperty("images", out var i) && i.TryGetInt32(out var m)) images = m;
            if (e.TryGetProperty("scenario", out var c) && c.ValueKind == JsonValueKind.String) scenario = c.GetString() ?? "";
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            // Without its description it is still listed: it can be sent to the PC or deleted.
        }
        return new Recording(directory, Path.GetFileName(directory), started, ended is null || started is null ? null : ended > started ? ended - started : TimeSpan.Zero, frames, images, scenario, bytes);
    }

    /// <summary>Writes &lt;folder&gt;/&lt;recording&gt;.zip.  The images are JPEG already: stored, not compressed.</summary>
    public static string Export(Recording recording, string folder, IProgress<int>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, recording.Name + ".zip");
        var files = Directory.EnumerateFiles(recording.Directory, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        try
        {
            File.Delete(path);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var name = recording.Name + "/" + Path.GetRelativePath(recording.Directory, files[i]).Replace('\\', '/');
                zip.CreateEntryFromFile(files[i], name, files[i].EndsWith(".jpg", StringComparison.Ordinal) ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                progress?.Report((i + 1) * 100 / files.Count);
            }
        }
        catch
        {
            File.Delete(path);
            throw;
        }
        return path;
    }

    /// <summary>Removes the folders of earlier exports under <paramref name="exports"/>.</summary>
    public static void DeleteOldExports(string exports, TimeSpan age)
    {
        if (!Directory.Exists(exports)) return;
        foreach (var folder in Directory.GetDirectories(exports))
            if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) > age) Directory.Delete(folder, recursive: true);
    }

    public static void Delete(Recording recording) => Directory.Delete(recording.Directory, recursive: true);
}
