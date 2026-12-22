# NPC Plugin Chooser 2 — Test Suite

xUnit + FluentAssertions test battery for N.P.C.2, modelled on the sibling
`SynthEBD.Tests` project: a large body of pure unit tests plus a Skyrim-SE
integration layer that **skips gracefully** when no game is installed.

## Running

```sh
dotnet test "Tests/NPC Plugin Chooser 2.Tests.csproj" -c Debug
```

The test project lives inside the app's repo (`Tests/`), references the app
project, and is excluded from the app's own compilation via a `<Compile Remove="Tests\**" />`
group in the app csproj. The app exposes its `internal` members to the tests via
`[assembly: InternalsVisibleTo("NPC Plugin Chooser 2.Tests")]` (in `AssemblyInfo.cs`);
genuinely private seams are reached through the `TestSupport/Reflect` helper, so the
production code needed no behavioural changes to become testable.

## Layout

- **`Unit/`** — pure, deterministic tests (models, enums, serialization, converters,
  version/migration logic, `Auxilliary` string/path/record helpers, record-delta diffing,
  patcher constants/extensions, FaceGen analysis, ImagePacker, NPC display/consistency, ETA,
  init warnings). No game, no files, no UI thread.
- **`Harness/`** — deterministic tests that touch the temp filesystem or construct a service
  (update-handler file ops, `PluginArchiveIndex`, `Auxilliary` file helpers, OutputValidator
  parsers/index, SkyPatcher `.ini` emission, FaceFinder/Portrait statics, VM pure helpers).
- **`Integration/`** — tests that need a live Skyrim SE environment, the WPF STA thread, or the
  backend Autofac graph. Each game-dependent test calls `NpcChooserTestEnvironment.TryBuild`
  and, when it returns a skip reason, logs it and passes as a no-op (so CI without Skyrim stays
  green). VM/static-state tests join `NpcChooserIntegrationCollection` so they run sequentially.
  `Integration/Memory/` holds the memory-leak tier (see the dedicated section below).
- **`TestSupport/`** — shared helpers:
  - `MutagenFixtures` — in-memory Skyrim records (`NewMod`/`NewNpc`/`NewRace`); no mocking library.
  - `TempDir` — disposable scratch directory.
  - `StaticStateGuard` — snapshots/restores ReactiveUI schedulers, culture, and the static
    `NpcDiagnosticLogger`.
  - `Reflect` — invoke private members / allocate uninitialized instances for heavy-ctor types.
  - `TestModuleInitializer` — registers the `FormKey` `TypeConverter` once (as `App` does at
    startup) so FormKey-keyed dictionaries round-trip through JSON.

## Harness pieces (mirror of SynthEBD.Tests)

`NpcIssueReportTests` checks single-recipient validation (including shared appearances), effective
outfit/head-editing settings, distributor provenance, blocked/failed/cancelled reports, and the
recommendations-only user message. `NpcIssueReportMenuTests` loads the compiled NPC-list XAML in
the WPF harness and verifies the command receives the clicked row, including a recycled container.
Both use synthetic data and do not require Skyrim. Run them with `--filter FullyQualifiedName~NpcIssueReport`.

- `NpcChooserTestEnvironment` — stands up the real `EnvironmentStateProvider` against the
  installed game (`TryBuild`), or an Invalid (no-game) provider (`Invalid`) for guard tests.
- `WpfStaFixture` — owns one WPF `Application` on a dedicated STA thread; `RunOnStaAsync` marshals
  a test body onto it (needed by view-model and ReactiveCommand tests).
- `NpcChooserHarness` — the backend Autofac graph (the closure rooted at `Patcher`/`Validator`)
  around a supplied environment + settings.

## Golden-output patcher test (`Integration/GoldenOutput/`)

`PatcherGoldenOutputTests` runs the **real `Patcher.RunPatchingLogic` end-to-end** across all 12 setting
combinations ({CreateAndPatch, Create} x {Ignore, Include, IncludeAsNew} x {non-SkyPatcher, SkyPatcher})
and compares the output (plugin records + assets + SkyPatcher `.ini`) against a committed reference set.
Pieces:

- **`GoldenEnvironmentBuilder`** reproduces the exact patch-time environment: vanilla + DLC + Creation Club
  auto-detected from the game Data folder, plus the active extras (USSEP, AI Overhaul) loaded from their
  mod-manager folders and injected via the `EnvironmentStateProvider.UpdateEnvironmentForTest` seam; the
  prior `NPC.esp` output is trimmed.
- **`GoldenComboSettingsBuilder` / `GoldenPatchRunner`** build the per-combo `Settings` (selections, ModSettings,
  the synthetic "Base Game" entry) and drive the patcher exactly as `VM_Run` does.
