using System;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost.Adapters;

namespace NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;

public enum RenderLogKind { Mugshot, Preview, LegacyMugshot }

/// <summary>Each capture owns its file. Bind it to the load's async flow and, for a preview,
/// again while that particular viewport installs the scene on later GL frames.</summary>
public sealed class RenderLogCapture(Settings settings, NpcChooserSettingsAdapter viewerSettings, Lazy<VM_NpcSelectionBar> selection)
{
    private static readonly AsyncLocal<Session?> Current = new();

    public Session? Start(FormKey npc, string modName, RenderLogKind kind, bool requested)
    {
        bool legacy = kind == RenderLogKind.LegacyMugshot;
        if (!requested && (legacy || !settings.InternalMugshot.LogRenderLogic)) return null;

        string label = selection.Value?.AllNpcs.FirstOrDefault(n => n.NpcFormKey == npc)?.DisplayName ?? npc.ToString();
        string suffix = kind == RenderLogKind.Preview ? "Preview" : "Mugshot";
        string path = Path.Combine(AppContext.BaseDirectory, "RenderLogs", $"{SafeName(modName)}_{SafeName(label)}_{suffix}.txt");
        return Open(path, $"NPC2 {suffix} Render Log — Mod=[{modName}] NPC=[{npc}]", verbose: !legacy);
    }

    private static string SafeName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "_";
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
    }

    internal Session? Open(string path, string header, bool verbose)
    {
        StreamWriter? writer = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Two open previews may show the same appearance. Keep both traces.
            for (int copy = 1; ; copy++)
            {
                string candidate = copy == 1 ? path : Path.Combine(Path.GetDirectoryName(path)!,
                    $"{Path.GetFileNameWithoutExtension(path)} ({copy}){Path.GetExtension(path)}");
                try
                {
                    writer = new StreamWriter(candidate, append: false) { AutoFlush = true };
                    break;
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) == 32 /* ERROR_SHARING_VIOLATION */) { }
            }
            writer.WriteLine(header);
            writer.WriteLine($"Started: {DateTime.Now:o}");
            writer.WriteLine();
        }
        catch (Exception ex)
        {
            writer?.Dispose();
            System.Diagnostics.Debug.WriteLine($"[RenderLogCapture] Open failed: {ex.Message}");
            return null;
        }

        return new Session(writer, verbose ? viewerSettings.BeginVerboseCapture() : null);
    }

    public static IDisposable? Bind(Session? session)
    {
        var previous = Current.Value;
        if (ReferenceEquals(previous, session)) return null;
        Current.Value = session;
        return Disposable.Create(() => Current.Value = previous);
    }

    public static bool IsCapturing => Current.Value != null;
    public static void Write(string message) => Current.Value?.Append(message);

    /// <summary>Pass the selected file to the offscreen renderer's dedicated GL thread.</summary>
    public static Action<string>? SnapshotWriter() => Current.Value is { } session ? session.Append : null;

    public sealed class Session : IDisposable
    {
        private readonly StreamWriter _writer;
        private readonly Action? _releaseVerbose;
        private bool _closed;

        internal Session(StreamWriter writer, Action? releaseVerbose)
        {
            _writer = writer;
            _releaseVerbose = releaseVerbose;
        }

        public void Append(string message)
        {
            lock (_writer)
            {
                if (_closed) return;
                try { _writer.WriteLine(message); }
                catch (IOException) { /* Diagnostic IO must not interrupt a render. */ }
            }
        }

        public void Dispose()
        {
            lock (_writer)
            {
                if (_closed) return;
                _closed = true;
                try
                {
                    using (_writer)
                    {
                        _writer.WriteLine();
                        _writer.WriteLine($"Ended: {DateTime.Now:o}");
                    }
                }
                catch (IOException) { }
                finally { _releaseVerbose?.Invoke(); }
            }
        }
    }
}
