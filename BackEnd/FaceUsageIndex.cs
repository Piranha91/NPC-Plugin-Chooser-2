using System;
using System.Collections.Generic;
using System.Linq;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Shared, lazy reverse index mapping a face <c>(SourceNpcFormKey, ModName)</c> to every NPC that
/// currently selects it in <see cref="Settings.SelectedAppearanceMods"/>.
///
/// <para>Single source of truth for both the Favorites "Hide Used Faces" filter and the NPCs tab
/// "Used by" badge/menu. A null source key in a selection means the NPC's own face; self-selections
/// of SkyPatcher/Recast surrogates (<see cref="Settings.CachedSkyPatcherTemplates"/>) are ignored,
/// while guest selections of those same surrogates by other NPCs are counted.</para>
/// </summary>
public sealed class FaceUsageIndex
{
    public const int MaxTooltipNames = 20;

    private readonly Settings _settings;
    private readonly object _lock;
    private Dictionary<(FormKey SourceNpc, string ModName), List<FormKey>>? _index;

    /// <summary>Counts how many times the index was built from <see cref="Settings.SelectedAppearanceMods"/>.
    /// Exposed for tests verifying lazy construction and invalidation.</summary>
    internal int BuildCount { get; private set; }

    public FaceUsageIndex(Settings settings, object? syncLock = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _lock = syncLock ?? new object();
    }

    /// <summary>
    /// Resolves whether <paramref name="targetNpc"/>'s <paramref name="selection"/> counts as using
    /// a face, returning the canonical <c>(sourceNpc, modName)</c> pair.
    /// </summary>
    public static bool TryGetUsedFace(
        FormKey targetNpc,
        (string ModName, FormKey NpcFormKey) selection,
        IReadOnlySet<FormKey>? cachedSkyPatcherTemplates,
        out FormKey sourceNpc,
        out string modName)
    {
        if (string.IsNullOrEmpty(selection.ModName))
        {
            sourceNpc = FormKey.Null;
            modName = string.Empty;
            return false;
        }

        sourceNpc = selection.NpcFormKey.IsNull ? targetNpc : selection.NpcFormKey;
        if (sourceNpc.IsNull)
        {
            modName = string.Empty;
            return false;
        }

        // Skip surrogate self-selections so another NPC can still mark that same face as used.
        if (sourceNpc.Equals(targetNpc)
            && cachedSkyPatcherTemplates != null
            && cachedSkyPatcherTemplates.Contains(sourceNpc))
        {
            sourceNpc = FormKey.Null;
            modName = string.Empty;
            return false;
        }

        modName = selection.ModName;
        return true;
    }

    /// <summary>Drops the cached reverse index so the next query rebuilds it from current settings.</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _index = null;
        }
    }

    /// <summary>True when at least one NPC currently uses the given face.</summary>
    public bool IsFaceUsed(FormKey sourceNpc, string modName)
    {
        if (sourceNpc.IsNull || string.IsNullOrEmpty(modName)) return false;

        lock (_lock)
        {
            return EnsureBuiltLocked().TryGetValue((sourceNpc, modName), out var users) && users.Count > 0;
        }
    }

    /// <summary>Returns a snapshot of every NPC currently using the given face.</summary>
    public IReadOnlyList<FormKey> GetUsers(FormKey sourceNpc, string modName)
    {
        if (sourceNpc.IsNull || string.IsNullOrEmpty(modName)) return Array.Empty<FormKey>();

        lock (_lock)
        {
            return EnsureBuiltLocked().TryGetValue((sourceNpc, modName), out var users) && users.Count > 0
                ? users.ToArray()
                : Array.Empty<FormKey>();
        }
    }

    /// <summary>Returns a snapshot of every NPC other than <paramref name="excludeNpc"/> currently using the given face.</summary>
    public IReadOnlyList<FormKey> GetOtherUsers(FormKey sourceNpc, string modName, FormKey excludeNpc)
    {
        if (sourceNpc.IsNull || string.IsNullOrEmpty(modName)) return Array.Empty<FormKey>();

        lock (_lock)
        {
            if (!EnsureBuiltLocked().TryGetValue((sourceNpc, modName), out var users) || users.Count == 0)
                return Array.Empty<FormKey>();

            if (users.Count == 1 && users[0].Equals(excludeNpc))
                return Array.Empty<FormKey>();

            int excludeIndex = -1;
            for (int i = 0; i < users.Count; i++)
            {
                if (users[i].Equals(excludeNpc))
                {
                    excludeIndex = i;
                    break;
                }
            }

            if (excludeIndex < 0)
                return users.ToArray();

            var filtered = new FormKey[users.Count - 1];
            int dst = 0;
            for (int i = 0; i < users.Count; i++)
            {
                if (i != excludeIndex)
                    filtered[dst++] = users[i];
            }
            return filtered;
        }
    }

    /// <summary>Formats the badge tooltip: "Used by N: name, name, ..." with at most 20 names
    /// followed by ", and M more".</summary>
    public static string FormatUsedByTooltip(IReadOnlyList<string> sortedDisplayNames)
    {
        int total = sortedDisplayNames.Count;
        if (total == 0) return string.Empty;

        if (total <= MaxTooltipNames)
        {
            return L.F("Npcs.Tile.UsedByTooltip", total, string.Join(", ", sortedDisplayNames));
        }

        string shown = string.Join(", ", sortedDisplayNames.Take(MaxTooltipNames));
        return L.F("Npcs.Tile.UsedByTooltipOverflow", total, shown, total - MaxTooltipNames);
    }

    /// <summary>Formats one submenu entry showing display name and FormKey without duplicating the
    /// FormKey when the display name already contains it.</summary>
    public static string FormatJumpEntryLabel(string displayName, FormKey npcFormKey)
    {
        string formKeyStr = npcFormKey.ToString();
        if (string.IsNullOrWhiteSpace(displayName))
            return formKeyStr;
        if (displayName.Contains(formKeyStr, StringComparison.OrdinalIgnoreCase))
            return displayName;
        return $"{displayName} ({formKeyStr})";
    }

    private Dictionary<(FormKey SourceNpc, string ModName), List<FormKey>> EnsureBuiltLocked()
    {
        if (_index != null) return _index;

        var selections = _settings.SelectedAppearanceMods;
        var templates = _settings.CachedSkyPatcherTemplates;
        var map = new Dictionary<(FormKey SourceNpc, string ModName), List<FormKey>>(
            selections?.Count ?? 0, FaceKeyComparer.Instance);

        if (selections != null)
        {
            foreach (var (targetNpc, choice) in selections)
            {
                if (!TryGetUsedFace(targetNpc, choice, templates, out var sourceNpc, out var modName))
                    continue;

                var key = (sourceNpc, modName);
                if (!map.TryGetValue(key, out var users))
                {
                    users = new List<FormKey>(1);
                    map[key] = users;
                }
                users.Add(targetNpc);
            }
        }

        BuildCount++;
        _index = map;
        return map;
    }

    private sealed class FaceKeyComparer : IEqualityComparer<(FormKey SourceNpc, string ModName)>
    {
        public static readonly FaceKeyComparer Instance = new();

        public bool Equals((FormKey SourceNpc, string ModName) x, (FormKey SourceNpc, string ModName) y) =>
            x.SourceNpc.Equals(y.SourceNpc) &&
            string.Equals(x.ModName, y.ModName, StringComparison.Ordinal);

        public int GetHashCode((FormKey SourceNpc, string ModName) obj) =>
            HashCode.Combine(
                obj.SourceNpc,
                StringComparer.Ordinal.GetHashCode(obj.ModName ?? string.Empty));
    }
}
