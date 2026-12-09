using System.Diagnostics;
using System.IO;
using Mutagen.Bethesda.Skyrim;

namespace NPC_Plugin_Chooser_2.BackEnd.SetupValidation;

/// <summary>
/// The setup wizard's per-page checks. Pure apart from reading (and, for writability, probing) the
/// file system, so each check is unit-testable on a temp folder without a game install. The
/// checks target setup mistakes users actually reported on the Nexus page — see
/// docs/SetupWizardPlan-2026-10.md.
/// </summary>
public static class SetupValidators
{
    private static readonly string[] PluginExtensions = { ".esp", ".esm", ".esl" };
    private static readonly string[] ArchiveExtensions = { ".zip", ".7z", ".rar" };

    // ---------------------------------------------------------------- install location

    public static List<SetupFinding> InstallLocation(string exeDirectory, string? dataFolder, string? modsFolder,
        SetupModManager manager, bool runningUnderMo2)
    {
        var findings = new List<SetupFinding>();

        string? insideWarning = InstallLocationCheck.GetWarning(exeDirectory, dataFolder, modsFolder);
        if (insideWarning != null) findings.Add(SetupFinding.Warning(insideWarning));

        if (IsUnderSpecialFolder(exeDirectory, Environment.SpecialFolder.ProgramFiles) ||
            IsUnderSpecialFolder(exeDirectory, Environment.SpecialFolder.ProgramFilesX86))
        {
            findings.Add(SetupFinding.Warning(
                L.T("Wizard.Validate.Install.ProgramFiles")));
        }

        if (IsUnderOneDrive(exeDirectory))
        {
            findings.Add(SetupFinding.Warning(
                L.T("Wizard.Validate.Install.OneDrive")));
        }

        if (!CanWriteTo(exeDirectory))
        {
            findings.Add(SetupFinding.Error(
                L.F("Wizard.Validate.Install.NotWritable", exeDirectory)));
        }

        if (manager == SetupModManager.MO2 && !runningUnderMo2)
        {
            findings.Add(SetupFinding.Warning(
                L.T("Wizard.Validate.Install.NotUnderMo2")));
        }

        if (findings.Count == 0) findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Install.Good")));
        return findings;
    }