- **Comparators** — appearance is compared by **resolved EditorID** (merged-in records get fresh FormKeys but
  stable EditorIDs); floats with a small tolerance (the reference round-trips through ESL compaction); assets
  by **content hash** (SkyPatcher FaceGen, whose path embeds an allocated FormID, is matched by content);
  SkyPatcher `.ini` directives semantically (output-plugin pointers compared by presence, not FormID).
  **Face tints are also checked against their source file, read at test time** (`FaceTintSourceOracle`):
  a tint is forwarded byte for byte, so the donor's file in the selected mod (or, for the Base Game
  selection, in the game's own archive) decides its content. A delivered tint that differs from its
  source fails; one that equals its source supersedes a stored reference copy that has gone stale, and
  the test output names it. This is what keeps a game update from failing the suite: the Base Game
  tint in the June reference stopped matching when the game's texture archive was re-issued on
  2026-08-28. Whether a tint is delivered at all is still the reference comparison's job.
- **Machine-specific config** lives in `Tests/TestData/EnvironmentMap.local.json` (gitignored; copy from the
  committed `EnvironmentMap.example.json`). The small reference plugins/tokens/`sel.txt`/`.ini` are committed
  under `Tests/TestData/GoldenReference`; the reference **assets** (meshes/textures) are read from the
  external root named in the local map and are never committed (licensing). The whole suite **skips gracefully**
  when the local map, the referenced paths, or a Skyrim SE install is absent.

All 12 reference combos (including the two SkyPatcher+Include cases, 08 and 11) are captured from the fixed
patcher, so every combo is compared in full. `GoldenCombos.IsStaleForChildClothesFix` is kept as a hook to
tolerate a single known deviation should a future fix invalidate a reference until it is regenerated.

**Base-game-overwrite opt-in.** `GoldenComboSettingsBuilder` sets `OverwriteBaseGameAssets = true` on every
golden mod (see `GoldenOverwriteBaseGameAssets`). The reference predates commit af0b564, which made the
patcher skip non-FaceGen assets landing on vanilla paths unless a mod opts in; with the default (off), 11 of
12 combos report ~34 missing vanilla HeadPart files (beards/brows/eyes/hair/eyecubemap) — the new behaviour
working, not a regression. Opting in was chosen over regenerating because it keeps the June reference valid,
which positively proves nothing *else* in the patcher drifted; regenerating would bake in today's output and
could conceal a real regression behind the skip. The skip decision has its own unit coverage.
`PatcherAppearanceLinksTests` (no game needed) locks the contract of the helper the fix turns on.

### Reference mod versions

The committed reference set + the source-oracle expectations were generated against these exact mod versions.
If you reproduce the reference outputs (or the asset comparison reports a hash mismatch), match these:

| Mod | Version | Notes |
| --- | --- | --- |
| Unofficial Skyrim Special Edition Patch (USSEP) | 4.3.8alpha | environment plugin |
| AI Overhaul SSE | 1.9.5 | USSEP-compatible version installed; environment plugin |
| Nordic Faces | 5.0 | installed just the FaceTints from the main file + the non-SMP FaceGen meshes optional file |
| The Ordinary Women SSE | 3.0 | appearance source |
| WICO - Windsong Immersive Character Overhaul | 0.9f | appearance source |
| RS Children Overhaul | 1.1.3 | appearance source (the source-oracle target) |

Most of these are old and stable. **USSEP is the most likely cause of a failure for anyone cloning the repo:**
its author updates it frequently and removes old versions, so the installed version commonly drifts from
4.3.8alpha. AI Overhaul also updates somewhat often, but its old versions stay available. A USSEP/AI Overhaul
update only breaks the comparison if it happens to touch this small handful of Riverwood NPCs (or
ChildClothes01 / the child races) - unlikely, but not impossible. When it does, the asset comparison's
hash-mismatch message already points at this: regenerate the reference set against the current mod versions.

### Source-oracle record comparison (`SourceOracleTests`)

