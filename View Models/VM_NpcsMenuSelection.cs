using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Windows;
using System.Windows.Media;
using DynamicData;
using Microsoft.Build.Tasks.Deployment.ManifestUtilities;
using Microsoft.WindowsAPICodePack.Shell.PropertySystem;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Strings;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat;

namespace NPC_Plugin_Chooser_2.View_Models;

[DebuggerDisplay("{DisplayName}")]
public class VM_NpcsMenuSelection : ReactiveObject
{
    private readonly EnvironmentStateProvider _environmentStateProvider;
    private readonly VM_NpcSelectionBar _parentMenu;
    private readonly Settings _settings;
    private readonly Auxilliary _aux;

    public NpcDisplayData? NpcData { get; set; } // Keep the original record (null if from mugshot only)
    public FormKey NpcFormKey { get; }

    private static readonly string _defaultDisplayName = L.T("Npcs.Entry.UnnamedNpc");
    [Reactive] public string DisplayName { get; set; } = _defaultDisplayName;
    private static readonly string _defaultNpcName = L.T("Npcs.Entry.NoNameAssigned");
    [Reactive] public string NpcName { get; set; } = _defaultNpcName;
    // False when NpcName is the placeholder — such NPCs never form a same-name group.
    public bool HasInGameName { get; private set; }
    private static readonly string _defaultEditorID = L.T("Npcs.Entry.NoEditorId");
    [Reactive] public string NpcEditorId { get; set; } = _defaultEditorID;
    private static readonly string _defaultFormKeyString = L.T("Npcs.Entry.NoFormKey");
    public string NpcFormKeyString { get; } = _defaultFormKeyString;
    [Reactive] public string FormIdString { get; set; }
    private bool _pluginFound = false;
    public bool IsInLoadOrder { get; set; }
    [Reactive] public bool IsUnique { get; set; } 
    
    // Template cache — populated once during initialization
    public bool BaseRecordHasTemplate { get; set; }
    public bool WinningOverrideHasTemplate { get; set; }

    // --- Template source indicators ---

    // Grey T — winning override template source (static, set once during init)
    [Reactive] public bool IsWinningOverrideTemplateSource { get; set; }
    public string WinningOverrideTemplateUsersTooltip { get; set; } = string.Empty;

    // Raw reference data — set once during init, used by recalculation
    public List<(string ModName, FormKey NpcFormKey, string NpcDisplayName)> AppModTemplateReferences { get; set; } = new();

    // Purple/Green T — app-mod template source (reactive, updated on selection change)
    [Reactive] public bool ShowAppModTemplateT { get; set; }
    [Reactive] public bool IsAppModTemplateGreen { get; set; }  // true = green, false = purple
    [Reactive] public string AppModTemplateTooltip { get; set; } = string.Empty;

    // Red ! — template conflict (reactive, updated on selection change)
    [Reactive] public bool HasTemplateConflict { get; set; }
    [Reactive] public string TemplateConflictTooltip { get; set; } = string.Empty;

    // Context menu "Jump to Template Reference" — populated during init
    public ObservableCollection<TemplateReferenceEntry> TemplateReferenceEntries { get; set; } = new();
    [Reactive] public bool HasTemplateReferences { get; set; }

    // NPC list template tree (Settings.GroupTemplatedNpcsInList) — rewritten by every ApplyFilter.
    // IsTreeExpanded is session-only by design.
    [Reactive] public double TreeIndent { get; set; }
    [Reactive] public bool ShowTreeGutter { get; set; }
    [Reactive] public bool HasTreeChildren { get; set; }
    [Reactive] public bool IsTreeExpanded { get; set; } = true;
    [Reactive] public IReadOnlyList<bool> TreeGuides { get; set; } = Array.Empty<bool>();
    // An ancestor shown only so a matching templated NPC keeps its place; drawn dimmed.
    [Reactive] public bool IsTreeContextRow { get; set; }

    [Reactive] public string NpcGroupsDisplay { get; set; } = L.T("Npcs.Entry.GroupsNone");

    // This property reflects the centrally stored selection
    [Reactive] public string? SelectedAppearanceModName { get; set; }
    [Reactive] public bool SelectedModHasData { get; set; }

    // The selection indicator (see VM_NpcSelectionBar.SelectionIndicators.cs). The brush is a
    // SolidColorBrush for red / purple / green, and a hatched brush (green with orange or red
    // diagonal stripes) for the two "valid, with a note" states.
    [Reactive] public Brush? SelectionIndicatorBrush { get; set; }
    // The solid colour of the state, for the "Text Color" indicator style: text cannot be drawn
    // legibly in a hatched brush. For red / purple / green it is the same brush as above.
    [Reactive] public SolidColorBrush? SelectionIndicatorTextBrush { get; set; }
    // True for the hatched states: the row then shows its bar wider, and also in "Text Color" style.
    [Reactive] public bool SelectionIndicatorIsHatched { get; set; }
    // What the hatches mean, for the row's tooltip; null for a row without a note.
    [Reactive] public string? SelectionIndicatorNote { get; set; }

