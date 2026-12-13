using System.Globalization;
using System.IO;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Sample the process even when no portrait finishes. The counts are calls into NPC2,
/// not OS reads. No per-plugin file writes, plugin names or paths.
/// </summary>
internal static class PluginActivityLog
{
    private static long _lookups, _loads, _builds, _evictions;
    private static readonly object Gate = new();
    private static readonly Timer? Sampler = InternalMugshotGenerator.RenderTimingsEnabled
        ? new Timer(_ => Sample(), null, 5000, 5000)
        : null;

    internal static void RecordLookup() { if (Sampler != null) Interlocked.Increment(ref _lookups); }
    internal static void PluginLoad() { if (Sampler != null) Interlocked.Increment(ref _loads); }
    internal static void ScopeBuild() { if (Sampler != null) Interlocked.Increment(ref _builds); }
    internal static void SourceEvicted() { if (Sampler != null) Interlocked.Increment(ref _evictions); }

    private static void Sample()
    {
        if (!Monitor.TryEnter(Gate)) return;
        try
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "RenderLogs");
            var path = Path.Combine(directory, "PluginActivity.csv");
            Directory.CreateDirectory(directory);
            using var writer = new StreamWriter(path, append: true);
            if (writer.BaseStream.Length == 0)
                writer.WriteLine("at,pid,recordLookups,providerLoads,scopeBuilds,sourceEvictions");
            long lookups = Interlocked.Exchange(ref _lookups, 0);
            long loads = Interlocked.Exchange(ref _loads, 0);
            long builds = Interlocked.Exchange(ref _builds, 0);
            long evictions = Interlocked.Exchange(ref _evictions, 0);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff},{Environment.ProcessId},{lookups},{loads},{builds},{evictions}"));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Plugin activity logging failed: {ex.Message}");
        }
        finally { Monitor.Exit(Gate); }
    }
}
