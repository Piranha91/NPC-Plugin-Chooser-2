using System.IO;
using System.Text;
using Microsoft.Win32;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Localization;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;

namespace NPC_Plugin_Chooser_2.BackEnd;

public class EasyNpcTranslator
{
    private readonly EnvironmentStateProvider _environmentStateProvider;
    private readonly NpcConsistencyProvider _consistencyProvider;
    private readonly Lazy<VM_NpcSelectionBar> _lazyNpcSelectionBar;
    private readonly Lazy<VM_Mods> _lazyModListVM;
    private readonly Settings _settings;
    private readonly Lazy<VM_Settings> _lazySettingsVM;

    // Table statuses, in the order rows are listed: problems first, unchanged last.
    // Shown in the table only (never written to a profile); SortRows compares them in the language in use.
    private static string StatusUnreadable => L.T("Dialogs.EasyNpcTransfer.Status.Unreadable");
    private static string StatusSkipped => L.T("Dialogs.EasyNpcTransfer.Status.Skipped");
    private static string StatusWarning => L.T("Dialogs.EasyNpcTransfer.Status.Warning");
    internal static string StatusFirstMatch => L.T("Dialogs.EasyNpcTransfer.Status.FirstMatch");
    private static string[] StatusOrder =>
        [StatusUnreadable, StatusSkipped, StatusWarning, StatusFirstMatch];

    /// <summary>One NPC2 selection converted for export: <see cref="Entry"/> on success, else <see cref="Error"/>.</summary>
    private sealed record ExportResult(FormKey Npc, string ModName, EasyNpcProfileEntry? Entry, string Error);

    public EasyNpcTranslator(EnvironmentStateProvider environmentStateProvider,
        NpcConsistencyProvider consistencyProvider,
        Lazy<VM_NpcSelectionBar> lazyNpcSelectionBar, Lazy<VM_Mods> lazyModListVM,
        Settings settings, Lazy<VM_Settings> lazySettingsVM)
    {
        _environmentStateProvider = environmentStateProvider;
        _consistencyProvider = consistencyProvider;
        _lazyNpcSelectionBar = lazyNpcSelectionBar;
        _lazyModListVM = lazyModListVM;
        _settings = settings;
        _lazySettingsVM = lazySettingsVM;
    }

    public void ImportEasyNpc() => Import(autosave: false);
    public void ImportEasyNpcAutosave() => Import(autosave: true);