    // The kept converted-wig hair colour of this NPC (Settings.NpcWigHairTintModes), set from the
    // 3D preview's "Keep for this NPC". While one is stored the row's right-click menu offers
    // "Clear kept wig hair color", whose tooltip names the mode (the badge itself is on the NPC's
    // mugshot tiles: VM_NpcsMenuMugshot). Set at construction and again by the NPC list when the
    // choice is kept, changed or cleared (VM_NpcSelectionBar.ApplyKeptWigHairTint).
    [Reactive] public bool HasKeptWigHairTint { get; private set; }
    [Reactive] public string KeptWigHairTintTooltip { get; private set; } = string.Empty;

    /// <summary>Tells the row whether its NPC has a kept wig hair colour. Null = no kept choice.</summary>
    public void SetKeptWigHairTint(WigHairTintMode? keptMode)
    {
        HasKeptWigHairTint = keptMode != null;
        KeptWigHairTintTooltip = keptMode is { } mode ? WigHairTintPreviewRules.KeptTooltip(mode) : string.Empty;
    }

    // The winning record names a Template and carries the Inventory template flag
    // (Settings.NpcIsDressedByTemplate). Set once during init, like the template flags above.
    public bool WinningOverrideDressedByTemplate { get; set; }
    [Reactive] public ObservableCollection<VM_ModSetting> AppearanceMods { get; set; } = new();

