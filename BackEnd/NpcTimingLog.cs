using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NPC_Plugin_Chooser_2.BackEnd.Logging;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>One file per enabled session. Keep the selection ID on every row because image
/// workers from an earlier selection can still be running after the next one starts.</summary>
internal sealed class NpcTimingLog : IDisposable
{
    private readonly object _gate = new();
    private HtmlLogWriter? _writer;
    private int _nextId;

    internal static NpcTimingLog? OpenIfEnabled(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, "LogNpcTimings.txt"))
                ? new NpcTimingLog(Path.Combine(directory, "NpcTimings.html"))
                : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Cannot start NPC timings: {ex.Message}");
            return null;
        }
    }

    private NpcTimingLog(string path)
    {
        _writer = new HtmlLogWriter(path, "NPC Plugin Chooser 2 — NPC selection timings",
            meta: [
                new("Version", App.ProgramVersion),
                new("Started", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")),
                new("Reading the table", "T+ starts at selection or a source change. Step measures one operation. " +
                    "Gallery steps include tile construction and workers overlap, so times do not add up. " +
                    "Problems only shows steps of at least 250 ms and errors.")
            ],
            tableColumns: ["Time", "Selection", "NPC", "T+ ms", "Step ms", "Step", "Mod", "Details"]);
    }

    internal NpcSelectionTiming Start(string npc, string details)
    {
        var timing = new NpcSelectionTiming(this, Interlocked.Increment(ref _nextId), npc);
        timing.Mark("Selected", details);
        return timing;
    }

    internal void Write(int id, string npc, long elapsed, long duration, string step, string mod,
        string details, bool error)
    {
        lock (_gate)
        {
            if (_writer == null) return;
            try
            {
                var severity = error ? HtmlLogSeverity.Error :
                    duration >= 250 ? HtmlLogSeverity.Warning : HtmlLogSeverity.Info;
                _writer.WriteTableRow(severity, [DateTime.Now.ToString("HH:mm:ss.fff"), $"#{id}",
                    npc, elapsed.ToString(), duration.ToString(), step, mod, details]);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Cannot write NPC timings: {ex.Message}");
                Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}

/// <summary>One sequential series of steps. Fork before concurrent work so each worker has
/// its own step clock, while all T+ values use the original selection's monotonic start.</summary>
public sealed class NpcSelectionTiming
{
    private readonly NpcTimingLog _log;
    private readonly int _id;
    private readonly string _npc;
    private readonly string _mod;
    private readonly Stopwatch _clock;
    private long _lastMs;

    internal NpcSelectionTiming(NpcTimingLog log, int id, string npc, string mod = "", Stopwatch? clock = null)
    {
        _log = log;
        _id = id;
        _npc = npc;
        _mod = mod;
        _clock = clock ?? Stopwatch.StartNew();
        _lastMs = _clock.ElapsedMilliseconds;
    }

    internal NpcSelectionTiming Fork(string? mod = null) => new(_log, _id, _npc, mod ?? _mod, _clock);

    internal void Mark(string step, string details = "", bool error = false)
    {
        long elapsed = _clock.ElapsedMilliseconds;
        _log.Write(_id, _npc, elapsed, elapsed - _lastMs, step, _mod, details, error);
        _lastMs = _clock.ElapsedMilliseconds;
    }
}
