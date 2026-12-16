using System.IO;
using System.Text;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

public class UpdateSettingsBackupTests
{
    [Fact]
    public void Upgrade_PreservesOriginalBytesThroughRetryAndRollingSaves()
    {
        using var dir = new TempDir();
        string path = dir.Combine("Settings.json");
        // Include a BOM, unknown fields and a nested version that must not control the upgrade.
        File.WriteAllText(path, """
            {
              "Legacy": { "ProgramVersion": "99.0.0", "Name": "Élodie" },
              "ProgramVersion": "2.0.8b",
              "SchemaVersion": 0
            }
            """, Encoding.UTF8);
        byte[] original = File.ReadAllBytes(path);
        var settings = VM_Settings.LoadSettings(path);
        Assert.Equal(Settings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Equal("2.0.8b", settings.ProgramVersion);
        Assert.Equal(original, File.ReadAllBytes(path));
        string folder = Path.Combine(dir.Path, "Backups");
        string copy = Assert.Single(Directory.GetFiles(folder));
        Assert.Equal($"Settings-2.0.8b-to-{App.ProgramVersion}.json", Path.GetFileName(copy));
        Assert.Equal(original, File.ReadAllBytes(copy));

        // Retry before the first successful save, then launch again after .bak has rotated.
        VM_Settings.LoadSettings(path);
        var writer = new SettingsFileWriter(path);
        settings.ProgramVersion = App.ProgramVersion;
        writer.Prepare(settings)!.Invoke();
        writer.Prepare(settings)!.Invoke();
        Assert.Equal(App.ProgramVersion, VM_Settings.LoadSettings(path).ProgramVersion);
        Assert.Equal(App.ProgramVersion, VM_Settings.LoadSettings(path + ".bak").ProgramVersion);
        Assert.Equal(copy, Assert.Single(Directory.GetFiles(folder)));
        Assert.Equal(original, File.ReadAllBytes(copy));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"ProgramVersion":"  "}""")]
    [InlineData("""{"ProgramVersion":null}""")]
    [InlineData("{\"ProgramVersion\":\"" + App.ProgramVersion + "\"}")]
    [InlineData("""{"ProgramVersion":"99.0.0"}""")]
    public void NoUpgrade_DoesNotCreateBackupsFolder(string json)
    {
        using var dir = new TempDir();
        string path = dir.WriteText("Settings.json", json);
        VM_Settings.LoadSettings(path);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "Backups")));
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void UnreadableFieldAfterVersion_StillPreservesPrimaryAndRecoveryFile()
    {
        using var dir = new TempDir();
        string damaged = """{"ProgramVersion":"2.1.1","ModSettings":[""";
        string recovered = """{"ProgramVersion":"2.1.1","ModSettings":[]}""";
        string path = dir.WriteText("Settings.json", damaged);
        string fallback = dir.WriteText("Settings.json.bak", recovered);

        Assert.Null(VM_Settings.ReadSettingsFile(path, out _));
        Assert.NotNull(VM_Settings.ReadSettingsFile(fallback, out _));
        Assert.NotNull(VM_Settings.ReadSettingsFile(fallback, out _));

        var copies = Directory.GetFiles(Path.Combine(dir.Path, "Backups")).Select(File.ReadAllText).ToArray();
        Assert.Equal(2, copies.Length);
        Assert.Contains(damaged, copies);
        Assert.Contains(recovered, copies);
    }

    [Fact]
    public void UnreadableSource_StillAllowsRecoveryFromRollingBackup()
    {
        using var dir = new TempDir();
        string path = dir.WriteText("Settings.json", "{}");
        using var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Null(VM_Settings.ReadSettingsFile(path, out string error));
        Assert.NotEmpty(error);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "Backups")));
    }

    [Fact]
    public void FailedRename_DoesNotLeaveAPartialBackup()
    {
        using var dir = new TempDir();
        const string original = """{"ProgramVersion":"2.1.0"}""";
        string path = dir.WriteText("Settings.json", original);
        string folder = dir.Dir("Backups");
        Directory.CreateDirectory(Path.Combine(folder, $"Settings-2.1.0-to-{App.ProgramVersion}.json"));

        Assert.Throws<UpdateHandler.SettingsBackupException>(() => VM_Settings.LoadSettings(path));
        Assert.Empty(Directory.GetFiles(folder));
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void BackupFailure_StopsLoadAndLeavesOriginalAndRollingBackupIntact()
    {
        using var dir = new TempDir();
        const string original = """{"ProgramVersion":"2.1.0"}""";
        string path = dir.WriteText("Settings.json", original);
        string fallback = dir.WriteText("Settings.json.bak", "previous");
        string blocked = dir.WriteText("Backups", "file in the way");

        var error = Assert.Throws<UpdateHandler.SettingsBackupException>(() => VM_Settings.LoadSettings(path));
        Assert.Equal(blocked, error.Folder);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal("previous", File.ReadAllText(fallback));

        File.Move(blocked, blocked + ".old");
        VM_Settings.LoadSettings(path);
        Assert.Equal(original, File.ReadAllText(Assert.Single(Directory.GetFiles(blocked))));
    }
}