The golden comparison checks the *output against a trusted reference*; `SourceOracleTests` additionally checks
the *dependency record contents against the source mod*, so it catches both patcher bugs and mistakes in the
golden output. For the RS Children records the patcher writes for Dorthe it serializes each record's full
element tree (Mutagen's YAML serialization, via `RecordYaml`) and compares element by element:

- **Create / Include (wholesale forward):** output record == RS Children's source record, exactly.
- **CreateAndPatch / Include (delta patch):** for each element, output == RS Children's value where RS Children
  differs from the Skyrim.esm base, else == the conflict-winning value (e.g. USSEP) - the delta derived here
  independently from the source/base/winning records.
- **Merged-in-as-new:** each duplicated RS Children record is a faithful element-by-element copy of its source.

FormKey leaves are normalized to EditorID (so merged-in records' remapped FormKeys compare equal); sequences are
compared order-independently; and benign round-trip representation differences (an unset nullable serialized as
`Null` vs omitted, trailing null padding on fixed-size strings) are treated as equal. This is what confirms the
delta patcher leaves untouched elements as the winning version and forwards only the source's real changes.

The test project references `Mutagen.Bethesda.Serialization.Yaml` + its source generator (the generator is
call-site driven, so the assembly that calls `Serialize` must reference it).

## Memory tier (`Integration/Memory/`)

Guards against the RAM growth users hit in long sessions evaluating many NPCs — the leak class fixed in
commit 2312cb6 ("Fix mugshot tile/ModSetting leaks while browsing NPCs"), where per-item VMs stayed rooted
by their subscription to a singleton. It has two layers:

- **`FrontendVmHarness`** — the "drive and manipulate the UI" seam. It stands up the *frontend* half of
  NPC2's Autofac graph (the VM closure rooted at `VM_NpcSelectionBar` / `VM_Mods` plus every backend service
  and CharacterViewer adapter those VMs need), mirroring `App.xaml.cs` verbatim except it omits the WPF
  Views/Splat view-locator wiring and, by default, swaps the real `IOffscreenRenderer` for a no-GPU
  `StubOffscreenRenderer`. `DriveStartupPopulationAsync` reproduces the app's startup population
  (`VM_Settings.InitializeAsync` steps 1–2); `SelectAndWaitAsync` is the "click an NPC" primitive that moves
  `SelectedNpc` and pumps the STA dispatcher until the `CurrentNpcAppearanceMods` tile rebuild completes.
  `InstallStaMainThreadScheduler` points ReactiveUI's main-thread scheduler at the STA dispatcher exactly as
  `App.xaml.cs` does (the reactive rebuild pipeline marshals its result back through it, so the default
  `ImmediateScheduler` a `StaticStateGuard` installs would stall the rebuild — construct the guard with
  `immediateSchedulers: false`). Construct and drive it on the STA thread (`WpfStaFixture`). `MemoryProbe`
  (in `TestSupport/`) provides the measurement helpers: a full-GC settle, byte snapshots, and an append-only
  per-iteration `MemoryReport`.
- **`NpcBrowseMemoryTests`** — the **CI-safe regression**. It drives the bar across NPCs and asserts, via the
  tile's subscription-composite `IsDisposed` flag, that a browsed-away NPC's `VM_NpcsMenuMugshot` tiles have
  been disposed — which is exactly what severs the singleton-`NpcConsistencyProvider` root the leak fix
  targeted. This is deterministic. A GC/`WeakReference` "was it collected" assertion is deliberately avoided:
  each tile's constructor kicks a fire-and-forget `LoadInitialImageAsync` with no cancellation token, which
  keeps the tile reachable until it completes — and under the headless stub renderer that never happens for
  imageless NPCs, making reachability a 100% false positive. Graceful-skips without a Skyrim SE install;
  picks up curated mugshots from `S:\Skyrim Mugshots` when present; skips if too few NPCs yield tiles.
- **`MugshotAcquisitionMemoryDiagnostic`** — **opt-in, local-only** *byte measurement* for the conditions
  that can't run in CI: real-GPU auto-generation (`useRealRenderer: true`), live-network FaceFinder, and the
  curated-mugshot baseline. Each drives a long browse loop and writes managed-heap + working-set bytes per
  iteration to `MemoryReports/*.log` next to the test assembly (a generous absolute ceiling is asserted only
  as a backstop). These are an inert no-op unless opted in — set `NPC2_MEMORY_DIAG=1` or drop a
  `RunMemoryDiag.txt` file next to the test assembly (the app's file-trigger convention). Point curated
  mugshots at `S:\Skyrim Mugshots` (auto-detected when present).

  **GPU caveat:** the real-renderer mode (`RenderAutogen_MemoryOverManyNpcs`) can't actually run under the
  test host — the offscreen renderer initializes GLFW, which OpenTK pins to the process *main* thread. In the
  running app that is the WPF UI thread, but under xUnit the main thread is the runner's and this harness
  drives the UI on a dedicated STA thread, so GLFW refuses (`GLFW can only be called from the main thread!`).
  That mode therefore skips with guidance. A faithful GPU-inclusive memory profile has to be captured from
  the **running app** (browse many NPCs with the Internal renderer and watch memory). The stub-renderer modes
  (curated / FaceFinder) do run here, but note their managed-heap number is inflated by a harness artifact:
  a tile's constructor kicks a fire-and-forget `LoadInitialImageAsync` with no cancellation token, and for
  NPCs whose image never resolves under the stub that task keeps the tile alive regardless of disposal.

## Resource master discovery

`Integration/ResourceMasterDiscoveryTests.cs` reproduces batch selection with a matching curated mugshot
folder and a head part in a disabled resource plugin. It writes two disposable plugins, uses an in-memory
load order, and checks initial import, a resource installed after a cached scan, restart, and individual
refresh. The 2.2.9 upgrade cases retry a previously rejected folder and repair a saved mod without
changing its asset setting. The suite also checks that saved entries leave active masters, NPC sources,
and NPC2 output alone.

## FaceGen discovery tests and benchmark

**Focused tests (`Harness/FaceGenDiscovery*Tests.cs`, run in the normal suite).** Contract tests for the targeted
FaceGen discovery in `BackEnd/FaceGenDiscovery.cs`:

- *Loose* — stated against the consumers: for each layout (FaceGen among many unrelated meshes/textures,
  mesh-only, tint-only, none, mixed casing, nested backup folders, several plugin folders), `FaceGenScanner` and
  `VM_ModSetting.FaceGenExists` must see exactly what they saw through the original cache of every mesh/texture
  (re-implemented in the test as the oracle). Also: duplicate folder references are enumerated once, nothing is
  cached across calls, textures are presented before meshes (which decides the persisted spelling of FaceGen-only
  FormKeys when a mod's facetint/facegeom plugin folders differ only in case), and the refresh path's broader
  "any loose mesh/texture?" question is preserved by its own probe. These tests read `DiscoveryMetrics`' static
  counters, so they run in a non-parallel collection.
- *Archives* — real BSAs written by `TestSupport/BsaFixtureWriter` (uncompressed SE v105 / LE v104, plus
  deliberately malformed variants). The result must always equal enumerating every file through Mutagen; an
  archive whose folder table proves it has no FaceGen is never opened for detail; unsupported versions, missing
  name tables, inconsistent totals, duplicate folder names, truncated or non-BSA files and folders Mutagen cannot
  address all fall back to the full reader (and fail the same way it does); changed archives are re-read, unchanged
  ones are served from the in-process listing cache; and `BsaHandler`'s shared readers and full asset index still
  serve non-FaceGen files afterwards.

**Benchmark (`Integration/Benchmark/`, opt-in, local-only).** `DiscoveryBenchmark` drives the real startup
population (`FrontendVmHarness.DriveStartupPopulationAsync`) against a Mod Organizer 2 instance — by default
`S:\Skyrim NPC Selection`, profile `NPC Test` — in one fresh test-host process per run, for either the legacy or
the targeted discovery (`FaceGenDiscovery.UseLegacyImplementation`, an internal switch the app never sets).
`Mo2ProfileEnvironment` resolves the environment the way the MO2 VFS would (Data folder from `ModOrganizer.ini`'s
`gamePath`, profile plugins resolved by `modlist.txt` priority) instead of auto-detecting, and the test **fails**
rather than skipping when enabled but unable to resolve it. It is inert unless `NPC2_DISCOVERY_BENCH=1`.

```sh
python Tests/Benchmark/run_discovery_benchmark.py --scenarios cold,warm,refresh-all --runs 6
python Tests/Benchmark/make_refresh_fixture.py        # disposable subset for the refresh-mod scenario
python Tests/Benchmark/report_discovery_benchmark.py <results-dir> --out <prefix>
python Tests/Benchmark/manifest_stability.py <results-dir> --scenario cold
```

The driver builds Release once (not timed), copies the test output to `Tests/bin/DiscoveryBench/bin` so every
file the app writes (Settings.json, RaceEvalCache.json, ModIssuesCache.json, analysis logs) stays there, copies
the Debug app's `Settings.json` as input without modifying it, and alternates the variants in ABBA order.
Scenarios: `cold` (empty discovery caches), `warm` (persisted caches from a seeding cold run), `refresh-all`
(Refresh All after a warm start; includes the method's fixed ~1.1 s of `Task.Delay`), `refresh-mod` (single-mod
refresh of a fixture copy, optionally after a controlled archive + loose change). Every run writes a normalized
manifest (`DiscoveryManifest`); `compare_manifests.py` diffs two, `manifest_stability.py` separates variant
differences from run-to-run nondeterminism across many runs. Timings use process-wide counters
(`GC.GetTotalAllocatedBytes(precise: true)`, `Process.TotalProcessorTime`), and `DiscoveryMetrics` counters are
logical work counts, not physical I/O. The OS file cache is not flushed: runs are fresh *processes*, not cold disks.

## Known gaps / future work
- **`EasyNpcTranslator` dialogs** require manual UI verification. `EasyNpcProfile` and
  `EasyNpcTransfer` cover the shared EasyNPC/NEXT profile grammar, autosave replay, source
  matching, unsupported choices, and profile updates with deterministic unit tests.
- A handful of seams that require real `.bsa` archives or the GL renderer are exercised only
  indirectly; their empty-state/pure branches are covered.