    // --- Per-NPC "Render" context-menu overrides (attire toggles) ---
    // Backed by Settings.NpcRenderOverrides; consumed via
    // Settings.GetEffectiveAttireFlags by the mugshot generator / renderer /
    // staleness checker. Manual setters (rather than [Reactive]) so each change
    // writes through to the model immediately — this VM is transient and not
    // disposable, so a WhenAnyValue subscription would have no clean teardown.
    // The displayed checkbox state mirrors what's actually applied (see
    // Settings.GetEffectiveAttireFlags): with the override OFF the Include* getters
    // return the live global defaults so the menu opens in sync with them; with it
    // ON they return the per-NPC values. Enabling the override seeds the per-NPC
    // values from the current globals so toggling it on doesn't change what's
    // shown. Each setter re-renders the displayed NPC's autogen mugshots when the
    // effective attire actually changes.
    private bool _renderOverrideGlobal;
    public bool RenderOverrideGlobal
    {
        get => _renderOverrideGlobal;
        set
        {
            if (value == _renderOverrideGlobal) return;
            var before = _settings.GetEffectiveAttireFlags(NpcFormKey);
            _renderOverrideGlobal = value;
            // Seed the per-NPC include flags from the current global defaults when
            // enabling, so the menu starts in sync with what's being applied; the
            // user then tweaks from there. (Disabling falls back to the globals via
            // the getters below.)
            if (value)
            {
                _renderIncludeDefaultOutfit = _settings.InternalMugshot.IncludeDefaultOutfit;
                _renderIncludeHeadgear = _settings.InternalMugshot.IncludeHeadgear;
            }
            PersistRenderOverride();
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(RenderIncludeDefaultOutfit));
            this.RaisePropertyChanged(nameof(RenderIncludeHeadgear));
            this.RaisePropertyChanged(nameof(RenderHeadgearEnabled));
            RerenderAutogenIfAttireChanged(before);
        }
    }

    private bool _renderIncludeDefaultOutfit;
    public bool RenderIncludeDefaultOutfit
    {
        get => _renderOverrideGlobal ? _renderIncludeDefaultOutfit : _settings.InternalMugshot.IncludeDefaultOutfit;
        set
        {
            if (value == RenderIncludeDefaultOutfit) return;
            var before = _settings.GetEffectiveAttireFlags(NpcFormKey);
            _renderIncludeDefaultOutfit = value;
            PersistRenderOverride();
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(RenderHeadgearEnabled));
            RerenderAutogenIfAttireChanged(before);
        }
    }

    private bool _renderIncludeHeadgear;
    public bool RenderIncludeHeadgear
    {
        get => _renderOverrideGlobal ? _renderIncludeHeadgear : _settings.InternalMugshot.IncludeHeadgear;
        set
        {
            if (value == RenderIncludeHeadgear) return;
            var before = _settings.GetEffectiveAttireFlags(NpcFormKey);
            _renderIncludeHeadgear = value;
            PersistRenderOverride();
            this.RaisePropertyChanged();
            RerenderAutogenIfAttireChanged(before);
        }
    }

    /// <summary>The per-NPC headgear toggle is meaningful only when the override
    /// is active AND the default outfit is on — outfit is the dominant toggle, so
    /// headgear renders only as part of the outfit (see
    /// <see cref="Settings.GetEffectiveAttireFlags"/>). Bound to the menu item's
    /// IsEnabled so it greys out otherwise.</summary>
    public bool RenderHeadgearEnabled => _renderOverrideGlobal && RenderIncludeDefaultOutfit;

    /// <summary>Re-reads the Render-menu checkbox state from the live globals.
    /// With the override off the Include* getters return the current global
    /// defaults; this VM is long-lived, so the submenu's opening calls this to
    /// re-sync in case a global default changed since the bindings last read.</summary>
    public void RefreshRenderMenuFromGlobal()
    {
        this.RaisePropertyChanged(nameof(RenderOverrideGlobal));
        this.RaisePropertyChanged(nameof(RenderIncludeDefaultOutfit));
        this.RaisePropertyChanged(nameof(RenderIncludeHeadgear));
        this.RaisePropertyChanged(nameof(RenderHeadgearEnabled));
    }

    /// <summary>After a Render-override change, re-render the displayed NPC's
    /// autogen mugshots — but only when the effective attire actually changed, so
    /// a no-op toggle (e.g. enabling the override when the per-NPC flags were just
    /// seeded from identical globals) doesn't churn renders.</summary>
    private void RerenderAutogenIfAttireChanged((bool, bool) before)
    {
        if (_settings.GetEffectiveAttireFlags(NpcFormKey) != before)
            _parentMenu.RegenerateAutogenMugshotsIfDisplayed(NpcFormKey);
    }

    private void PersistRenderOverride()
    {
        // Keep settings tidy: when nothing is set, drop the entry so the common
        // "no override" case adds no persisted state. Otherwise store all three
        // (the Include flags are retained even while Override is off so the user
        // can configure them before enabling the override).
        if (!_renderOverrideGlobal && !_renderIncludeDefaultOutfit && !_renderIncludeHeadgear)
        {
            _settings.NpcRenderOverrides.Remove(NpcFormKey);
        }
        else
        {
            _settings.NpcRenderOverrides[NpcFormKey] = new NpcRenderOverride
            {
                OverrideGlobalAttire = _renderOverrideGlobal,
                IncludeDefaultOutfit = _renderIncludeDefaultOutfit,
                IncludeHeadgear = _renderIncludeHeadgear,
            };
        }
    }

    // --- Context-menu "Copy" branch ---
    // The FormID is only resolvable for NPCs whose plugin is in the load order
    // (FormKeyToFormIDString returns "" otherwise), so that command's CanExecute
    // tracks FormIdString and the menu item greys out when there's nothing to copy.
    public ReactiveCommand<Unit, Unit> CopyFormIdCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyFormKeyCommand { get; }

    private static void CopyToClipboard(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            // The clipboard can be transiently locked by another process; a failed
            // copy isn't worth interrupting the user over.
            Debug.WriteLine($"Failed to copy \"{text}\" to the clipboard: {ex.Message}");
        }
    }

    // Alternative constructor for NPCs found *only* via mugshots
    public VM_NpcsMenuSelection(FormKey npcFormKey, EnvironmentStateProvider environmentStateProvider,
        VM_NpcSelectionBar parentMenu, Auxilliary aux, Settings settings)
    {
        using (ContextualPerformanceTracer.Trace("NpcMenuEntry.MainConstructor"))
        {
            _environmentStateProvider = environmentStateProvider;
            _parentMenu = parentMenu;
            _aux = aux;
            _settings = settings;
            NpcFormKey = npcFormKey;
            NpcFormKeyString = npcFormKey.ToString();
            DisplayName = npcFormKey.ToString();
            NpcData = null; // Initially null, will be populated by UpdateWithData

            // Seed the per-NPC Render override toggles from persisted settings.
            // Assign backing fields directly so this doesn't write back through
            // PersistRenderOverride during construction.
            if (_settings.NpcRenderOverrides.TryGetValue(npcFormKey, out var renderOverride) && renderOverride != null)
            {
                _renderOverrideGlobal = renderOverride.OverrideGlobalAttire;
                _renderIncludeDefaultOutfit = renderOverride.IncludeDefaultOutfit;
                _renderIncludeHeadgear = renderOverride.IncludeHeadgear;
            }

            SetKeptWigHairTint(_settings.GetNpcWigHairTintMode(npcFormKey));
        }

        using (ContextualPerformanceTracer.Trace("NpcMenuEntry.GetFormID"))
        {
            FormIdString = _aux.FormKeyToFormIDString(NpcFormKey);
        }

        CopyFormIdCommand = ReactiveCommand.Create(
            () => CopyToClipboard(FormIdString),
            this.WhenAnyValue(x => x.FormIdString).Select(s => !string.IsNullOrWhiteSpace(s)));
        CopyFormKeyCommand = ReactiveCommand.Create(() => CopyToClipboard(NpcFormKeyString));
    }

    public void UpdateWithData(NpcDisplayData npcData)
    {
        NpcData = npcData;
        NpcEditorId = npcData.EditorID ?? _defaultEditorID;
        IsInLoadOrder = npcData.IsInLoadOrder;
        IsUnique = npcData.IsUnique;

        UpdateDisplayName();
    }

    public void UpdateGroupDisplay(HashSet<string>? groups)
    {
        if (groups != null && groups.Any())
        {
            NpcGroupsDisplay = L.F("Npcs.Entry.Groups", string.Join(", ", groups.OrderBy(g => g)));
        }
        else
        {
            NpcGroupsDisplay = L.T("Npcs.Entry.GroupsNone");
        }
    }

    public void UpdateDisplayName()
    {
        var language = _settings.LocalizationLanguage;
        // Determine base name from localization settings
        bool hasName = false;
        if (language.HasValue && NpcData?.Name != null &&
            NpcData.Name.TryLookup(language.Value, out var localizedName))
        {
            NpcName = localizedName;
            if (_settings.FixGarbledText)
            {
                NpcName = Auxilliary.FixMojibake(NpcName);
            }
            hasName = true;
        }
        else if (NpcData?.Name?.String != null)
        {
            NpcName = NpcData.Name.String;
            if (_settings.FixGarbledText)
            {
                NpcName = Auxilliary.FixMojibake(NpcName);
            }
            hasName = true;
        }
        else
        {
            NpcName = _defaultNpcName;
        }
        HasInGameName = hasName && !string.IsNullOrWhiteSpace(NpcName);

        // Build the display string from parts based on settings
        var parts = new List<string>();
        var separator = $" {_settings.NpcListSeparator} ";

        if (_settings.ShowNpcNameInList)
        {
            parts.Add(hasName ? NpcName : (NpcEditorId != _defaultEditorID ? NpcEditorId : NpcFormKeyString));
        }

        if (_settings.ShowNpcEditorIdInList && NpcEditorId != _defaultEditorID)
        {
            parts.Add(NpcEditorId);
        }

        if (_settings.ShowNpcFormKeyInList)
        {
            parts.Add(NpcFormKeyString);
        }

        if (_settings.ShowNpcFormIdInList && !string.IsNullOrWhiteSpace(FormIdString))
        {
            parts.Add(FormIdString);
        }

        if (parts.Any())
        {
            // Use Distinct() to avoid showing the same identifier twice (e.g., if Name and EditorID are the same)
            DisplayName = string.Join(separator, parts.Distinct());
        }
        else // Fallback in case all are unchecked
        {
            DisplayName = hasName ? NpcName : (NpcEditorId != _defaultEditorID ? NpcEditorId : NpcFormKeyString);
        }
    }
}

