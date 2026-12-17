namespace RumiCar.Mobile;

/// <summary>Android: the recordings are in the application's own storage, and go out through 「送る」.</summary>
internal static class DataFolder
{
    public static string Open() => Path.Combine(FileSystem.AppDataDirectory, "RumiCarData");
}