    private void Import(bool autosave)
    {
        var dialog = new OpenFileDialog
        {
            Filter = autosave ? L.T("Dialogs.EasyNpcTransfer.FileFilter.Autosave")
                : L.T("Dialogs.EasyNpcTransfer.FileFilter.ProfileOrAll"),
            Title = autosave ? L.T("Dialogs.EasyNpcTransfer.OpenAutosave.Title") : L.T("Dialogs.EasyNpcTransfer.OpenProfile.Title"),
            CheckFileExists = true
        };
        if (autosave)
        {
            dialog.FileName = "Profile.log";
            dialog.InitialDirectory = Auxilliary.GetSafeInitialDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyNPC"));
        }
        if (dialog.ShowDialog() != true) return;

        var issues = new List<EasyNpcIssue>();
        List<EasyNpcProfileEntry> entries;
        try
        {
            entries = EasyNpcProfile.Parse(EasyNpcProfile.ReadLines(dialog.FileName), autosave, issues);
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError(L.F("Dialogs.EasyNpcTransfer.ReadError.Message", dialog.FileName, ex.Message),
                L.T("Dialogs.EasyNpcTransfer.ReadError.Title"));
            return;
        }
        if (entries.Count == 0 && issues.Count == 0)
        {
            ScrollableMessageBox.Show(L.T("Dialogs.EasyNpcTransfer.ImportEmpty.Message"), L.T("Dialogs.EasyNpcTransfer.ImportEmpty.Title"));
            return;
        }

        var mods = SnapshotMods();
        var names = NpcNames();
        var rows = issues.Select(issue => IssueRow(issue, names)).ToList();
        var pending = new List<(EasyNpcProfileEntry Entry, ModSetting Mod, bool Ambiguous)>();
        foreach (var entry in entries)
        {
            var match = EasyNpcTransfer.FindImportCandidates(entry, mods);
            var current = _consistencyProvider.GetSelectedMod(entry.NpcKey);
            var currentText = DescribeSelection(current.ModName, current.SourceNpcFormKey, entry.NpcKey, names);
            if (match.Candidates.Count == 0)
            {
                rows.Add(new(StatusSkipped, NpcName(entry.NpcKey, names), entry.NpcKey.ToString(), currentText, "",
                    entry.FacePlugin.FileName, FaceGenName(entry), entry.DefaultPlugin.FileName, match.Error));
                continue;
            }

            var mod = match.Candidates[0];
            ModKey? currentDefault = _settings.EasyNpcDefaultPlugins.TryGetValue(entry.NpcKey, out var d) ? d : (ModKey?)null;
            var notes = new List<string>();
            if (match.Warning.Length > 0) notes.Add(match.Warning);
            if (match.IsAmbiguous)
                notes.Add(L.F("Dialogs.EasyNpcTransfer.Note.AlsoProvidedBy",
                    string.Join(", ", match.Candidates.Skip(1).Select(m => m.DisplayName))));
            bool unchanged = notes.Count == 0 &&
                             EasyNpcTransfer.IsUnchanged(match.Entry, mod, current, currentDefault);
            string status = match.IsAmbiguous ? StatusFirstMatch
                : match.Warning.Length > 0 ? StatusWarning
                : unchanged ? L.T("Dialogs.EasyNpcTransfer.Status.Unchanged") : L.T("Dialogs.EasyNpcTransfer.Status.WillChange");
            rows.Add(new(status, NpcName(entry.NpcKey, names), entry.NpcKey.ToString(), currentText, mod.DisplayName,
                match.Entry.FacePlugin.FileName, FaceGenName(match.Entry), match.Entry.DefaultPlugin.FileName,
                string.Join(" ", notes))
            {
                IsApplicable = true, IsUnchanged = unchanged, IsAmbiguous = match.IsAmbiguous
            });
            pending.Add((match.Entry, mod, match.IsAmbiguous));
        }

        var notesText = new List<string> { L.T("Dialogs.EasyNpcTransfer.Import.NoteKeepCurrent") };
        if (autosave)
            notesText.Insert(0, L.T("Dialogs.EasyNpcTransfer.Import.NoteAutosave"));
        var options = new EasyNpcTransferWindowOptions(
            autosave ? L.T("Dialogs.EasyNpcTransfer.Import.TitleAutosave") : L.T("Dialogs.EasyNpcTransfer.Import.TitleProfile"),
            L.T("Dialogs.EasyNpcTransfer.Import.Confirm"), "Dialogs.EasyNpcTransfer.Summary.WillChange",
            L.T("Dialogs.EasyNpcTransfer.Import.CurrentHeader"), L.T("Dialogs.EasyNpcTransfer.Import.NewHeader"), notesText);
        if (!EasyNpcTransferWindow.Confirm(options, SortRows(rows), out var useFirstMatch)) return;

        int applied = 0;
        foreach (var (entry, mod, ambiguous) in pending)
        {
            if (ambiguous && !useFirstMatch) continue;
            _settings.EasyNpcDefaultPlugins[entry.NpcKey] = entry.DefaultPlugin;
            // Snapshots share this dictionary with the VM; exact plugin choices survive even
            // when the selected mod is unchanged. Persist them before the throttled settings save.
            EasyNpcTransfer.ApplyPluginChoice(entry, mod);
            _consistencyProvider.SetSelectedMod(entry.NpcKey, mod.DisplayName, entry.NpcKey, suppressSaveRequest: true);
            applied++;
        }
        _lazyModListVM.Value.SaveModSettingsToModel();
        _lazySettingsVM.Value.RequestThrottledSave();
        _lazyNpcSelectionBar.Value.ApplyFilter(false);
        _lazyNpcSelectionBar.Value.RefreshCurrentNpcAppearanceSources();
        ScrollableMessageBox.Show(L.F("Dialogs.EasyNpcTransfer.ImportComplete.Message", applied),
            L.T("Dialogs.EasyNpcTransfer.ImportComplete.Title"));
    }