/// <summary>
/// Lightweight entry for the "Jump to Template Reference" context menu.
/// </summary>
public record TemplateReferenceEntry(string DisplayText, FormKey NpcFormKey);

public static class NpcListExtensions
{
    /// <summary>
    /// Sorts the list in place:
    ///   1) NPCs whose FormKey belongs to the current load order first (by FormID)
    ///   2) Then NPCs not in the load order (by ModKey name, then by IDString)
    /// </summary>
    /// <param name="npcs">The list to reorder in place.</param>
    /// <param name="aux">
    /// Helper that converts a FormKey to its full FormID string, returning "" if the
    /// FormKey is not found in the current load order.
    /// </param>
    public static void SortByFormId(this List<VM_NpcsMenuSelection> npcs)
    {
        if (npcs is null) throw new ArgumentNullException(nameof(npcs));

        npcs.Sort((a, b) =>
        {
            // --- Presence test ------------------------------------------------------
            var aFormId = a.FormIdString;
            var bFormId = b.FormIdString;

            bool aInLoadOrder = aFormId.Length != 0;
            bool bInLoadOrder = bFormId.Length != 0;

            // Partition: load-order entries first
            if (aInLoadOrder && !bInLoadOrder) return -1;
            if (!aInLoadOrder && bInLoadOrder) return 1;

            // --- Both in load order → sort by FormID ------------------------------
            if (aInLoadOrder) // (true for both, since the first two returns are gone)
                return string.Compare(aFormId, bFormId, StringComparison.Ordinal);

            // --- Both NOT in load order -------------------------------------------
            int modCmp = string.Compare(
                a.NpcFormKey.ModKey.FileName,
                b.NpcFormKey.ModKey.FileName,
                StringComparison.OrdinalIgnoreCase);

            if (modCmp != 0) return modCmp;

            return string.Compare(
                a.NpcFormKey.IDString(),
                b.NpcFormKey.IDString(),
                StringComparison.OrdinalIgnoreCase);
        });
    }
}