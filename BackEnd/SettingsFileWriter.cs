using System.Diagnostics;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>One writer for Settings.json. The caller owns the model until Prepare
/// returns. Queued work retains only the JSON and its place in the save order.</summary>
internal sealed class SettingsFileWriter(string path)
{
    internal object SyncRoot { get; } = new();
    private long _version;

    internal Action? Prepare(Settings model)
    {
        // A concurrent Clear can silently shorten a dictionary enumeration. Retrying
        // on exceptions alone would allow a valid but incomplete file to be saved.
        var json = JSONhandler<Settings>.Serialize(model, out bool success, out string error);
        if (!success)
        {
            Debug.WriteLine($"Error serializing settings: {error}");
            return null;
        }

        long version = Interlocked.Increment(ref _version);
        return () =>
        {
            lock (SyncRoot)
            {
                // A newer autosave, explicit save or restore overtook this worker.
                if (version != Interlocked.Read(ref _version)) return;
                try
                {
                    JSONhandler<Settings>.WriteAllTextAtomic(path, json, path + ".bak");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Error saving settings: {ex}");
                }
            }
        };
    }

    // Called under SyncRoot after restoring a backup, even when the environment
    // was invalid and the pre-restore save didn't produce a new version.
    internal void CancelPending() => Interlocked.Increment(ref _version);
}
