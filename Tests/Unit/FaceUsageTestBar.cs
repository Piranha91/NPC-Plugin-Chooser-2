using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Builds a <see cref="VM_NpcSelectionBar"/> with NPCs, mods and tiles but without a game environment,
/// for <see cref="FaceUsageTileTests"/> and <see cref="JumpToNpcTests"/>.
/// </summary>
internal static class FaceUsageTestBar
{
    internal static readonly ModKey Skyrim = ModKey.FromFileName("Skyrim.esm");
    internal static FormKey NpcKey(uint id) => new(Skyrim, id);

    internal static VM_NpcsMenuSelection MakeNpc(
        FormKey key,
        string displayName,
        bool isInLoadOrder = true,
        Gender gender = Gender.Female,
        FormKey? templateFormKey = null,
        params VM_ModSetting[] mods)
    {
        var npc = Reflect.Uninitialized<VM_NpcsMenuSelection>();
        Reflect.SetField(npc, "<NpcFormKey>k__BackingField", key);
        Reflect.SetField(npc, "<NpcFormKeyString>k__BackingField", key.ToString());
        Reflect.SetField(npc, "DisplayName", displayName);
        Reflect.SetField(npc, "NpcName", displayName);
        Reflect.SetField(npc, "<HasInGameName>k__BackingField", true);
        Reflect.SetField(npc, "NpcEditorId", displayName);
        Reflect.SetField(npc, "FormIdString", isInLoadOrder ? key.IDString() : string.Empty);
        npc.IsInLoadOrder = isInLoadOrder;
        npc.IsTreeExpanded = true;
        Reflect.SetField(npc, "TreeGuides", Array.Empty<bool>());
        Reflect.SetField(npc, "AppearanceMods", new ObservableCollection<VM_ModSetting>(mods));
        if (templateFormKey.HasValue && !templateFormKey.Value.IsNull)
        {
            npc.WinningOverrideHasTemplate = true;
            npc.BaseRecordHasTemplate = true;
        }
        npc.NpcData = new NpcDisplayData
        {
            FormKey = key,
            EditorID = displayName,
            IsInLoadOrder = isInLoadOrder,
            Gender = gender,
            IsTemplateUser = templateFormKey.HasValue && !templateFormKey.Value.IsNull,
            TemplateFormKey = templateFormKey ?? FormKey.Null
        };
        foreach (var mod in mods)
        {
            mod.NpcFormKeysToDisplayName[key] = displayName;
        }
        return npc;
    }

    internal static VM_ModSetting MakeMod(string name)
    {
        var mod = Reflect.Uninitialized<VM_ModSetting>();
        Reflect.SetField(mod, "DisplayName", name);
        Reflect.SetField(mod, "CorrespondingFolderPaths", new ObservableCollection<string> { name });
        mod.NpcFormKeysToDisplayName = new();
        mod.NpcFormKeysToNotifications = new();
        return mod;
    }