    /// <summary>
    /// MO2 launches its executables with its virtual file system DLL (usvfs) injected, which is the
    /// only reliable in-process sign of an MO2 launch. A heuristic: false never blocks anything.
    /// </summary>
    public static bool IsRunningUnderMo2()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.Modules.Cast<ProcessModule>()
                .Any(m => m.ModuleName.StartsWith("usvfs", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- Skyrim version

    /// <summary>The executable that identifies a release's game folder.</summary>
    public static string ExpectedExecutable(SkyrimRelease release) => release.ToString() switch
    {
        "SkyrimVR" => "SkyrimVR.exe",
        "SkyrimLE" or "EnderalLE" => "TESV.exe",
        _ => "SkyrimSE.exe",
    };

    public static List<SetupFinding> GameVersion(SkyrimRelease release, string? gameFolder)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
        {
            findings.Add(SetupFinding.Info(
                L.T("Wizard.Validate.Game.NoDefaultInstall")));
            return findings;
        }

        string expected = ExpectedExecutable(release);
        bool hasExpected = File.Exists(Path.Combine(gameFolder, expected));
        bool hasVr = File.Exists(Path.Combine(gameFolder, "SkyrimVR.exe"));
        bool hasSe = File.Exists(Path.Combine(gameFolder, "SkyrimSE.exe"));

        if (hasVr && expected != "SkyrimVR.exe")
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.Game.IsVrInstall", gameFolder, release)));
        }
        else if (hasSe && expected == "SkyrimVR.exe")
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.Game.IsSeInstall", gameFolder)));
        }
        else if (!hasExpected)
        {
            findings.Add(SetupFinding.Warning(L.F("Wizard.Validate.Game.ExeNotFound", expected, gameFolder)));
        }
        else
        {
            findings.Add(SetupFinding.Info(L.F("Wizard.Validate.Game.ExeFound", expected, gameFolder)));
        }
        return findings;
    }

    // ---------------------------------------------------------------- game data path

    /// <summary>
    /// Data folders of portable game copies (Stock Game, Game Root, ...) near the N.P.C.2 exe. Modlists
    /// keep one inside the MO2 instance and usually install tools next to it, so this walks up a few
    /// levels from the exe and looks one folder down for a Data folder holding Skyrim.esm.
    /// </summary>
    public static List<string> FindPortableGameDataFolders(string startDirectory, int levelsUp = 4)
    {
        var found = new List<string>();
        try
        {
            var dir = new DirectoryInfo(startDirectory);
            for (int i = 0; i <= levelsUp && dir != null; i++, dir = dir.Parent)
            {
                IEnumerable<DirectoryInfo> children;
                try { children = dir.EnumerateDirectories().ToList(); }
                catch { continue; }

                foreach (var child in children)
                {
                    string data = Path.Combine(child.FullName, "Data");
                    if (File.Exists(Path.Combine(data, "Skyrim.esm")) &&
                        !found.Contains(data, StringComparer.OrdinalIgnoreCase))
                    {
                        found.Add(data);
                    }
                }
            }
        }
        catch
        {
            // Probing only: an unreadable parent just ends the search.
        }
        return found;
    }

    /// <summary>Checks the path itself; the trial environment build is <see cref="EnvironmentProbe"/>.</summary>
    public static List<SetupFinding> DataFolderPath(string? dataFolder)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Data.LeftBlank")));
            return findings;
        }
        if (!Directory.Exists(dataFolder))
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.FolderDoesNotExist", dataFolder)));
            return findings;
        }
        if (File.Exists(Path.Combine(dataFolder, "Data", "Skyrim.esm")))
        {
            findings.Add(SetupFinding.Error(
                L.F("Wizard.Validate.Data.IsGameFolder", Path.Combine(dataFolder, "Data"))));
            return findings;
        }
        if (!File.Exists(Path.Combine(dataFolder, "Skyrim.esm")))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Data.NoSkyrimEsm")));
        }
        return findings;
    }

    // ---------------------------------------------------------------- mods folder

    public static List<SetupFinding> ModsFolder(string? modsFolder, string? dataFolder, SetupModManager manager)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(modsFolder))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Mods.SelectFolder")));
            return findings;
        }
        if (!Directory.Exists(modsFolder))
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.FolderDoesNotExist", modsFolder)));
            return findings;
        }

        if (!string.IsNullOrWhiteSpace(dataFolder) &&
            (PathsEqual(modsFolder, dataFolder) || InstallLocationCheck.IsInside(modsFolder, dataFolder)))
        {
            findings.Add(SetupFinding.Error(
                L.T("Wizard.Validate.Mods.IsDataFolder")));
            return findings;
        }
        if (File.Exists(Path.Combine(modsFolder, "Data", "Skyrim.esm")) || File.Exists(Path.Combine(modsFolder, "Skyrim.esm")))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Mods.IsGameFolder")));
            return findings;
        }

        if (LooksLikeSingleMod(modsFolder))
        {
            findings.Add(SetupFinding.Error(
                L.F("Wizard.Validate.Mods.IsSingleMod", Path.GetDirectoryName(modsFolder.TrimEnd('\\', '/')))));
            return findings;
        }

        List<string> subfolders;
        try { subfolders = Directory.EnumerateDirectories(modsFolder).ToList(); }
        catch (Exception ex)
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.FolderUnreadable", ex.Message)));
            return findings;
        }
        if (subfolders.Count == 0)
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Mods.NoSubfolders")));
            return findings;
        }

        int modLike = subfolders.Count(LooksLikeSingleMod);
        if (modLike == 0)
        {
            findings.Add(SetupFinding.Warning(
                L.F("Wizard.Validate.Mods.NoModLikeSubfolders", subfolders.Count)));
        }
        else
        {
            findings.Add(SetupFinding.Info(L.F("Wizard.Validate.Mods.Found", subfolders.Count, modLike)));
        }

        bool isMo2 = IsMo2ModsFolder(modsFolder);
        bool isVortex = IsVortexStagingFolder(modsFolder);
        if (isMo2) findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Mods.RecognizedMo2")));
        if (isVortex) findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Mods.RecognizedVortex")));
        if (manager == SetupModManager.Vortex && isMo2)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Mods.ChoseVortexButMo2")));
        }
        if (manager == SetupModManager.MO2 && isVortex)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Mods.ChoseMo2ButVortex")));
        }
        return findings;
    }

    /// <summary>An MO2 instance keeps ModOrganizer.ini (portable) or profiles\ next to its mods folder.</summary>
    public static bool IsMo2ModsFolder(string modsFolder)
    {
        string? parent = Path.GetDirectoryName(modsFolder.TrimEnd('\\', '/'));
        return parent != null &&
               (File.Exists(Path.Combine(parent, "ModOrganizer.ini")) || Directory.Exists(Path.Combine(parent, "profiles")));
    }

    /// <summary>Vortex marks its staging folder with a <c>__vortex_staging_folder</c> file.</summary>
    public static bool IsVortexStagingFolder(string modsFolder) =>
        File.Exists(Path.Combine(modsFolder, "__vortex_staging_folder"));

    private static bool LooksLikeSingleMod(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Any(f => PluginExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)) ||
                   Directory.Exists(Path.Combine(folder, "meshes")) ||
                   Directory.Exists(Path.Combine(folder, "textures"));
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- MO2 modlist filter

    /// <summary>The modlist.txt of each profile of the MO2 instance that owns <paramref name="modsFolder"/>.</summary>
    public static List<string> FindMo2ProfileModlists(string? modsFolder)
    {
        if (string.IsNullOrWhiteSpace(modsFolder)) return new();
        try
        {
            string? instance = Path.GetDirectoryName(modsFolder.TrimEnd('\\', '/'));
            string profiles = instance == null ? string.Empty : Path.Combine(instance, "profiles");
            if (!Directory.Exists(profiles)) return new();
            return Directory.EnumerateDirectories(profiles)
                .Select(p => Path.Combine(p, "modlist.txt"))
                .Where(File.Exists)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new();
        }
    }

    public static List<SetupFinding> ModlistFilter(string? modlistPath, string? modsFolder)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(modlistPath) || !File.Exists(modlistPath))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.ModList.Select")));
            return findings;
        }

        HashSet<string> enabled;
        try { enabled = View_Models.VM_Mods.ParseEnabledModNames(File.ReadLines(modlistPath)); }
        catch (Exception ex)
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.ModList.Unreadable", ex.Message)));
            return findings;
        }

        if (string.IsNullOrWhiteSpace(modsFolder) || !Directory.Exists(modsFolder))
        {
            findings.Add(SetupFinding.Info(L.F("Wizard.Validate.ModList.EnabledCount", enabled.Count)));
            return findings;
        }

        var folderNames = Directory.EnumerateDirectories(modsFolder).Select(Path.GetFileName).ToList();
        int matched = folderNames.Count(n => n != null && enabled.Contains(n));
        if (enabled.Count > 0 && matched == 0)
        {
            findings.Add(SetupFinding.Error(
                L.T("Wizard.Validate.ModList.NoneMatched")));
        }
        else
        {
            findings.Add(SetupFinding.Info(L.F("Wizard.Validate.ModList.Matched", matched, folderNames.Count)));
        }
        return findings;
    }

    // ---------------------------------------------------------------- curated mugshots

    public static List<SetupFinding> MugshotsFolder(string? mugshotsFolder, string? modsFolder)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(mugshotsFolder))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Mugshots.SelectFolder")));
            return findings;
        }
        if (!Directory.Exists(mugshotsFolder))
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.FolderDoesNotExist", mugshotsFolder)));
            return findings;
        }

        List<string> topFolders;
        List<string> archives;
        try
        {
            topFolders = Directory.EnumerateDirectories(mugshotsFolder).ToList();
            archives = Directory.EnumerateFiles(mugshotsFolder, "*", SearchOption.AllDirectories)
                .Where(f => ArchiveExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex)
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.FolderUnreadable", ex.Message)));
            return findings;
        }

        if (archives.Count > 0)
        {
            findings.Add(SetupFinding.Warning(
                L.F("Wizard.Validate.Mugshots.Archives", archives.Count, Path.GetFileName(archives[0]))));
        }

        // Expected layout: <Mugshots>\<ModName>\<Plugin.esp>\<FormID>.png
        if (topFolders.Any(IsPluginNamed))
        {
            findings.Add(SetupFinding.Error(
                L.F("Wizard.Validate.Mugshots.IsSingleMod", Path.GetDirectoryName(mugshotsFolder.TrimEnd('\\', '/')))));
            return findings;
        }
        if (topFolders.Count == 0)
        {
            if (archives.Count == 0) findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Mugshots.Empty")));
            return findings;
        }

        var good = new List<string>();
        var nested = new List<string>();
        var empty = new List<string>();
        foreach (var folder in topFolders)
        {
            var children = SafeDirectories(folder);
            if (children.Any(IsPluginNamed)) good.Add(folder);
            else if (children.Any(c => SafeDirectories(c).Any(IsPluginNamed))) nested.Add(folder);
            else empty.Add(folder);
        }

        if (nested.Count > 0)
        {
            findings.Add(SetupFinding.Warning(
                L.F("Wizard.Validate.Mugshots.ExtraLevel", nested.Count, string.Join(", ", nested.Select(Path.GetFileName)))));
        }
        if (empty.Count > 0)
        {
            findings.Add(SetupFinding.Info(
                L.F("Wizard.Validate.Mugshots.NoPluginFolders", empty.Count, Path.GetFileName(empty[0]))));
        }

        var vanilla = good.Concat(nested).Select(Path.GetFileName)
            .FirstOrDefault(n => n != null && n.StartsWith("Vanilla", StringComparison.OrdinalIgnoreCase));
        if (vanilla != null)
        {
            findings.Add(SetupFinding.Info(
                L.F("Wizard.Validate.Mugshots.VanillaRename", vanilla)));
        }

        if (good.Count > 0 && !string.IsNullOrWhiteSpace(modsFolder) && Directory.Exists(modsFolder))
        {
            var modNames = new HashSet<string>(SafeDirectories(modsFolder).Select(Path.GetFileName).OfType<string>(),
                StringComparer.OrdinalIgnoreCase);
            var unmatched = good.Select(Path.GetFileName).OfType<string>()
                .Where(n => !modNames.Contains(n) && !string.Equals(n, "Base Game", StringComparison.OrdinalIgnoreCase))
                .ToList();
            findings.Add(SetupFinding.Info(L.F("Wizard.Validate.Mugshots.MatchedByName", good.Count - unmatched.Count, good.Count)));
            if (unmatched.Count > 0)
            {
                findings.Add(SetupFinding.Info(
                    L.F("Wizard.Validate.Mugshots.NotMatchedByName", string.Join(", ", unmatched.Take(5)), (unmatched.Count > 5 ? ", ..." : ""))));
            }
        }
        else if (good.Count > 0)
        {
            findings.Add(SetupFinding.Info(L.F("Wizard.Validate.Mugshots.Found", good.Count)));
        }
        else if (nested.Count == 0)
        {
            findings.Add(SetupFinding.Warning(L.T("Wizard.Validate.Mugshots.NoExpectedLayout")));
        }
        return findings;
    }

    private static bool IsPluginNamed(string folder) =>
        PluginExtensions.Contains(Path.GetExtension(folder), StringComparer.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- generated-mugshot folders

    public static List<SetupFinding> WritableFolder(string? folder, string what)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(folder))
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.Writable.Select", what)));
            return findings;
        }
        if (!CanWriteTo(NearestExistingAncestor(folder) ?? folder))
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.Writable.NotWritable", folder)));
        }
        if (folder.Any(c => c > 127))
        {
            findings.Add(SetupFinding.Warning(L.T("Wizard.Validate.Writable.NonEnglishPath")));
        }
        return findings;
    }

    // ---------------------------------------------------------------- output

    /// <summary>Same rule as the patcher: a bare name is created inside the mods folder.</summary>
    public static string? ResolveOutputDirectory(string? outputDirectory, string? modsFolder)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory)) return null;
        if (Path.IsPathRooted(outputDirectory)) return outputDirectory;
        return string.IsNullOrWhiteSpace(modsFolder) ? null : Path.Combine(modsFolder, outputDirectory);
    }

    public static List<SetupFinding> OutputDirectory(string? outputDirectory, string? modsFolder, string? dataFolder,
        SetupModManager manager)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Output.Enter")));
            return findings;
        }

        string withoutDrive = Path.IsPathRooted(outputDirectory)
            ? outputDirectory.Substring(Path.GetPathRoot(outputDirectory)?.Length ?? 0)
            : outputDirectory;
        var invalid = Path.GetInvalidFileNameChars().Except(new[] { '\\', '/' }).ToHashSet();
        if (withoutDrive.Any(invalid.Contains))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Output.InvalidChars")));
            return findings;
        }
        if (outputDirectory.IndexOfAny(new[] { '{', '}' }) >= 0)
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Output.CurlyBraces")));
            return findings;
        }

        string? resolved = ResolveOutputDirectory(outputDirectory, modsFolder);
        if (resolved == null)
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Output.BareNameNoModsFolder")));
            return findings;
        }

        if (!string.IsNullOrWhiteSpace(dataFolder) &&
            (PathsEqual(resolved, dataFolder) || InstallLocationCheck.IsInside(resolved, dataFolder)))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Output.InDataFolder")));
            return findings;
        }
        if (!string.IsNullOrWhiteSpace(modsFolder) && PathsEqual(resolved, modsFolder))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Output.IsModsFolder")));
            return findings;
        }
        if (!string.IsNullOrWhiteSpace(modsFolder) && InstallLocationCheck.IsInside(resolved, modsFolder))
        {
            string relative = Path.GetRelativePath(modsFolder, resolved);
            if (relative.Contains(Path.DirectorySeparatorChar) || relative.Contains(Path.AltDirectorySeparatorChar))
            {
                findings.Add(SetupFinding.Warning(L.T("Wizard.Validate.Output.InsideAnotherMod")));
            }
        }

        if (!CanWriteTo(NearestExistingAncestor(resolved) ?? resolved))
        {
            findings.Add(SetupFinding.Error(L.F("Wizard.Validate.Output.NotWritable", resolved)));
            return findings;
        }

        findings.Add(SetupFinding.Info(L.F("Wizard.Validate.Output.WillBeWrittenTo", resolved)));
        if (manager == SetupModManager.Vortex)
        {
            if (!string.IsNullOrWhiteSpace(modsFolder) && !InstallLocationCheck.IsInside(resolved, modsFolder))
            {
                findings.Add(SetupFinding.Warning(L.T("Wizard.Validate.Output.VortexStaging")));
            }
            findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Output.VortexDeploy")));
        }
        else if (manager == SetupModManager.MO2)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.Validate.Output.Mo2Enable")));
        }
        return findings;
    }

    public static List<SetupFinding> OutputPluginName(string? pluginName, IReadOnlyCollection<string>? loadOrderFileNames)
    {
        var findings = new List<SetupFinding>();
        if (string.IsNullOrWhiteSpace(pluginName))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Plugin.Enter")));
            return findings;
        }
        if (pluginName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Plugin.InvalidChars")));
            return findings;
        }

        string extension = Path.GetExtension(pluginName);
        string stem = PluginExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(pluginName)
            : pluginName;
        if (string.IsNullOrWhiteSpace(stem))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.Validate.Plugin.Enter")));
            return findings;
        }

        string fileName = stem + ".esp";
        findings.Add(SetupFinding.Info(L.F("Wizard.Validate.Plugin.WillBe", fileName)));
        if (loadOrderFileNames != null && loadOrderFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
        {
            findings.Add(SetupFinding.Warning(
                L.F("Wizard.Validate.Plugin.AlreadyInLoadOrder", fileName)));
        }
        return findings;
    }

    // ---------------------------------------------------------------- helpers

    internal static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static bool CanWriteTo(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return false;
            string probe = Path.Combine(directory, $".npc2-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? NearestExistingAncestor(string path)
    {
        try
        {
            var dir = new DirectoryInfo(path);
            while (dir != null && !dir.Exists) dir = dir.Parent;
            return dir?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static List<string> SafeDirectories(string folder)
    {
        try { return Directory.EnumerateDirectories(folder).ToList(); }
        catch { return new(); }
    }

    private static bool IsUnderSpecialFolder(string path, Environment.SpecialFolder folder)
    {
        string root = Environment.GetFolderPath(folder);
        return !string.IsNullOrEmpty(root) && InstallLocationCheck.IsInside(path, root);
    }

    private static bool IsUnderOneDrive(string path)
    {
        string? oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        return (!string.IsNullOrEmpty(oneDrive) && InstallLocationCheck.IsInside(path, oneDrive)) ||
               path.Contains(@"\OneDrive\", StringComparison.OrdinalIgnoreCase);
    }
}
