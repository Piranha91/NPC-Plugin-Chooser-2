using System.Text;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>
/// Structured warning emitted during initialization. Pooled by (concrete type, GroupKey)
/// in VM_SplashScreen so repeats of the same root cause collapse into one message.
/// </summary>
public abstract record InitializationWarning
{
    public abstract string GroupKey { get; }
    public abstract string Render(IReadOnlyList<InitializationWarning> group);
}

public sealed record MultiSourceMasterWarning(
    string MasterFileName,
    IReadOnlyList<string> CandidateSources,
    string ChosenSource,
    string RequestingMod) : InitializationWarning
{
    public override string GroupKey =>
        $"MultiSourceMaster|{MasterFileName.ToLowerInvariant()}|{ChosenSource.ToLowerInvariant()}";

    public override string Render(IReadOnlyList<InitializationWarning> group)
    {
        var items = group.OfType<MultiSourceMasterWarning>().ToList();
        var unionSources = items
            .SelectMany(w => w.CandidateSources)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var sourcesStr = string.Join(", ", unionSources);

        if (items.Count == 1)
        {
            var only = items[0];
            var originalSources = string.Join(", ", only.CandidateSources);
            return L.F("App.InitWarning.MultiSource.Single", only.MasterFileName, only.RequestingMod, originalSources, only.ChosenSource);
        }

        var sb = new StringBuilder();
        sb.AppendLine(L.F("App.InitWarning.MultiSource.Header", MasterFileName));
        sb.AppendLine(L.F("App.InitWarning.MultiSource.Count", items.Count, ChosenSource));
        sb.AppendLine(L.F("App.InitWarning.MultiSource.Available", sourcesStr));
        sb.AppendLine(L.T("App.InitWarning.MultiSource.NeededBy"));
        foreach (var w in items
                     .OrderBy(w => w.RequestingMod, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"    - {w.RequestingMod}");
        }
        return sb.ToString().TrimEnd();
    }
}

public sealed record UnscannedInjectedRecordsWarning(
    string PluginFileName,
    string RequestingMod,
    IReadOnlyList<string> MissingMasters) : InitializationWarning
{
    public override string GroupKey
    {
        get
        {
            var key = string.Join(",",
                MissingMasters
                    .Select(m => m.ToLowerInvariant())
                    .OrderBy(m => m, StringComparer.Ordinal));
            return $"UnscannedInjected|{key}";
        }
    }

    public override string Render(IReadOnlyList<InitializationWarning> group)
    {
        var items = group.OfType<UnscannedInjectedRecordsWarning>().ToList();

        if (items.Count == 1)
        {
            var only = items[0];
            var mastersJoined = string.Join(L.T("App.InitWarning.AndSeparator"), only.MissingMasters);
            return L.F("App.InitWarning.Unscanned.Single", only.PluginFileName, only.RequestingMod, mastersJoined);
        }

        var mastersDisplay = string.Join(L.T("App.InitWarning.AndSeparator"), MissingMasters);
        var sb = new StringBuilder();
        sb.AppendLine(L.F("App.InitWarning.Unscanned.Header", items.Count, mastersDisplay));
        sb.AppendLine(L.T("App.InitWarning.Unscanned.Fix"));
        sb.AppendLine(L.T("App.InitWarning.Unscanned.AffectedMods"));
        foreach (var w in items
                     .OrderBy(w => w.RequestingMod, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(w => w.PluginFileName, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine(L.F("App.InitWarning.Unscanned.Item", w.PluginFileName, w.RequestingMod));
        }
        return sb.ToString().TrimEnd();
    }
}

public sealed record SkippedMissingMasterWarning(
    string RequestingMod,
    IReadOnlyList<string> UnresolvedMasters) : InitializationWarning
{
    public override string GroupKey
    {
        get
        {
            var key = string.Join(",",
                UnresolvedMasters
                    .Select(m => m.ToLowerInvariant())
                    .OrderBy(m => m, StringComparer.Ordinal));
            return $"SkippedMissingMaster|{key}";
        }
    }

    public override string Render(IReadOnlyList<InitializationWarning> group)
    {
        var items = group.OfType<SkippedMissingMasterWarning>().ToList();

        if (items.Count == 1)
        {
            var only = items[0];
            return L.F("App.InitWarning.Skipped.Single", only.RequestingMod, string.Join(", ", only.UnresolvedMasters));
        }

        var mastersDisplay = string.Join(", ", UnresolvedMasters);
        var sb = new StringBuilder();
        sb.AppendLine(L.F("App.InitWarning.Skipped.Header", items.Count, mastersDisplay));
        sb.AppendLine(L.T("App.InitWarning.Skipped.SkippedMods"));
        foreach (var w in items
                     .OrderBy(w => w.RequestingMod, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"    - {w.RequestingMod}");
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Fallback wrapper for ad-hoc string messages. Each instance gets a unique
/// GroupKey so they never pool together.
/// </summary>
public sealed record GenericWarning(string Message) : InitializationWarning
{
    private readonly string _groupKey = Guid.NewGuid().ToString();
    public override string GroupKey => _groupKey;
    public override string Render(IReadOnlyList<InitializationWarning> group) => Message;
}