    internal static (VM_NpcSelectionBar Bar, NpcConsistencyProvider Provider, List<VM_NpcsMenuSelection?> Scrolled)
        MakeBar(Settings settings, params VM_NpcsMenuSelection[] npcs)
    {
        var allMods = npcs.SelectMany(n => n.AppearanceMods).Distinct().ToList();
        var modsVm = Reflect.Uninitialized<VM_Mods>();
        Reflect.SetField(modsVm, "_allModSettingsInternal", allMods);

        var provider = new NpcConsistencyProvider(settings, new Lazy<VM_Settings>(() => null!));
        var scrollSubject = new BehaviorSubject<VM_NpcsMenuSelection?>(null);
        var scrolled = new List<VM_NpcsMenuSelection?>();
        scrollSubject.Skip(1).Subscribe(scrolled.Add);

        var bar = Reflect.Uninitialized<VM_NpcSelectionBar>();
        Reflect.SetField(bar, "_settings", settings);
        Reflect.SetField(bar, "_lazyModsVm", new Lazy<VM_Mods>(() => modsVm));
        Reflect.SetField(bar, "_consistencyProvider", provider);
        Reflect.SetField(bar, "_navigationHistory", new VM_NavigationHistory());
        Reflect.SetField(bar, "_hiddenModNames", new HashSet<string>());
        Reflect.SetField(bar, "_hiddenModsPerNpc", new Dictionary<FormKey, HashSet<string>>());
        Reflect.SetField(bar, "_downloadedMugshotData", new Dictionary<FormKey, List<(string, string)>>());
        Reflect.SetField(bar, "_baseRecordIsTemplateSources", new HashSet<FormKey>());
        Reflect.SetField(bar, "_winOverrideIsTemplateSources", new HashSet<FormKey>());
        Reflect.SetField(bar, "_appModUsedAsTemplateSources", new HashSet<FormKey>());
        Reflect.SetField(bar, "_nameGroupLeaders", new Dictionary<string, VM_NpcsMenuSelection>(StringComparer.OrdinalIgnoreCase));
        Reflect.SetField(bar, "_requestScrollToNpcSubject", scrollSubject);
        Reflect.SetField(bar, "<AllNpcs>k__BackingField", npcs.ToList());
        Reflect.SetField(bar, "<FilteredNpcs>k__BackingField", new ObservableCollection<VM_NpcsMenuSelection>());
        Reflect.SetField(bar, "_npcVmLookup", npcs.ToDictionary(n => n.NpcFormKey));

        // Seed default filter properties (uninitialized leaves bools false and strings null).
        Reflect.SetField(bar, "SearchText1", string.Empty);
        Reflect.SetField(bar, "SearchText2", string.Empty);
        Reflect.SetField(bar, "SearchText3", string.Empty);
        Reflect.SetField(bar, "SearchType1", NpcSearchType.Name);
        Reflect.SetField(bar, "SearchType2", NpcSearchType.InAppearanceMod);
        Reflect.SetField(bar, "SearchType3", NpcSearchType.Group);
        Reflect.SetField(bar, "SearchInversion1", FilterInversionType.Is);
        Reflect.SetField(bar, "SearchInversion2", FilterInversionType.Is);
        Reflect.SetField(bar, "SearchInversion3", FilterInversionType.Is);
        Reflect.SetField(bar, "SelectedGenderFilter1", GenderFilterType.Any);
        Reflect.SetField(bar, "SelectedGenderFilter2", GenderFilterType.Any);
        Reflect.SetField(bar, "SelectedGenderFilter3", GenderFilterType.Any);
        Reflect.SetField(bar, "SelectedUniquenessFilter1", UniquenessFilterType.Any);
        Reflect.SetField(bar, "SelectedUniquenessFilter2", UniquenessFilterType.Any);
        Reflect.SetField(bar, "SelectedUniquenessFilter3", UniquenessFilterType.Any);
        Reflect.SetField(bar, "CurrentSearchLogic", SearchLogic.AND);
        Reflect.SetField(bar, "ShowSingleOptionNpcs", true);
        Reflect.SetField(bar, "ShowUnloadedNpcs", true);
        Reflect.SetField(bar, "ShowSkyPatcherTemplates", false);
        bar.NavigationWarningHandler = (msg, title) =>
            throw new InvalidOperationException($"unexpected navigation warning: {title}: {msg}");

        return (bar, provider, scrolled);
    }

    internal static VM_NpcsMenuMugshot MakeTile(
        VM_NpcSelectionBar bar,
        NpcConsistencyProvider provider,
        FormKey targetNpc,
        FormKey sourceNpc,
        string modName)
    {
        var tile = Reflect.Uninitialized<VM_NpcsMenuMugshot>();
        Reflect.SetField(tile, "_vmNpcSelectionBar", bar);
        Reflect.SetField(tile, "_consistencyProvider", provider);
        Reflect.SetField(tile, "_targetNpcFormKey", targetNpc);
        Reflect.SetField(tile, "<SourceNpcFormKey>k__BackingField", sourceNpc);
        Reflect.SetField(tile, "<ModName>k__BackingField", modName);
        Reflect.SetField(tile, "UsedByEntries", Array.Empty<VM_NpcsMenuMugshot.FaceUserEntry>());
        return tile;
    }
}