    public void ExportEasyNpc()
    {
        if (!HasSelections()) return;
        var results = BuildExportResults(null, addMissing: true);
        var entries = results.Where(r => r.Entry != null).ToList();
        if (results.Any(r => r.Entry == null))
        {
            var names = NpcNames();
            var rows = results.Select(r => r.Entry == null
                ? new EasyNpcTransferRow(StatusSkipped, NpcName(r.Npc, names), r.Npc.ToString(), "", r.ModName,
                    "", "", "", r.Error)
                : EntryRow(L.T("Dialogs.EasyNpcTransfer.Status.WillExport"), r, names, "") with { IsApplicable = true }).ToList();
            var options = new EasyNpcTransferWindowOptions(L.T("Dialogs.EasyNpcTransfer.Export.Title"), L.T("Common.Save"),
                "Dialogs.EasyNpcTransfer.Summary.WillBeExported",
                null, L.T("Dialogs.EasyNpcTransfer.Export.NewHeader"), [L.T("Dialogs.EasyNpcTransfer.Export.NoteSkipped")]);
            if (!EasyNpcTransferWindow.Confirm(options, SortRows(rows), out _)) return;
        }
        if (entries.Count == 0) return;
        var dialog = new SaveFileDialog
        {
            Filter = L.T("Dialogs.EasyNpcTransfer.FileFilter.Profile"),
            DefaultExt = ".txt",
            Title = L.T("Dialogs.EasyNpcTransfer.SaveExport.Title"),
            FileName = "EasyNPC_Profile_Export.txt"
        };
        if (dialog.ShowDialog() != true || !CanWriteProfile(dialog.FileName)) return;
        WriteProfile(dialog.FileName, entries.Select(r => r.Entry!.Serialize()),
            L.F("Dialogs.EasyNpcTransfer.Exported.Summary", entries.Count));
    }

    public Task UpdateEasyNpcProfile(bool addMissingNPCs)
    {
        UpdateProfile(addMissingNPCs);
        return Task.CompletedTask;
    }

    private void UpdateProfile(bool addMissing)
    {
        if (!HasSelections()) return;
        var open = new OpenFileDialog
        {
            Filter = L.T("Dialogs.EasyNpcTransfer.FileFilter.ProfileOrAll"),
            Title = L.T("Dialogs.EasyNpcTransfer.OpenProfileToUpdate.Title"),
            CheckFileExists = true
        };
        if (open.ShowDialog() != true || !CanWriteProfile(open.FileName)) return;
        List<string> original;
        List<EasyNpcProfileEntry> existing;
        try
        {
            original = EasyNpcProfile.ReadLines(open.FileName);
            // Line-level problems are reported by UpdateLines, which knows what it left unchanged.
            existing = EasyNpcProfile.Parse(original, autosave: false, new List<EasyNpcIssue>());
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError(L.F("Dialogs.EasyNpcTransfer.ReadError.Message", open.FileName, ex.Message),
                L.T("Dialogs.EasyNpcTransfer.ReadError.Title"));
            return;
        }

        var results = BuildExportResults(existing.ToDictionary(e => e.NpcKey), addMissing);
        var issues = new List<EasyNpcIssue>();
        var changes = new List<EasyNpcLineChange>();
        var updated = EasyNpcProfile.UpdateLines(original,
            results.Where(r => r.Entry != null).ToDictionary(r => r.Npc, r => r.Entry!), addMissing, issues,
            out var updatedCount, out var addedCount, changes);

        var names = NpcNames();
        var byNpc = results.ToDictionary(r => r.Npc);
        var rows = issues.Select(issue => IssueRow(issue, names)).ToList();
        rows.AddRange(results.Where(r => r.Entry == null).Select(r =>
            new EasyNpcTransferRow(StatusSkipped, NpcName(r.Npc, names), r.Npc.ToString(), "", r.ModName,
                "", "", "", r.Error)));
        foreach (var change in changes)
        {
            var result = byNpc[change.After.NpcKey] with { Entry = change.After };
            var status = change.Kind switch
            {
                EasyNpcLineChangeKind.Added => L.T("Dialogs.EasyNpcTransfer.Status.WillAdd"),
                EasyNpcLineChangeKind.Updated => L.T("Dialogs.EasyNpcTransfer.Status.WillUpdate"),
                _ => L.T("Dialogs.EasyNpcTransfer.Status.Unchanged")
            };
            rows.Add(EntryRow(status, result, names,
                    change.Before == null ? L.T("Dialogs.EasyNpcTransfer.NotInProfile") : DescribeEntry(change.Before))
                with { IsApplicable = true, IsUnchanged = change.Kind == EasyNpcLineChangeKind.Unchanged });
        }

        var options = new EasyNpcTransferWindowOptions(L.T("Dialogs.EasyNpcTransfer.Update.Title"), L.T("Common.Save"),
            "Dialogs.EasyNpcTransfer.Summary.WillChange",
            L.T("Dialogs.EasyNpcTransfer.Update.CurrentHeader"), L.T("Dialogs.EasyNpcTransfer.Export.NewHeader"),
            [L.T("Dialogs.EasyNpcTransfer.Update.Note")]);
        if (!EasyNpcTransferWindow.Confirm(options, SortRows(rows), out _)) return;

        var save = new SaveFileDialog
        {
            Filter = L.T("Dialogs.EasyNpcTransfer.FileFilter.Profile"),
            DefaultExt = ".txt",
            Title = L.T("Dialogs.EasyNpcTransfer.SaveUpdated.Title"),
            FileName = Path.GetFileName(open.FileName),
            InitialDirectory = Auxilliary.GetSafeInitialDirectory(Path.GetDirectoryName(open.FileName))
        };
        if (save.ShowDialog() != true || !CanWriteProfile(save.FileName)) return;
        WriteProfile(save.FileName, updated, L.F("Dialogs.EasyNpcTransfer.Updated.Summary", updatedCount, addedCount));
    }

