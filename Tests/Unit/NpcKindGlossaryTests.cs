using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Pure unit tests for NPC Kind glossary line parsing, multi-file override ordering,
/// and the shipped <c>Resources/NpcKinds.txt</c>.
/// </summary>
public class NpcKindGlossaryTests
{
    [Fact]
    public void ParseGlossaryLines_ParsesNpcAndPluginLines_IgnoresComments_LogsInvalid()
    {
        var warnings = new List<string>();
        var lines = new[]
        {
            "",
            "   ; comment only",
            "000D62:Inigo.esp = Follower ; Inigo",
            "002B6C:Dawnguard.esm=important",
            "000800:Mod.esp = NotInGame ; override",
            "Fertility Mode.esm = Follower ; script-created children",
            "Fertility Mode.esm = Important ; later plugin line wins",
            "not a valid line",
            "badkey = Follower",
            "000000:Skyrim.esm = Follower",
            "000801:Mod.esp = UnknownKind",
            "000802:Mod.esp = 0",
            "000D62:Inigo.esp = Random ; later NPC line wins",
        };

        var parsed = NpcKindClassifier.ParseGlossaryLines(lines, "test.txt", warnings.Add);

        parsed.ByNpc.Should().HaveCount(3);
        parsed.ByNpc[MutagenFixtures.Fk("000D62:Inigo.esp")].Should().Be(NpcKind.Random);
        parsed.ByNpc[MutagenFixtures.Fk("002B6C:Dawnguard.esm")].Should().Be(NpcKind.Important);
        parsed.ByNpc[MutagenFixtures.Fk("000800:Mod.esp")].Should().Be(NpcKind.NotInGame);
        parsed.ByPlugin.Should().HaveCount(1);
        parsed.ByPlugin[ModKey.FromFileName("Fertility Mode.esm")].Should().Be(NpcKind.Important);
        warnings.Should().HaveCount(5);
    }

    [Fact]
    public void LoadGlossaryFromDirectory_ReadsDefaultFirstAndLaterFilesWin()
    {
        using var dir = new TempDir("npc_kinds_glossary");
        var fk = MutagenFixtures.Fk("000D62:Inigo.esp");
        var fk2 = MutagenFixtures.Fk("002B6C:Dawnguard.esm");
        var fm = ModKey.FromFileName("Fertility Mode.esm");

        File.WriteAllText(Path.Combine(dir.Path, "NpcKinds.txt"),
            "000D62:Inigo.esp = Follower\r\n002B6C:Dawnguard.esm = Follower\r\nFertility Mode.esm = Follower\r\n");
        // '-' sorts before '.' in ASCII; NpcKinds.txt must still be read first so this overrides it.
        File.WriteAllText(Path.Combine(dir.Path, "NpcKinds-user.txt"),
            "000D62:Inigo.esp = Important\r\nFertility Mode.esm = Unimportant\r\n");
        File.WriteAllText(Path.Combine(dir.Path, "NpcKinds_zz.txt"),
            "000D62:Inigo.esp = Unimportant\r\n");
        File.WriteAllText(Path.Combine(dir.Path, "Other.txt"),
            "002B6C:Dawnguard.esm = NotInGame\r\n");

        var warnings = new List<string>();
        var loaded = NpcKindClassifier.LoadGlossaryFromDirectory(dir.Path, warnings.Add);

        warnings.Should().BeEmpty();
        loaded.ByNpc[fk].Should().Be(NpcKind.Unimportant);
        loaded.ByNpc[fk2].Should().Be(NpcKind.Follower, "non-matching files must not be read");
        loaded.ByPlugin[fm].Should().Be(NpcKind.Unimportant);
    }

    [Fact]
    public void ShippedNpcKindsGlossary_ParsesCleanlyWithAllSeedEntries()
    {
        var filePath = Path.Combine(AppContext.BaseDirectory, "Resources", NpcKindClassifier.DefaultGlossaryFileName);
        File.Exists(filePath).Should().BeTrue("Resources/NpcKinds.txt must be copied beside the output");

        var warnings = new List<string>();
        var parsed = NpcKindClassifier.ParseGlossaryLines(File.ReadLines(filePath), "NpcKinds.txt", warnings.Add);

        warnings.Should().BeEmpty();
        parsed.ByNpc.Should().HaveCount(25);
        parsed.ByNpc[MutagenFixtures.Fk("000D62:Inigo.esp")].Should().Be(NpcKind.Follower);
        parsed.ByNpc[MutagenFixtures.Fk("002B6C:Dawnguard.esm")].Should().Be(NpcKind.Follower);
        parsed.ByNpc[MutagenFixtures.Fk("09BCAF:Skyrim.esm")].Should().Be(NpcKind.Follower);
        parsed.ByNpc[MutagenFixtures.Fk("2A2A6D:MINPCS.esp")].Should().Be(NpcKind.Follower);
        parsed.ByPlugin.Should().ContainKey(ModKey.FromFileName("Fertility Mode.esm"))
            .WhoseValue.Should().Be(NpcKind.Follower);
    }
}
