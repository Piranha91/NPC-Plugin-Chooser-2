using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Pure unit tests for <see cref="FaceUsageIndex"/> — the single shared face-usage rule and lazy
/// reverse index used by both Favorites ("Hide Used Faces") and the NPCs tab ("Used by" badge/menu).
/// </summary>
public class FaceUsageIndexTests
{
    private static readonly ModKey Skyrim = ModKey.FromFileName("Skyrim.esm");
    private static readonly FormKey NpcA = MutagenFixtures.Fk("000801:Skyrim.esm");
    private static readonly FormKey NpcB = MutagenFixtures.Fk("000802:Skyrim.esm");
    private static readonly FormKey NpcC = MutagenFixtures.Fk("000803:Skyrim.esm");
    private static readonly FormKey Surrogate = MutagenFixtures.Fk("000D01:SkyPatcherMod.esp");

    private const string ModA = "Alpha Faces";
    private const string ModB = "Beta Faces";

    [Fact]
    public void NullSourceSelection_CountsAsNpcOwnFace()
    {
        var settings = new Settings();
        settings.SelectedAppearanceMods[NpcA] = (ModA, FormKey.Null);
        var index = new FaceUsageIndex(settings);

        index.IsFaceUsed(NpcA, ModA).Should().BeTrue();
        index.GetUsers(NpcA, ModA).Should().Equal(NpcA);
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcA).Should().BeEmpty();
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcB).Should().Equal(NpcA);
    }

    [Fact]
    public void GuestSelection_CountsUnderDonorSourceNotRecipient()
    {
        var settings = new Settings();
        settings.SelectedAppearanceMods[NpcB] = (ModA, NpcA);
        var index = new FaceUsageIndex(settings);

        index.IsFaceUsed(NpcA, ModA).Should().BeTrue();
        index.IsFaceUsed(NpcB, ModA).Should().BeFalse();
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcA).Should().Equal(NpcB);
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcB).Should().BeEmpty();
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcC).Should().Equal(NpcB);
    }

    [Fact]
    public void SurrogateSelfSelection_IsIgnored_ButGuestUseOfSurrogateIsCounted()
    {
        var settings = new Settings();
        settings.CachedSkyPatcherTemplates.Add(Surrogate);
        settings.SelectedAppearanceMods[Surrogate] = (ModA, Surrogate);
        var index = new FaceUsageIndex(settings);

        index.IsFaceUsed(Surrogate, ModA).Should().BeFalse(
            "a surrogate NPC selecting its own face is not a real in-game consumer");
        index.GetUsers(Surrogate, ModA).Should().BeEmpty();

        // Now another NPC selects that surrogate's face as a guest.
        settings.SelectedAppearanceMods[NpcA] = (ModA, Surrogate);
        index.Invalidate();

        index.IsFaceUsed(Surrogate, ModA).Should().BeTrue();
        index.GetUsers(Surrogate, ModA).Should().Equal(NpcA);
        index.GetOtherUsers(Surrogate, ModA, excludeNpc: NpcB).Should().Equal(NpcA);
        index.GetOtherUsers(Surrogate, ModA, excludeNpc: NpcA).Should().BeEmpty();
    }

    [Fact]
    public void SameSourceNpcInTwoMods_AreKeptApart_AndModNameComparisonIsOrdinal()
    {
        var settings = new Settings();
        settings.SelectedAppearanceMods[NpcA] = (ModA, NpcA);
        settings.SelectedAppearanceMods[NpcB] = (ModB, NpcA);
        var index = new FaceUsageIndex(settings);

        index.GetUsers(NpcA, ModA).Should().Equal(NpcA);
        index.GetUsers(NpcA, ModB).Should().Equal(NpcB);
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcC).Should().Equal(NpcA);
        index.GetOtherUsers(NpcA, ModB, excludeNpc: NpcC).Should().Equal(NpcB);
        index.IsFaceUsed(NpcA, "Gamma Faces").Should().BeFalse();

        // Matches Favorites' ordinal tuple comparison.
        index.IsFaceUsed(NpcA, ModA.ToLowerInvariant()).Should().BeFalse(
            "mod name matching must use StringComparer.Ordinal to preserve Favorites behavior");
        index.GetUsers(NpcA, ModA.ToLowerInvariant()).Should().BeEmpty();
    }

    [Fact]
    public void GetOtherUsers_ExcludesCurrentNpc_WhileKeepingAllOtherUsers()
    {
        var settings = new Settings();
        settings.SelectedAppearanceMods[NpcA] = (ModA, NpcA);
        settings.SelectedAppearanceMods[NpcB] = (ModA, NpcA);
        settings.SelectedAppearanceMods[NpcC] = (ModA, NpcA);
        var index = new FaceUsageIndex(settings);

        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcA).Should().BeEquivalentTo(new[] { NpcB, NpcC });
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcB).Should().BeEquivalentTo(new[] { NpcA, NpcC });
        index.GetOtherUsers(NpcA, ModA, excludeNpc: Surrogate).Should().BeEquivalentTo(new[] { NpcA, NpcB, NpcC });
    }

    [Fact]
    public void LazyBuild_ReusesIndexAcrossQueries_AndRebuildsOnlyAfterInvalidation()
    {
        var settings = new Settings();
        settings.SelectedAppearanceMods[NpcA] = (ModA, NpcA);
        var index = new FaceUsageIndex(settings);

        index.BuildCount.Should().Be(0, "index must not scan until queried");

        index.IsFaceUsed(NpcA, ModA).Should().BeTrue();
        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcB).Should().Equal(NpcA);
        index.GetOtherUsers(NpcB, ModB, excludeNpc: NpcA).Should().BeEmpty();
        index.BuildCount.Should().Be(1, "multiple tile queries share one built index");

        settings.SelectedAppearanceMods[NpcB] = (ModA, NpcA);
        index.Invalidate();
        index.BuildCount.Should().Be(1, "invalidation is lazy and does not rebuild eagerly");

        index.GetOtherUsers(NpcA, ModA, excludeNpc: NpcA).Should().Equal(NpcB);
        index.BuildCount.Should().Be(2);
    }

    [Fact]
    public void ConsistencyProvider_InvalidatesIndexOnSetClearAndClearAll()
    {
        var settings = new Settings();
        var provider = new NpcConsistencyProvider(settings, new Lazy<VM_Settings>(() => null!));

        provider.FaceUsage.BuildCount.Should().Be(0);
        provider.FaceUsage.IsFaceUsed(NpcA, ModA).Should().BeFalse();
        provider.FaceUsage.BuildCount.Should().Be(1);

        provider.SetSelectedMod(NpcB, ModA, NpcA);
        provider.FaceUsage.BuildCount.Should().Be(1, "SetSelectedMod invalidates lazily");
        provider.FaceUsage.GetOtherUsers(NpcA, ModA, excludeNpc: NpcA).Should().Equal(NpcB);
        provider.FaceUsage.BuildCount.Should().Be(2);

        provider.ClearSelectedMod(NpcB);
        provider.FaceUsage.IsFaceUsed(NpcA, ModA).Should().BeFalse();
        provider.FaceUsage.BuildCount.Should().Be(3);

        provider.SetSelectedMod(NpcA, ModA, NpcA);
        provider.SetSelectedMod(NpcB, ModA, NpcA);
        provider.FaceUsage.GetOtherUsers(NpcA, ModA, excludeNpc: NpcA).Should().Equal(NpcB);
        int buildsBeforeClearAll = provider.FaceUsage.BuildCount;

        provider.ClearAllSelections();
        provider.FaceUsage.BuildCount.Should().Be(buildsBeforeClearAll, "ClearAll invalidates lazily");
        provider.FaceUsage.IsFaceUsed(NpcA, ModA).Should().BeFalse();
        provider.FaceUsage.BuildCount.Should().Be(buildsBeforeClearAll + 1);
    }

    [Fact]
    public void ConsistencyProvider_AddSkyPatcherTemplate_InvalidatesIndex()
    {
        var settings = new Settings();
        var provider = new NpcConsistencyProvider(settings, new Lazy<VM_Settings>(() => null!));

        provider.SetSelectedMod(Surrogate, ModA, Surrogate);
        provider.FaceUsage.IsFaceUsed(Surrogate, ModA).Should().BeTrue(
            "before the donor is flagged as a SkyPatcher template, its own selection counts");
        int buildsBefore = provider.FaceUsage.BuildCount;
        buildsBefore.Should().Be(1);

        provider.AddSkyPatcherTemplate(Surrogate).Should().BeTrue();
        provider.FaceUsage.BuildCount.Should().Be(buildsBefore, "AddSkyPatcherTemplate invalidates lazily");

        provider.FaceUsage.IsFaceUsed(Surrogate, ModA).Should().BeFalse(
            "flagging the donor as a SkyPatcher template must invalidate the index so its self-selection is ignored");
        provider.FaceUsage.BuildCount.Should().Be(buildsBefore + 1);
    }

    [Fact]
    public async Task ConcurrentSetAndQuery_NeverThrowsAndReachesAccurateFinalCount()
    {
        const int totalPicks = 3000;
        var settings = new Settings();
        var provider = new NpcConsistencyProvider(settings, new Lazy<VM_Settings>(() => null!));
        var donor = MutagenFixtures.Fk("000A00:Skyrim.esm");

        using var readerReady = new ManualResetEventSlim(false);
        bool writerDone = false;
        int readerQueries = 0;

        var writer = Task.Run(() =>
        {
            try
            {
                readerReady.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue(
                    "reader should complete its first query before writer starts");
                for (uint i = 1; i <= totalPicks; i++)
                {
                    var target = new FormKey(Skyrim, 0x10000 + i);
                    provider.SetSelectedMod(target, ModA, donor, suppressSaveRequest: true);
                    if (i % 100 == 0)
                    {
                        provider.AddSkyPatcherTemplate(new FormKey(Skyrim, 0x20000 + i));
                    }
                }
            }
            finally
            {
                Volatile.Write(ref writerDone, true);
            }
        });

        var reader = Task.Run(() =>
        {
            var excluded = new FormKey(Skyrim, 0x10001);
            do
            {
                var others = provider.FaceUsage.GetOtherUsers(donor, ModA, excludeNpc: excluded);
                foreach (var fk in others)
                {
                    fk.Should().NotBe(excluded);
                }
                var all = provider.FaceUsage.GetUsers(donor, ModA);
                _ = all.Count;
                _ = provider.FaceUsage.IsFaceUsed(donor, ModA);
                if (Interlocked.Increment(ref readerQueries) == 1)
                {
                    readerReady.Set();
                }
            }
            while (!Volatile.Read(ref writerDone));
        });

        await Task.WhenAll(writer, reader).WaitAsync(TimeSpan.FromSeconds(30));

        readerQueries.Should().BeGreaterThan(0);
        provider.FaceUsage.GetUsers(donor, ModA).Should().HaveCount(totalPicks);
        provider.FaceUsage.GetOtherUsers(donor, ModA, excludeNpc: new FormKey(Skyrim, 0x10001))
            .Should().HaveCount(totalPicks - 1);
    }

    [Fact]
    public void FormatUsedByTooltip_ListsUpToTwentyNames_AndSummarizesOverflow()
    {
        FaceUsageIndex.FormatUsedByTooltip(Array.Empty<string>()).Should().BeEmpty();

        FaceUsageIndex.FormatUsedByTooltip(new[] { "Aela", "Lydia" })
            .Should().Be("Used by 2: Aela, Lydia");

        var twenty = Enumerable.Range(1, 20).Select(i => $"Npc{i:D2}").ToArray();
        var tooltip20 = FaceUsageIndex.FormatUsedByTooltip(twenty);
        tooltip20.Should().StartWith("Used by 20: Npc01, ");
        tooltip20.Should().EndWith("Npc20");
        tooltip20.Should().NotContain("more");

        var twentyFive = Enumerable.Range(1, 25).Select(i => $"Npc{i:D2}").ToArray();
        var tooltip25 = FaceUsageIndex.FormatUsedByTooltip(twentyFive);
        tooltip25.Should().StartWith("Used by 25: Npc01, ");
        tooltip25.Should().Contain("Npc20");
        tooltip25.Should().NotContain("Npc21");
        tooltip25.Should().EndWith("and 5 more");
    }

    [Fact]
    public void FormatJumpEntryLabel_IncludesFormKeyUnlessAlreadyPresent()
    {
        FaceUsageIndex.FormatJumpEntryLabel("Bandit", NpcA)
            .Should().Be($"Bandit ({NpcA})");

        FaceUsageIndex.FormatJumpEntryLabel($"Bandit | {NpcA}", NpcA)
            .Should().Be($"Bandit | {NpcA}");

        FaceUsageIndex.FormatJumpEntryLabel(NpcA.ToString(), NpcA)
            .Should().Be(NpcA.ToString());

        FaceUsageIndex.FormatJumpEntryLabel("", NpcA)
            .Should().Be(NpcA.ToString());
    }
}
