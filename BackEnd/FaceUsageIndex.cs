using System;
using System.Collections.Generic;
using System.Linq;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Answers which NPCs currently use a face. Rebuilt on the first question after a selection
/// change; the lock is there because imports change selections on a background thread.
/// </summary>
public sealed class FaceUsageIndex(Settings settings)
{
    private readonly object _gate = new();
    private ILookup<(FormKey SourceNpc, string ModName), FormKey>? _usersByFace;

    /// <summary>Every change to <see cref="Settings.SelectedAppearanceMods"/> goes through here.</summary>
    public void Update(Action changeSelections)
    {
        lock (_gate)
        {
            changeSelections();
            _usersByFace = null;
        }
    }

    public List<FormKey> GetUsers(FormKey sourceNpc, string modName)
    {
        lock (_gate)
        {
            _usersByFace ??= settings.SelectedAppearanceMods.ToLookup(
                s => (s.Value.NpcFormKey.IsNull ? s.Key : s.Value.NpcFormKey, s.Value.ModName), s => s.Key);

            // A SkyPatcher/Recast surrogate wearing its own face isn't an NPC the player meets.
            return _usersByFace[(sourceNpc, modName)]
                .Where(user => user != sourceNpc || !settings.CachedSkyPatcherTemplates.Contains(user))
                .ToList();
        }
    }
}