    private bool HasSelections()
    {
        if (_settings.SelectedAppearanceMods.Count > 0) return true;
        ScrollableMessageBox.Show(L.T("Dialogs.EasyNpcTransfer.NothingToExport.Message"),
            L.T("Dialogs.EasyNpcTransfer.NothingToExport.Title"));
        return false;
    }

    private List<ExportResult> BuildExportResults(
        IReadOnlyDictionary<FormKey, EasyNpcProfileEntry>? existing, bool addMissing)
    {
        var results = new List<ExportResult>();
        var mods = SnapshotMods().ToDictionary(mod => mod.DisplayName);
        var exclusions = new HashSet<ModKey>(_lazySettingsVM.Value.ExclusionSelectorViewModel.SaveToModel());
        foreach (var (npc, choice) in _settings.SelectedAppearanceMods)
        {
            if (string.IsNullOrEmpty(choice.ModName)) continue;
            ExportResult Fail(string error) => new(npc, choice.ModName, null, error);
            if (existing != null && !existing.ContainsKey(npc) && !addMissing)
            {
                results.Add(Fail(L.T("Dialogs.EasyNpcTransfer.Error.AbsentFromProfile")));
                continue;
            }
            if (!mods.TryGetValue(choice.ModName, out var mod))
            {
                results.Add(Fail(L.F("Dialogs.EasyNpcTransfer.Error.SelectedModNotFound", choice.ModName)));
                continue;
            }
            ModKey defaultPlugin;
            if (existing != null && existing.TryGetValue(npc, out var saved)) defaultPlugin = saved.DefaultPlugin;
            else if (!TryGetDefaultPlugin(npc, exclusions, out defaultPlugin, out var defaultError))
            {
                results.Add(Fail(defaultError!));
                continue;
            }
            // TryCreateEntry also rejects shared faces (a donor NPC EasyNPC cannot express).
            results.Add(EasyNpcTransfer.TryCreateEntry(npc, choice, mod, defaultPlugin, out var entry, out var error)
                ? new(npc, choice.ModName, entry, "")
                : Fail(error));
        }
        return results;
    }

    /// <summary>Mod entries in mod-list order (the order "first match" refers to), detached from
    /// the VMs except for the collections shared by reference.</summary>
    private List<ModSetting> SnapshotMods() => _lazyModListVM.Value.AllModSettings
        .Select(vm => new ModSetting
        {
            DisplayName = vm.DisplayName,
            CorrespondingModKeys = vm.CorrespondingModKeys.ToList(),
            CorrespondingFolderPaths = vm.CorrespondingFolderPaths.ToList(),
            IsFaceGenOnlyEntry = vm.IsFaceGenOnlyEntry,
            FaceGenOnlyNpcFormKeys = vm.FaceGenOnlyNpcFormKeys,
            NpcFormKeys = vm.NpcFormKeys,
            AvailablePluginsForNpcs = vm.AvailablePluginsForNpcs,
            NpcPluginDisambiguation = vm.NpcPluginDisambiguation
        }).ToList();

    private Dictionary<FormKey, string> NpcNames()
    {
        var names = new Dictionary<FormKey, string>();
        foreach (var npc in _lazyNpcSelectionBar.Value.AllNpcs) names.TryAdd(npc.NpcFormKey, npc.DisplayName);
        return names;
    }

    private static string NpcName(FormKey npc, IReadOnlyDictionary<FormKey, string> names) =>
        names.TryGetValue(npc, out var name) ? name : L.T("Dialogs.EasyNpcTransfer.NotInNpcList");

