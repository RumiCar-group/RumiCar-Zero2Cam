using System.IO.Compression;
using RumiCar.Protocol;
using RumiCar.Protocol.Packs;

namespace RumiCar.Mobile.Core;

/// <summary>One logic or pack on the car (list_versions).</summary>
public sealed record VersionItem(InstalledVersion Version, bool IsCurrent, bool IsPrevious, string Description, IReadOnlyList<string> Capabilities,
                                 IReadOnlyList<string> Scenarios, string Parent, string Error)
{
    public string Title => (Version.Kind == "logic" ? "ロジック " : "データ ") + Version.DirectoryName
                           + (IsCurrent ? "　［使用中］" : IsPrevious ? "　［直前］" : "");
    public string Details => string.Join("\n", new[]
    {
        Description,
        Version.Logic.Length > 0 ? Version.Logic + " 用" : "",
        Capabilities.Count > 0 ? "対応: " + Capability.Describe(Capabilities) : "",
        Scenarios.Count > 0 ? "学習元: " + string.Join(", ", Scenarios) : "",
        Parent.Length > 0 ? "元の版: " + Parent : "",
        Version.Verified ? "" : "検証失敗: " + Error,
    }.Where(s => s.Length > 0));
    public bool CanActivate => !IsCurrent && Version.Verified;
    public bool CanDelete => !IsCurrent && !IsPrevious;
}

/// <summary>
/// What the user picks on the phone to send to the car: a ZIP file with a logic
/// or pack (manifest.json) or with a driving program (drive.py), as made on the
/// PC, or a drive.py by itself.  On the PC the same is a folder (docs 6.2).
/// </summary>
public static class SendFile
{
    /// <summary>More than the car takes (64 MiB, upload.hpp) is not worth unpacking.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    /// <param name="Directory">The folder to send.</param>
    /// <param name="IsProgram">Made from a drive.py: to be activated at once, as on the PC.</param>
    public sealed record Prepared(string Directory, VersionPush.Plan Plan, bool IsProgram);

    /// <summary>Unpacks and checks the file in a new folder under <paramref name="work"/>.  Throws <see cref="InvalidDataException"/> or <see cref="IOException"/> with a message for the user.</summary>
    public static Prepared Prepare(Stream file, string fileName, string work, DateTime now)
    {
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        var name = Path.GetFileNameWithoutExtension(fileName);
        var folder = Path.Combine(work, "file", name.Length > 0 ? name : "program");
        Directory.CreateDirectory(folder);
        if (fileName.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
        {
            // The file may have been renamed on its way to the phone ("drive (1).py").
            using var target = File.Create(Path.Combine(folder, "drive.py"));
            file.CopyTo(target);
        }
        else
        {
            Unpack(file, folder);
        }
        var root = FindRoot(folder) ?? throw new InvalidDataException("manifest.json も drive.py も入っていません。ロジック／データのフォルダ、または drive.py のあるフォルダを ZIP にしたものを選んでください");
        if (File.Exists(Path.Combine(root, "manifest.json"))) return new Prepared(root, VersionPush.Prepare(root), false);
        var pack = ProgramPack.Prepare(root, Path.Combine(work, "pack"), now);
        return new Prepared(pack.StagingDirectory, VersionPush.Prepare(pack.StagingDirectory), true);
    }

    /// <summary>A ZIP file that is readable but not taken, with the words for the user.</summary>
    private sealed class Refused(string message) : IOException(message);

    private static void Unpack(Stream file, string folder)
    {
        try
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            // The additions of a Mac's ZIP files are not part of what was packed.
            var entries = zip.Entries.Where(e => !e.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal) && e.Name != ".DS_Store" && e.Name != "Thumbs.db").ToList();
            if (entries.Sum(e => e.Length) > MaxBytes) throw new Refused($"大きすぎます（展開後 {MaxBytes / (1024 * 1024)} MB まで）");
            var inside = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            foreach (var entry in entries)
            {
                var target = Path.GetFullPath(Path.Combine(folder, entry.FullName.Replace('\\', '/')));   // some Windows tools write '\'
                if (!target.StartsWith(inside, StringComparison.Ordinal)) throw new Refused("ZIP ファイルの中のパスが正しくありません: " + entry.FullName);
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target);
            }
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException("ZIP ファイルとして読めません（" + e.Message + "）");
        }
    }

    /// <summary>The folder with manifest.json or drive.py: the top one, or the one folder inside it (a folder was packed).</summary>
    private static string? FindRoot(string folder)
    {
        for (var depth = 0; depth < 4; depth++)
        {
            if (File.Exists(Path.Combine(folder, "manifest.json")) || File.Exists(Path.Combine(folder, "drive.py"))) return folder;
            var inner = Directory.GetDirectories(folder);
            if (inner.Length != 1) return null;
            folder = inner[0];
        }
        return null;
    }
}
