using System.IO;
using System.Threading.Tasks;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

public class SettingsFileWriterTests
{
    [Fact]
    public async Task QueuedWriteKeepsSelectionsAndNestedGroupsFromCapture()
    {
        using var dir = new TempDir("settings_snapshot");
        var path = dir.Combine("Settings.json");
        var writer = new SettingsFileWriter(path);
        var model = new Settings();
        var key = FormKey.Factory("000800:Test.esp");
        model.SelectedAppearanceMods[key] = ("Original", key);
        model.NpcGroupAssignments[key] = new() { "Group" };

        var write = writer.Prepare(model);
        Assert.NotNull(write);
        model.SelectedAppearanceMods.Clear();
        model.NpcGroupAssignments[key].Clear();
        await Task.Run(write);

        var saved = JSONhandler<Settings>.LoadJSONFile(path, out bool ok, out string error);
        Assert.True(ok, error);
        Assert.Equal(("Original", key), saved!.SelectedAppearanceMods[key]);
        Assert.Contains("Group", saved.NpcGroupAssignments[key]);
    }

    [Fact]
    public void DelayedAutosaveCannotOverwriteNewerSaveOrRestore()
    {
        using var dir = new TempDir("settings_order");
        var path = dir.Combine("Settings.json");
        var writer = new SettingsFileWriter(path);
        var old = writer.Prepare(new Settings { ProgramVersion = "old" });
        writer.Prepare(new Settings { ProgramVersion = "new" })!.Invoke();
        old!.Invoke();
        Assert.Equal("new", JSONhandler<Settings>.LoadJSONFile(path, out _, out _)!.ProgramVersion);

        var pending = writer.Prepare(new Settings());
        lock (writer.SyncRoot)
        {
            JSONhandler<Settings>.WriteAllTextAtomic(path, "{}", path + ".bak");
            writer.CancelPending();
        }
        pending!.Invoke();
        Assert.Equal("{}", File.ReadAllText(path));
        Assert.Equal("new", JSONhandler<Settings>.LoadJSONFile(path + ".bak", out _, out _)!.ProgramVersion);
    }
}
