using System.IO;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Detects an N.P.C.2 install that lives inside the game's Data folder or the mod manager's Mods
/// folder. N.P.C.2 keeps Settings.json (and its logs and caches) next to the exe. Installed as an MO2
/// mod, the exe runs from the virtual Data folder, so Settings.json IS Data\Settings.json — the same
/// path other tools installed as mods use (Pandora). Whichever mod wins the conflict has its file
/// overwritten by the other tool's saves, and N.P.C.2's own settings can be replaced the same way.
/// </summary>
public static class InstallLocationCheck
{
    /// <summary>
    /// Returns a warning for the user if <paramref name="exeDirectory"/> is inside
    /// <paramref name="dataFolder"/> or <paramref name="modsFolder"/>; otherwise null.
    /// Blank or unparseable folders are ignored.
    /// </summary>
    public static string? GetWarning(string exeDirectory, string? dataFolder, string? modsFolder)
    {
        string? where =
            IsInside(exeDirectory, dataFolder) ? L.F("Settings.InstallLocation.InsideDataFolder", dataFolder, exeDirectory) :
            IsInside(exeDirectory, modsFolder) ? L.F("Settings.InstallLocation.InsideModsFolder", modsFolder, exeDirectory) :
            null;
        if (where == null) return null;

        return where + "\n\n" + L.T("Settings.InstallLocation.Explanation");
    }

    internal static bool IsInside(string path, string? folder)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder)) return false;
        try
        {
            string child = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
            return child.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
