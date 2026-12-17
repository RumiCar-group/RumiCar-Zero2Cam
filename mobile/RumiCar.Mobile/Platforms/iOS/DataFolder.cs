using Foundation;

namespace RumiCar.Mobile;

/// <summary>
/// iPhone: the recordings are in the application's documents, which the Files
/// application shows (このiPhone内 → RumiCar 走行管理) and a Mac's Finder over the
/// cable.  They are large and belong on the PC: not part of the iCloud backup.
/// </summary>
internal static class DataFolder
{
    public static string Open()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RumiCarData");
        Directory.CreateDirectory(folder);
        using var url = NSUrl.FromFilename(folder);
        url.SetResource(NSUrl.IsExcludedFromBackupKey, NSNumber.FromBoolean(true));
        return folder;
    }
}
