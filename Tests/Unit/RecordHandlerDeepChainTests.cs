using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Cache.Internals.Implementations;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The dependency walks in <c>RecordHandler</c> recurse once per link, and reset their depth limit
/// every time a link resolves inside the selected mod. A mod that overrides a long, connected chain
/// of its master's records — Falskaar under Include As New, reported as a 0xC00000FD stack overflow in
/// coreclr.dll — therefore recursed as deep as the chain is long, with nothing to stop it. A stack
/// overflow cannot be caught in .NET; it kills the process with no log.
///
/// <para>Each walk runs on a thread with a deliberately small 1 MB stack, the size of a default
/// thread-pool thread, over a chain far deeper than 1 MB of frames can hold. Before the fix this
/// test crashed the test host; it now has to complete.</para>
/// </summary>
public class RecordHandlerDeepChainTests
{
    private static readonly ModKey BaseKey = ModKey.FromFileName("Base.esm");
    private static readonly ModKey ModKeyEsp = ModKey.FromFileName("Appearance.esp");
    private static readonly ModKey OutputKey = ModKey.FromFileName("NPC.esp");

    private const int ChainLength = 20_000;
    private const int SmallStack = 1024 * 1024;

    private sealed record Fixture(RecordHandler Handler, SkyrimMod OutputMod, FormList Head);

    /// <summary>
    /// Base.esm holds FormList[0] → FormList[1] → … → FormList[N-1]; Appearance.esp overrides every
    /// one of them, so every hop is a record the mod carries and the search follows the whole chain
    /// (a form list is otherwise terminal; a chain of the mod's own edits is followed through any type).
    /// </summary>
    private static Fixture Build()
    {
        var baseMod = new SkyrimMod(BaseKey, SkyrimRelease.SkyrimSE);
        var appearanceMod = new SkyrimMod(ModKeyEsp, SkyrimRelease.SkyrimSE);
        var outputMod = new SkyrimMod(OutputKey, SkyrimRelease.SkyrimSE);

        var lists = new List<FormList>(ChainLength);
        for (int i = 0; i < ChainLength; i++) lists.Add(baseMod.FormLists.AddNew());
        for (int i = 0; i < ChainLength - 1; i++) lists[i].Items.Add(lists[i + 1]);
        foreach (var list in lists)
        {
            var ovr = appearanceMod.FormLists.GetOrAddAsOverride(list);
            ovr.EditorID = "Overridden";
        }

        var env = Reflect.Uninitialized<EnvironmentStateProvider>();
        Reflect.SetField(env, "OutputMod", outputMod);
        var handler = new RecordHandler(env, null!, new Settings());

        var caches = Reflect.GetField<
            System.Collections.Concurrent.ConcurrentDictionary<
                ModKey, ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>>>(handler, "_modLinkCaches");
        caches[BaseKey] = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>(baseMod, new LinkCachePreferences());
        caches[ModKeyEsp] = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>(appearanceMod, new LinkCachePreferences());
        // The plugin behind each cache: the override search reads the mod's own list from it.
        var plugins = Reflect.GetField<
            System.Collections.Concurrent.ConcurrentDictionary<ModKey, ISkyrimModGetter>>(handler, "_modLinkCachePlugins");
        plugins[BaseKey] = baseMod;
        plugins[ModKeyEsp] = appearanceMod;

        return new Fixture(handler, outputMod, lists[0]);
    }

    /// <summary>Runs <paramref name="body"/> on a thread with <see cref="SmallStack"/>.</summary>
    private static void RunOnSmallStack(Action body)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }, SmallStack);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    [Fact]
    public void IncludeAsNewWalk_DeepOverrideChain_DoesNotOverflowTheStack()
    {
        var fx = Build();
        HashSet<IMajorRecord> merged = new();

        RunOnSmallStack(() =>
        {
            var exceptions = new List<string>();
            var rootRecord = new Npc(fx.OutputMod.GetNextFormKey(), SkyrimRelease.SkyrimSE);
            merged = fx.Handler.DuplicateOverridesFromRoots(new[] { fx.Head.ToLink() }, NpcRootFieldCatalog.Defaults,
                rootRecord, new List<ModKey> { ModKeyEsp }, ref exceptions, new HashSet<FormKey>(),
                CancellationToken.None, appearanceTypes: null);
        });

        merged.Should().HaveCount(ChainLength);
        fx.OutputMod.FormLists.Should().HaveCount(ChainLength, "every overridden list in the chain is copied");
    }

    [Fact]
    public void IncludeWalk_DeepOverrideChain_DoesNotOverflowTheStack()
    {
        var fx = Build();
        var collected = new HashSet<IModContext<ISkyrimMod, ISkyrimModGetter, IMajorRecord, IMajorRecordGetter>>();

        RunOnSmallStack(() =>
        {
            collected = fx.Handler.CollectOverridesFromRoots(new[] { fx.Head.ToLink() }, NpcRootFieldCatalog.Defaults,
                new List<ModKey> { ModKeyEsp }, new HashSet<FormKey>(), CancellationToken.None, appearanceTypes: null);
        });

        collected.Should().HaveCount(ChainLength, "every overridden list in the chain is an override to collect");
    }
}
