using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>A filter saved under a name, and the file it came from.</summary>
public sealed record NpcFilterCombination(string Name, NpcFilterGroup Query, string FilePath);

/// <summary>The saved filters in the <c>NPCFilters</c> folder next to the app, one JSON file each.
/// N.P.C.2 ships none; every file there is the user's own or one they were given.</summary>
public sealed class NpcFilterStore
{
    public const string FolderName = "NPCFilters";

    public NpcFilterStore() : this(Path.Combine(AppContext.BaseDirectory, FolderName)) { }

    internal NpcFilterStore(string directory) => Directory = directory;

    public string Directory { get; }

    /// <summary>Sorted by name.</summary>
    public IReadOnlyList<NpcFilterCombination> Combinations { get; private set; } = [];

    /// <summary>One line per file that was skipped, with the reason.</summary>
    public IReadOnlyList<string> Problems { get; private set; } = [];

    public NpcFilterCombination? Find(string name) =>
        Combinations.FirstOrDefault(c => c.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    public void Reload()
    {
        var combinations = new Dictionary<string, NpcFilterCombination>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        try
        {
            if (System.IO.Directory.Exists(Directory))
            {
                foreach (var file in System.IO.Directory.GetFiles(Directory, "*.json")
                             .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var (name, query) = NpcFilterJson.Read(File.ReadAllText(file));
                        if (combinations.TryGetValue(name, out var first))
                            throw new FormatException(L.F("Npcs.Combinations.Problem.DuplicateName",
                                name, Path.GetFileName(first.FilePath)));
                        combinations.Add(name, new NpcFilterCombination(name, query, file));
                    }
                    catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
                    {
                        problems.Add($"{Path.GetFileName(file)}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"{Directory}: {ex.Message}");
        }

        Combinations = combinations.Values.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Problems = problems;
    }

    /// <summary>Writes the filter, replacing the one of the same name, and reloads the folder.</summary>
    public void Save(string name, NpcFilterGroup query)
    {
        name = name.Trim();
        System.IO.Directory.CreateDirectory(Directory);
        var path = Find(name)?.FilePath ?? UnusedPathFor(name);

        // Written beside the target first, so that a failure can't leave a half-written filter.
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, NpcFilterJson.Write(name, query));
        File.Move(temporary, path, overwrite: true);
        Reload();
    }

    public void Delete(NpcFilterCombination combination)
    {
        File.Delete(combination.FilePath);
        Reload();
    }

    private string UnusedPathFor(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var stem = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim('.', ' ');
        if (stem.Length > 80) stem = stem[..80].TrimEnd('.', ' ');
        // Windows reserves CON, NUL, COM1 and the like, with any extension.
        if (stem.Length == 0 || IsReserved(stem.Split('.')[0])) stem = "Filter_" + stem;

        var path = Path.Combine(Directory, stem + ".json");
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(Directory, $"{stem} ({i}).json");
        return path;
    }

    private static bool IsReserved(string stem)
    {
        stem = stem.Trim().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" ||
               (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
    }
}