    private static string DescribeSelection(string? modName, FormKey source, FormKey npc,
        IReadOnlyDictionary<FormKey, string> names)
    {
        if (string.IsNullOrEmpty(modName)) return L.T("Dialogs.EasyNpcTransfer.Unassigned");
        return source == npc ? modName : L.F("Dialogs.EasyNpcTransfer.FaceOf", modName, NpcName(source, names));
    }

    private static string FaceGenName(EasyNpcProfileEntry entry) =>
        EasyNpcProfile.TryGetFaceModName(entry.FaceMod, out var name) ? name : entry.FaceMod;

    private static string DescribeEntry(EasyNpcProfileEntry entry) =>
        entry.FaceMod.Length > 0
            ? L.F("Dialogs.EasyNpcTransfer.WithFaceGen", entry.FacePlugin.FileName, FaceGenName(entry))
            : entry.FacePlugin.FileName;

    private static EasyNpcTransferRow EntryRow(string status, ExportResult result,
        IReadOnlyDictionary<FormKey, string> names, string current) =>
        new(status, NpcName(result.Npc, names), result.Npc.ToString(), current, result.ModName,
            result.Entry!.FacePlugin.FileName, FaceGenName(result.Entry), result.Entry.DefaultPlugin.FileName, "");

    private static EasyNpcTransferRow IssueRow(EasyNpcIssue issue, IReadOnlyDictionary<FormKey, string> names) =>
        issue.Npc is { } npc
            ? new(StatusSkipped, NpcName(npc, names), npc.ToString(), "", "", "", "", "",
                issue.Line is { } line ? L.F("Dialogs.EasyNpcTransfer.IssueLineMessage", line, issue.Message) : issue.Message)
            : new(StatusUnreadable, L.F("Dialogs.EasyNpcTransfer.IssueLine", issue.Line), "", "", "", "", "", "", issue.Message);

    private static List<EasyNpcTransferRow> SortRows(IEnumerable<EasyNpcTransferRow> rows) => rows
        .OrderBy(r => Array.IndexOf(StatusOrder, r.Status) is var i and >= 0 ? i : StatusOrder.Length)
        .ThenBy(r => r.IsUnchanged)
        .ThenBy(r => r.Npc, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    private static bool CanWriteProfile(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".log", StringComparison.OrdinalIgnoreCase)) return true;
        ScrollableMessageBox.Show(L.T("Dialogs.EasyNpcTransfer.AutosaveReadOnly.Message"),
            L.T("Dialogs.EasyNpcTransfer.AutosaveReadOnly.Title"));
        return false;
    }

    private static void WriteProfile(string path, IEnumerable<string> lines, string summary)
    {
        try
        {
            File.WriteAllLines(path, lines, new UTF8Encoding(false));
            ScrollableMessageBox.Show(L.F("Dialogs.EasyNpcTransfer.Saved.Message", summary, path),
                L.T("Dialogs.EasyNpcTransfer.Saved.Title"));
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError(L.F("Dialogs.EasyNpcTransfer.SaveError.Message", path, ex.Message),
                L.T("Dialogs.EasyNpcTransfer.SaveError.Title"));
        }
    }

    private bool TryGetDefaultPlugin(FormKey npcFormKey, ICollection<ModKey> excludedDefaultPlugins, out ModKey defaultPlugin, out string? errorMessage)
    {
        defaultPlugin = default;
        errorMessage = null;
        string formString = $"{npcFormKey.ModKey.FileName}#{npcFormKey.IDString()}";

        if (_settings.EasyNpcDefaultPlugins.TryGetValue(npcFormKey, out var presetDefaultPlugin))
        {
            defaultPlugin = presetDefaultPlugin;
        }
        else
        {
            if (_environmentStateProvider.LinkCache == null)
            {
                errorMessage = L.F("Dialogs.EasyNpcTransfer.Error.NoLinkCache", formString);
                return false;
            }

            var contexts = _environmentStateProvider.LinkCache.ResolveAllContexts<INpc, INpcGetter>(npcFormKey);
            if (!contexts.Any())
            {
                errorMessage = L.F("Dialogs.EasyNpcTransfer.Error.NoContext", formString);
                return false;
            }

            foreach (var context in contexts)
            {
                if (!excludedDefaultPlugins.Contains(context.ModKey))
                {
                    defaultPlugin = context.ModKey;
                    break;
                }
            }
        }

        if (defaultPlugin.IsNull)
        {
            errorMessage = L.F("Dialogs.EasyNpcTransfer.Error.NoDefaultPlugin", formString);
            return false;
        }

        return true;
    }
}
