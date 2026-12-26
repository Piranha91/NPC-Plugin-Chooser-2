using System;
using System.Threading.Tasks;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

public class FaceUsageIndexTests
{
    private static readonly FormKey Lydia = MutagenFixtures.Fk("000801:Skyrim.esm");
    private static readonly FormKey Aela = MutagenFixtures.Fk("000802:Skyrim.esm");
    private static readonly FormKey Surrogate = MutagenFixtures.Fk("000D01:SkyPatcherMod.esp");

    private readonly Settings _settings = new();
    private readonly NpcConsistencyProvider _picks;

    public FaceUsageIndexTests() => _picks = new NpcConsistencyProvider(_settings, new Lazy<VM_Settings>(() => null!));

    [Fact]
    public void Users_FollowEverySelectionChange()
    {
        _picks.FaceUsage.GetUsers(Lydia, "Alpha").Should().BeEmpty();

        _picks.SetSelectedMod(Lydia, "Alpha", FormKey.Null); // No source means the NPC's own face.
        _picks.SetSelectedMod(Aela, "Alpha", Lydia);
        _picks.FaceUsage.GetUsers(Lydia, "Alpha").Should().BeEquivalentTo([Lydia, Aela]);
        _picks.FaceUsage.GetUsers(Aela, "Alpha").Should().BeEmpty("she wears another NPC's face");
        _picks.FaceUsage.GetUsers(Lydia, "Beta").Should().BeEmpty("another mod's Lydia is another face");

        _picks.ClearSelectedMod(Lydia);
        _picks.FaceUsage.GetUsers(Lydia, "Alpha").Should().Equal(Aela);

        _picks.ClearAllSelections();
        _picks.FaceUsage.GetUsers(Lydia, "Alpha").Should().BeEmpty();
    }

    [Fact]
    public void ASurrogateWearingItsOwnFace_IsNotAUser()
    {
        _picks.SetSelectedMod(Surrogate, "Alpha", Surrogate);
        _picks.FaceUsage.GetUsers(Surrogate, "Alpha").Should().Equal(Surrogate);

        _settings.CachedSkyPatcherTemplates.Add(Surrogate);
        _picks.FaceUsage.GetUsers(Surrogate, "Alpha").Should().BeEmpty();

        _picks.SetSelectedMod(Aela, "Alpha", Surrogate);
        _picks.FaceUsage.GetUsers(Surrogate, "Alpha").Should().Equal(Aela);
    }

    [Fact]
    public async Task AskingWhileAnImportChangesSelections_IsSafe()
    {
        var import = Task.Run(() =>
        {
            for (uint i = 1; i <= 3000; i++)
                _picks.SetSelectedMod(new FormKey(Lydia.ModKey, 0x10000 + i), "Alpha", Lydia, suppressSaveRequest: true);
        });
        while (!import.IsCompleted) _picks.FaceUsage.GetUsers(Lydia, "Alpha");
        await import;

        _picks.FaceUsage.GetUsers(Lydia, "Alpha").Should().HaveCount(3000);
    }
}
