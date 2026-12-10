using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Mutagen.Bethesda.Plugins;
using Newtonsoft.Json;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.View_Models;

namespace NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;

public enum GenerationSource
{
    None,
    FaceFinderCache,
    FaceFinderDownload,
    /// <summary>
    /// FaceFinder confirmed the API has a mugshot for this NPC, but the
    /// caller asked us not to download the bytes — used by the batch flow
    /// when <see cref="Settings.CacheFaceFinderImages"/> is off, so the
    /// roundtrip-per-NPC cost still buys availability info (skipping local
    /// generation for NPCs FaceFinder will serve at view time) without
    /// burning bandwidth on bytes nobody persists or displays.
    /// </summary>
    FaceFinderAvailable,
    InternalRenderer,
    LegacyRenderer,
}

/// <summary>
/// Outcome of a single-NPC mugshot generation attempt.
/// <para><see cref="Generated"/> = a new file was written this call.
/// <see cref="AlreadyCurrent"/> = an up-to-date file already existed and was
/// reused. Either of those two means the NPC has a mugshot at
/// <see cref="OutputPath"/>; <see cref="Source"/> tells the caller which
/// pipeline produced it. <see cref="Source"/> = <see cref="GenerationSource.None"/>
/// means nothing was produced (caller should try the next pipeline or skip).</para>
/// </summary>
public sealed record GenerationResult(
    bool Generated,
    bool AlreadyCurrent,
    string? OutputPath,
    GenerationSource Source,
    IReadOnlyList<string> MissingMeshes,
    IReadOnlyList<string> MissingTextures,
    string? FaceFinderExternalUrl,
    byte[]? InMemoryImageBytes)
{
    public static readonly GenerationResult None = new(
        Generated: false,
        AlreadyCurrent: false,
        OutputPath: null,
        Source: GenerationSource.None,
        MissingMeshes: Array.Empty<string>(),
        MissingTextures: Array.Empty<string>(),
        FaceFinderExternalUrl: null,
        InMemoryImageBytes: null);

    /// <summary>A FaceGen-vs-records mismatch reason (dark-face risk) detected at
    /// render time, or read back from a cached PNG's metadata. Null when none.
    /// Non-positional so the many existing constructor call sites are unaffected.</summary>
    public string? FaceGenMismatch { get; init; }

    /// <summary>Stale-physics-config notices (an attire mesh links an SMP/HDT
    /// physics XML that doesn't exist) detected at render time, or read back
    /// from a cached PNG's staleness-neutral metadata key. Informational only:
    /// the render is correct, so these never count as missing assets and never
    /// re-stale the mugshot. Non-positional like <see cref="FaceGenMismatch"/>
    /// so existing constructor call sites are unaffected.</summary>
    public IReadOnlyList<string> PhysicsConfigNotices { get; init; } = Array.Empty<string>();

    /// <summary>Missing outfit/headgear assets (attire-override meshes that didn't
    /// resolve/render, plus attire textures the override build couldn't decode),
    /// detected at render time or read back from a cached PNG's metadata. Unlike
    /// <see cref="PhysicsConfigNotices"/> these are real missing assets — they route
    /// to the outfit-asset icon and are re-render-eligible. Non-positional so
    /// existing constructor call sites are unaffected.</summary>
    public IReadOnlyList<string> MissingOutfitAssets { get; init; } = Array.Empty<string>();

    /// <summary>Non-vanilla assets the render pulled from the data folder because
    /// they weren't in the mod's Corresponding Mod Folders (runtime dependencies —
    /// whichever mod supplies them must stay activated), detected at render time
    /// or read back from a cached PNG's staleness-neutral metadata key. Like
    /// <see cref="PhysicsConfigNotices"/> these are informational: the render is
    /// correct, they never count as missing assets, and they never re-stale the
    /// mugshot. Non-positional so existing constructor call sites are unaffected.</summary>
    public IReadOnlyList<string> DataFolderAssets { get; init; } = Array.Empty<string>();

    public bool ProducedFile => OutputPath != null && (Generated || AlreadyCurrent);
    public bool ProducedAnything => ProducedFile || InMemoryImageBytes != null;
}

/// <summary>
/// File-producing core of the per-NPC mugshot pipeline. Owns the pipeline
/// branching (FaceFinder cache → FaceFinder API → Internal renderer → Legacy
/// renderer) but does NOT touch any UI state. Two callers consume it:
///
/// <list type="bullet">
/// <item><see cref="VM_NpcsMenuMugshot"/> wraps each call with the UI side-effects
/// (setting the tile's image, updating the selection-bar cache, applying the
/// missing-asset overlay, adding the FaceFinder external URL chip).</item>
/// <item>The Settings → "Generate All Mugshots" batch flow drives it directly
/// across every NPC in every mod.</item>
/// </list>
///
/// Splitting the file-producing work out of the tile VM ensures the batch flow
/// uses exactly the pipeline the user has configured (Internal vs Legacy via
/// <see cref="MugshotRenderer"/>; FaceFinder optional) and stays in sync if
/// the per-NPC path evolves.
/// </summary>
public sealed class BatchMugshotGenerator
{
    private readonly Settings _settings;
    private readonly InternalMugshotGenerator _internalGenerator;
    private readonly RenderLogCapture _renderLogs;
    private readonly PortraitCreator _portraitCreator;
    private readonly FaceFinderClient _faceFinderClient;
    private readonly MugshotStalenessChecker _stalenessChecker;
    private readonly GeneratedMugshotTracker _autoGenTracker;
    private readonly FaceFinderCacheTracker _faceFinderTracker;
    private readonly EventLogger _eventLogger;
    private readonly OutfitDistribution.OutfitDisplayResolver _outfitDisplayResolver;
    private readonly Adapters.NpcChooserBsaProviderAdapter _bsaAdapter;

    public BatchMugshotGenerator(
        Settings settings,
        InternalMugshotGenerator internalGenerator,
        RenderLogCapture renderLogs,
        PortraitCreator portraitCreator,
        FaceFinderClient faceFinderClient,
        MugshotStalenessChecker stalenessChecker,
        GeneratedMugshotTracker autoGenTracker,
        FaceFinderCacheTracker faceFinderTracker,
        EventLogger eventLogger,
        OutfitDistribution.OutfitDisplayResolver outfitDisplayResolver,
        Adapters.NpcChooserBsaProviderAdapter bsaAdapter)
    {
        _bsaAdapter = bsaAdapter;
        _settings = settings;
        _internalGenerator = internalGenerator;
        _renderLogs = renderLogs;
        _portraitCreator = portraitCreator;
        _faceFinderClient = faceFinderClient;
        _stalenessChecker = stalenessChecker;
        _autoGenTracker = autoGenTracker;
        _faceFinderTracker = faceFinderTracker;
        _eventLogger = eventLogger;
        _outfitDisplayResolver = outfitDisplayResolver;
    }

    /// <summary>Builds the lazy depicted-outfit identity provider the
    /// staleness checker uses for v12+ PNGs. Resolves against the persisted
    /// ModSetting named by <paramref name="modDisplayName"/>;
    /// <paramref name="targetNpcFormKey"/> is the patch target (null = the
    /// rendered NPC is its own target).</summary>
    private Func<string> MakeOutfitIdentityProvider(
        FormKey npcFormKey, FormKey? targetNpcFormKey, string modDisplayName)
    {
        return () =>
        {
            var sourceMod = _settings.ModSettings.FirstOrDefault(m => m.DisplayName == modDisplayName);
            var (includeOutfit, _) = _settings.GetEffectiveAttireFlags(npcFormKey);
            return _outfitDisplayResolver.ResolveForDisplay(
                       targetNpcFormKey ?? npcFormKey, npcFormKey, sourceMod, includeOutfit).IdentityStamp
                   + _outfitDisplayResolver.ComputeWigIdentitySuffix(npcFormKey, sourceMod, includeOutfit,
                       targetNpcFormKey);
        };
    }

    /// <summary>
    /// Computes the per-mod mugshot folder root (one level above the
    /// FormKey-named PNG). Used by the per-NPC VM to register the folder on
    /// the associated mod's MugShotFolderPaths after a successful render.
    /// </summary>
    public static string GetAutoGenModFolder(Settings settings, string modName)
    {
        return Path.Combine(Settings.GetEffectiveAutogenMugshotsFolder(settings), modName);
    }

    public static string GetAutoGenSavePath(Settings settings, string modName, FormKey npcFormKey)
    {
        return Path.Combine(
            GetAutoGenModFolder(settings, modName),
            npcFormKey.ModKey.ToString(),
            $"{npcFormKey.ID:X8}.png");
    }

    /// <summary>
    /// Per-mod FaceFinder cache root (one level above the FormKey-named
    /// PNG/WEBP). Used by the per-NPC VM to register the folder on the
    /// associated mod's MugShotFolderPaths after a successful download or
    /// cache hit, so the file is discoverable by the mugshot lookup on the
    /// next NPC switch and on subsequent app launches.
    /// </summary>
    public static string GetFaceFinderModFolder(Settings settings, string modName)
    {
        return Path.Combine(Settings.GetEffectiveFaceFinderMugshotsFolder(settings), modName);
    }

    private static string GetFaceFinderBaseSavePath(Settings settings, string modName, FormKey npcFormKey)
    {
        return Path.Combine(
            GetFaceFinderModFolder(settings, modName),
            npcFormKey.ModKey.ToString(),
            $"{npcFormKey.ID:X8}");
    }

    /// <summary>
    /// Mirrors phase 1 of <c>VM_NpcsMenuMugshot.GenerateMugshotAsync</c>:
    /// uses the local FaceFinder cache when current, otherwise queries the
    /// FaceFinder API and (optionally) downloads a fresh image.
    ///
    /// <para>When <paramref name="downloadBytesIfHit"/> is true (the per-NPC
    /// tile path): on an API hit, the bytes are fetched and either persisted
    /// to disk (when <see cref="Settings.CacheFaceFinderImages"/> is on) or
    /// returned via <see cref="GenerationResult.InMemoryImageBytes"/> for
    /// session-only display.</para>
    ///
    /// <para>When <paramref name="downloadBytesIfHit"/> is false (the batch
    /// flow with caching off): the API roundtrip still happens — its answer
    /// is the whole point — but the image download is skipped. The result
    /// reports <see cref="GenerationSource.FaceFinderAvailable"/> so the
    /// batch can count the NPC as "FaceFinder will serve this at view time"
    /// and skip the local renderer for it.</para>
    /// </summary>
    /// <summary>Cheap check used by tile VMs on construction: returns true
    /// (and the path) when a FaceFinder-cached image exists for this NPC+mod
    /// AND its sidecar metadata is parseable. Sidecar-less caches are
    /// treated as fresh — same policy as <see cref="FaceFinderClient.IsCacheStaleAsync"/>'s
    /// "no metadata = preserve" branch (manually-downloaded files). No HTTP
    /// call. Used to skip the priority loop's HTTP staleness roundtrip when
    /// the user revisits an NPC whose FaceFinder image is already cached.
    /// </summary>
    public bool TryGetExistingFreshFaceFinderPath(
        FormKey npcFormKey, string modName, out string? path)
    {
        path = null;
        if (!_settings.UseFaceFinderFallback) return false;
        if (!_settings.CacheFaceFinderImages) return false;

        var baseSavePath = GetFaceFinderBaseSavePath(_settings, modName, npcFormKey);
        var existing = Auxilliary.FindExistingCachedImage(baseSavePath);
        if (existing == null) return false;

        var metadataPath = existing + FaceFinderClient.MetadataFileExtension;
        if (!File.Exists(metadataPath))
        {
            path = existing;
            return true;
        }

        try
        {
            var json = File.ReadAllText(metadataPath);
            var metadata = JsonConvert.DeserializeObject<FaceFinderClient.FaceFinderMetadata>(json);
            if (metadata != null && metadata.Source == "FaceFinder")
            {
                path = existing;
                return true;
            }
        }
        catch
        {
            // Corrupt sidecar — fall through and let the priority loop's
            // API path re-validate.
        }
        return false;
    }

    public async Task<GenerationResult> TryFaceFinderAsync(
        FormKey npcFormKey, string modName, CancellationToken token,
        bool downloadBytesIfHit = true)
    {
        if (!_settings.UseFaceFinderFallback) return GenerationResult.None;

        try
        {
            var baseSavePath = GetFaceFinderBaseSavePath(_settings, modName, npcFormKey);

            // Cache check first — staleness is decided per-file via API
            // metadata sidecar so we don't spend an HTTP roundtrip on
            // already-current images.
            string? existingCachedFile = Auxilliary.FindExistingCachedImage(baseSavePath);
            string? metaExternalUrl = null;
            if (_settings.CacheFaceFinderImages && existingCachedFile != null)
            {
                var metadata = await _faceFinderClient.ReadMetadataAsync(existingCachedFile);
                metaExternalUrl = metadata?.ExternalUrl;

                bool isStale = await _faceFinderClient.IsCacheStaleAsync(
                    existingCachedFile, npcFormKey, modName);
                if (!isStale)
                {
                    return new GenerationResult(
                        Generated: false,
                        AlreadyCurrent: true,
                        OutputPath: existingCachedFile,
                        Source: GenerationSource.FaceFinderCache,
                        MissingMeshes: Array.Empty<string>(),
                        MissingTextures: Array.Empty<string>(),
                        FaceFinderExternalUrl: metaExternalUrl,
                        InMemoryImageBytes: null);
                }
            }

            // No fresh cache — query the API and (if requested) write to disk.
            var faceData = await _faceFinderClient.GetFaceDataAsync(npcFormKey, modName);
            if (faceData == null || string.IsNullOrWhiteSpace(faceData.ImageUrl))
            {
                return GenerationResult.None;
            }

            // Availability-only short-circuit: caller wants the API's answer
            // (so it can skip local generation for NPCs FaceFinder will serve
            // at view time) but doesn't want us to download the bytes — used
            // by the batch when CacheFaceFinderImages is off, where there's
            // nothing to persist and nothing to display this session.
            if (!downloadBytesIfHit)
            {
                return new GenerationResult(
                    Generated: false,
                    AlreadyCurrent: false,
                    OutputPath: null,
                    Source: GenerationSource.FaceFinderAvailable,
                    MissingMeshes: Array.Empty<string>(),
                    MissingTextures: Array.Empty<string>(),
                    FaceFinderExternalUrl: faceData.ExternalUrl,
                    InMemoryImageBytes: null);
            }

            using var client = new HttpClient();
            var imageData = await client.GetByteArrayAsync(faceData.ImageUrl, token);

            string? finalSavePath = null;
            if (_settings.CacheFaceFinderImages)
            {
                // Unrecognized bytes (e.g. an HTML error page) throw, as ImageSharp's DetectFormat did,
                // rather than being cached under an image extension.
                var extension = ImageHeaderReader.DetectExtension(imageData)
                                ?? throw new NotSupportedException("Downloaded FaceFinder data is not a recognized image format.");
                finalSavePath = $"{baseSavePath}.{extension}";

                Directory.CreateDirectory(Path.GetDirectoryName(finalSavePath)!);
                try
                {
                    await File.WriteAllBytesAsync(finalSavePath, imageData, token);
                    await _faceFinderClient.WriteMetadataAsync(finalSavePath, faceData);
                    _faceFinderTracker.Track(finalSavePath);
                }
                catch
                {
                    _faceFinderTracker.TrackIfFileExists(finalSavePath);
                    throw;
                }
            }

            return new GenerationResult(
                Generated: finalSavePath != null,
                AlreadyCurrent: false,
                OutputPath: finalSavePath,
                Source: GenerationSource.FaceFinderDownload,
                MissingMeshes: Array.Empty<string>(),
                MissingTextures: Array.Empty<string>(),
                FaceFinderExternalUrl: faceData.ExternalUrl,
                // Surface the bytes only when we didn't persist — caller (the
                // per-NPC tile) can paint from memory; the batch flow ignores
                // this since it only invokes us when caching is on.
                InMemoryImageBytes: finalSavePath == null ? imageData : null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"BatchMugshotGenerator FaceFinder failed for {npcFormKey} ({modName}): {ex.Message}");
            _eventLogger.Log($"BATCH_GEN FaceFinder error for {npcFormKey}: {ex.Message}", "BATCH_GEN_ERROR");
            return GenerationResult.None;
        }
    }

    /// <summary>Variant of <see cref="TryFaceFinderAsync"/> for the
    /// mod-batch path: the caller has already fetched the server-side face
    /// metadata via <see cref="FaceFinderClient.GetAllFacesForModAsync"/>,
    /// so we skip the per-NPC API probe and compare the supplied
    /// <paramref name="serverUpdatedAt"/> directly against the cached
    /// sidecar's timestamp. Same return-shape contract as TryFaceFinderAsync
    /// so the batch loop's outcome counters stay symmetric (FaceFinderCache /
    /// FaceFinderAvailable / FaceFinderDownload).</summary>
    public async Task<GenerationResult> ProcessKnownFaceAsync(
        FormKey npcFormKey,
        string modName,
        string imageUrl,
        DateTime serverUpdatedAt,
        string? externalUrl,
        bool downloadBytesIfHit,
        CancellationToken token)
    {
        if (!_settings.UseFaceFinderFallback) return GenerationResult.None;

        try
        {
            var baseSavePath = GetFaceFinderBaseSavePath(_settings, modName, npcFormKey);

            // Cache check — direct timestamp compare against the metadata
            // sidecar. Skips the IsCacheStaleAsync HTTP roundtrip since the
            // caller already has the authoritative server timestamp.
            string? existingCachedFile = Auxilliary.FindExistingCachedImage(baseSavePath);
            if (_settings.CacheFaceFinderImages && existingCachedFile != null)
            {
                var metadata = await _faceFinderClient.ReadMetadataAsync(existingCachedFile);
                if (metadata != null && metadata.UpdatedAt >= serverUpdatedAt)
                {
                    return new GenerationResult(
                        Generated: false,
                        AlreadyCurrent: true,
                        OutputPath: existingCachedFile,
                        Source: GenerationSource.FaceFinderCache,
                        MissingMeshes: Array.Empty<string>(),
                        MissingTextures: Array.Empty<string>(),
                        FaceFinderExternalUrl: metadata.ExternalUrl ?? externalUrl,
                        InMemoryImageBytes: null);
                }
            }

            // Availability-only short-circuit — same semantics as
            // TryFaceFinderAsync: caller asked us to not pay the download
            // cost. The batch's CacheFaceFinderImages=off branch uses this.
            if (!downloadBytesIfHit)
            {
                return new GenerationResult(
                    Generated: false,
                    AlreadyCurrent: false,
                    OutputPath: null,
                    Source: GenerationSource.FaceFinderAvailable,
                    MissingMeshes: Array.Empty<string>(),
                    MissingTextures: Array.Empty<string>(),
                    FaceFinderExternalUrl: externalUrl,
                    InMemoryImageBytes: null);
            }

            using var client = new HttpClient();
            var imageData = await client.GetByteArrayAsync(imageUrl, token);

            string? finalSavePath = null;
            if (_settings.CacheFaceFinderImages)
            {
                // Unrecognized bytes (e.g. an HTML error page) throw, as ImageSharp's DetectFormat did,
                // rather than being cached under an image extension.
                var extension = ImageHeaderReader.DetectExtension(imageData)
                                ?? throw new NotSupportedException("Downloaded FaceFinder data is not a recognized image format.");
                finalSavePath = $"{baseSavePath}.{extension}";

                Directory.CreateDirectory(Path.GetDirectoryName(finalSavePath)!);
                try
                {
                    await File.WriteAllBytesAsync(finalSavePath, imageData, token);
                    await _faceFinderClient.WriteMetadataAsync(finalSavePath, new FaceFinderResult
                    {
                        ImageUrl = imageUrl,
                        UpdatedAt = serverUpdatedAt,
                        ExternalUrl = externalUrl,
                    });
                    _faceFinderTracker.Track(finalSavePath);
                }
                catch
                {
                    _faceFinderTracker.TrackIfFileExists(finalSavePath);
                    throw;
                }
            }

            return new GenerationResult(
                Generated: finalSavePath != null,
                AlreadyCurrent: false,
                OutputPath: finalSavePath,
                Source: GenerationSource.FaceFinderDownload,
                MissingMeshes: Array.Empty<string>(),
                MissingTextures: Array.Empty<string>(),
                FaceFinderExternalUrl: externalUrl,
                InMemoryImageBytes: finalSavePath == null ? imageData : null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"BatchMugshotGenerator ProcessKnownFace failed for {npcFormKey} ({modName}): {ex.Message}");
            _eventLogger.Log($"BATCH_GEN ProcessKnownFace error for {npcFormKey}: {ex.Message}", "BATCH_GEN_ERROR");
            return GenerationResult.None;
        }
    }

    /// <summary>
    /// Mirrors phase 2 of <c>VM_NpcsMenuMugshot.GenerateMugshotAsync</c>:
    /// dispatches to the user-selected renderer (Internal vs
    /// LegacyPortraitCreator) gated by <see cref="MugshotStalenessChecker.NeedsRegeneration"/>
    /// so up-to-date PNGs are reused. The Internal path needs the persisted
    /// <see cref="ModSetting"/> for asset-resolution scoping; the Legacy path
    /// needs the live <see cref="VM_ModSetting"/> for the FaceGen NIF lookup
    /// (which walks <c>CorrespondingFolderPaths</c>). Both are looked up by
    /// display name internally so callers only have to supply the VM.
    /// </summary>
    /// <summary>Cheap check used by tile VMs on construction: returns true
    /// (and the path) when a previously-generated autogen PNG exists at the
    /// canonical save path AND the staleness checker classifies it fresh.
    /// Lets the tile skip the priority loop on NPC revisit. The staleness
    /// check only reads PNG metadata + JSON parse — no rendering, no NIF
    /// lookup, no network. Safe for both Internal and Legacy renderers:
    /// Legacy's NIF-path input to <see cref="MugshotStalenessChecker.NeedsRegeneration"/>
    /// is only used for an SHA compare against stamped metadata, not for a
    /// fresh FaceGen lookup, so passing null still catches every drift case
    /// (renderer/resolution/version/settings hash).</summary>
    /// <para>Deliberately NOT gated on <see cref="Settings.UsePortraitCreatorFallback"/>.
    /// That setting is labelled "Auto-Generate missing mugshots" and means "render new
    /// ones", not "hide the ones I already have": a render the user paid seconds for
    /// (or asked for explicitly via the tile's Generate Mugshot command, which works
    /// with the setting off) must keep showing after they switch auto-generation back
    /// off. The generation gate stays on <see cref="RunSelectedRendererAsync"/>. This
    /// also matches the Mods tab, which has always listed whatever is on disk in the
    /// AutoGen folder (<c>VM_Mods.ShowMugshotsAsync</c>).</para>
    public bool TryGetExistingFreshAutoGenPath(
        FormKey npcFormKey, VM_ModSetting modSetting, out string? path, FormKey? targetNpcFormKey = null)
    {
        path = null;
        if (modSetting == null) return false;

        var savePath = GetAutoGenSavePath(_settings, modSetting.DisplayName, npcFormKey);
        if (!File.Exists(savePath)) return false;

        if (_stalenessChecker.NeedsRegeneration(savePath, npcFormKey,
                effectiveOutfitIdentityProvider: MakeOutfitIdentityProvider(npcFormKey, targetNpcFormKey, modSetting.DisplayName)))
        {
            return false;
        }

        path = savePath;
        return true;
    }

    /// <summary>Staleness-agnostic sibling of <see cref="TryGetExistingFreshAutoGenPath"/>:
    /// returns true (and the path) whenever a previously-generated autogen PNG
    /// exists at the canonical save path, fresh OR stale. Lets a freshly-built
    /// tile display the existing cached render immediately instead of the
    /// placeholder while any staleness-driven re-render proceeds in the
    /// background. This decouples "what to show right now" from the staleness
    /// verdict, so neither a launch-time false-positive stale verdict (the outfit
    /// / wig identity it compares depends on link-cache + config state that is
    /// still warming when the first NPC view is built) nor a render that gets
    /// cancelled by startup layout churn can leave an already-cached NPC showing
    /// the placeholder. No render, no NIF lookup, no network — just a file probe.</summary>
    /// <summary>True when a cached autogen PNG exists for this (NPC, mod) AND its
    /// stamped metadata records missing installable assets — i.e. the render is
    /// incomplete and re-rendering could actually improve it.
    /// <para>Scopes the AG button's forced re-render. No cached file means there
    /// is nothing to force: the normal path already treats a missing PNG as stale
    /// and renders it. Only the Internal renderer stamps these arrays, so Legacy
    /// PNGs answer false and keep the plain staleness behavior.</para></summary>
    /// <summary>Pass-through to <see cref="MugshotStalenessChecker.ResetMissingAssetRerenderClaims"/>
    /// for the explicit Generate-All batch (VM_Settings has this generator injected,
    /// not the checker).</summary>
    public void ResetMissingAssetRerenderClaims() => _stalenessChecker.ResetMissingAssetRerenderClaims();

    /// <summary>Internal-renderer GenerateAsync calls queued or running.</summary>
    public int InFlightRenders => _internalGenerator.InFlightRenders;

    /// <summary>Opens the BSA index ahead of the first render (idempotent).</summary>
    public void EnsureArchivesOpened() => _bsaAdapter.EnsureAllArchivesOpened();

    /// <summary>Warms the renderer's CPU caches for one NPCs-menu tile that would need a
    /// render: auto-generation on, the Internal renderer selected, and no fresh autogen
    /// or cached FaceFinder image (the tile would show those instead). Curated mugshots
    /// are filtered by the caller. Returns true when a prewarm ran.</summary>
    public async Task<bool> PrewarmTileIfNeededAsync(
        FormKey npcFormKey, VM_ModSetting modSetting, FormKey? targetNpcFormKey, CancellationToken token)
    {
        if (modSetting == null) return false;
        if (!_settings.UsePortraitCreatorFallback || _settings.SelectedRenderer != MugshotRenderer.Internal) return false;
        if (TryGetExistingFreshAutoGenPath(npcFormKey, modSetting, out _, targetNpcFormKey)) return false;
        if (TryGetExistingFreshFaceFinderPath(npcFormKey, modSetting.DisplayName, out _)) return false;
        var sourceMod = _settings.ModSettings.FirstOrDefault(m => m.DisplayName == modSetting.DisplayName);
        return await _internalGenerator.PrewarmTileAsync(npcFormKey, sourceMod, targetNpcFormKey, token)
            .ConfigureAwait(false);
    }

    /// <summary>Applies a new Max parallel renders value to both renderers without a restart
    /// (VM_Settings has this generator injected, not the renderers).</summary>
    public void SetMaxParallelRenders(int maxParallel)
    {
        _internalGenerator.SetMaxParallelRenders(maxParallel);
        _portraitCreator.SetMaxParallelRenders(maxParallel);
    }

    public bool ExistingAutoGenHasMissingAssets(FormKey npcFormKey, VM_ModSetting modSetting)
    {
        if (modSetting == null) return false;
        var savePath = GetAutoGenSavePath(_settings, modSetting.DisplayName, npcFormKey);
        if (!File.Exists(savePath)) return false;
        return InternalMugshotMetadata.RecordsMissingInstallableAssets(
            MugshotPngMetadata.TryRead(savePath));
    }

    /// <para>Like its fresh-only sibling, not gated on
    /// <see cref="Settings.UsePortraitCreatorFallback"/> — see that method's note.</para>
    public bool TryGetExistingAutoGenPath(
        FormKey npcFormKey, VM_ModSetting modSetting, out string? path)
    {
        path = null;
        if (modSetting == null) return false;

        var savePath = GetAutoGenSavePath(_settings, modSetting.DisplayName, npcFormKey);
        if (!File.Exists(savePath)) return false;

        path = savePath;
        return true;
    }

    /// <param name="forceRegenerate">Bypasses the staleness gate so an existing
    /// PNG is re-rendered even when it looks current, and re-indexes the source
    /// mod's BSAs first. Set by an explicit user "render this now" action (the
    /// AG source-override button): the staleness checker compares stamped
    /// render SETTINGS, so it cannot see the input that actually changed when
    /// the user fixes a mod's asset scope mid-session — a newly-added
    /// CorrespondingFolderPath. Without the force, such a click reuses (or
    /// faithfully re-renders) the same asset-less PNG.</param>
    /// <param name="bypassSourceGate">Renders even with
    /// <see cref="Settings.UsePortraitCreatorFallback"/> off. Set ONLY by an explicit
    /// per-tile user request (the NPCs-menu "Generate Mugshot" context-menu item),
    /// which exists precisely so a user who keeps automatic generation off can still
    /// render one NPC on demand. Every automatic path leaves it false.</param>
    /// <param name="logThisRender">Capture diagnostics for this request even when global render logging is off.</param>
    public async Task<GenerationResult> RunSelectedRendererAsync(
        FormKey npcFormKey,
        VM_ModSetting modSetting,
        CancellationToken token,
        bool assetValidatedOnly = false,
        FormKey? targetNpcFormKey = null,
        bool forceRegenerate = false,
        bool bypassSourceGate = false,
        bool logThisRender = false)
    {
        // Convention guard. Every call site must wrap this in Task.Run — see
        // VM_NpcSelectionBar.TriggerAsyncMugshotGeneration, whose comment
        // documents the pattern. The method has a long SYNCHRONOUS prefix
        // (staleness check + renderer setup, ~500ms per tile) that runs on the
        // caller's thread before the first real yield, and under forceRegenerate
        // it reaches NpcChooserBsaProviderAdapter.RefreshArchivesForMod, which
        // blocks on an async method. The blocking side no longer deadlocks
        // (BsaHandler's awaits are ConfigureAwait(false) now), so a dispatcher
        // caller costs a multi-second freeze rather than a hang — still wrong,
        // and previously it WAS a hang. Debug-only: null Application (tests,
        // headless harness runners) and background threads both pass.
        Debug.Assert(System.Windows.Application.Current?.Dispatcher.CheckAccess() != true,
            "RunSelectedRendererAsync must not be called on the WPF dispatcher — wrap the call in Task.Run.");

        if (!_settings.UsePortraitCreatorFallback && !bypassSourceGate) return GenerationResult.None;

        try
        {
            var savePath = GetAutoGenSavePath(_settings, modSetting.DisplayName, npcFormKey);

            if (_settings.SelectedRenderer == MugshotRenderer.Internal)
            {
                var sourceMod = _settings.ModSettings.FirstOrDefault(
                    m => m.DisplayName == modSetting.DisplayName);

                // A forced render exists because the mod's ASSET SCOPE changed
                // mid-session. The loose-file side of that scope is rebuilt from
                // sourceMod on every render (BuildResolutionScopes), but the BSA
                // side was indexed once at startup and latched — so re-index this
                // mod's archives before rendering, or a folder added this session
                // would still contribute nothing from its BSAs.
                if (forceRegenerate)
                {
                    _bsaAdapter.RefreshArchivesForMod(sourceMod);
                }

                if (!forceRegenerate && !_stalenessChecker.NeedsRegeneration(savePath, npcFormKey,
                        effectiveOutfitIdentityProvider: MakeOutfitIdentityProvider(npcFormKey, targetNpcFormKey, modSetting.DisplayName)))
                {
                    // Surface the previously-stamped missing-asset arrays so the
                    // tile's overlay survives revisits. Post-2.1.7 the autogen
                    // folder is no longer in MugShotFolderPaths, so ImagePath is
                    // empty on a fresh VM and LoadInitialImageAsync's metadata
                    // read doesn't fire for autogen-only tiles. The caller
                    // applies these arrays on ProducedFile, matching pre-2.1.7
                    // behavior where the overlay state was loaded up front.
                    var json = MugshotPngMetadata.TryRead(savePath);
                    List<string> existingMeshes = new();
                    List<string> existingTextures = new();
                    List<string> existingPhysicsNotices = new();
                    List<string> existingOutfitAssets = new();
                    List<string> existingDataFolderAssets = new();
                    string? existingFaceGenMismatch = null;
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        InternalMugshotMetadata.TryReadMissingAssets(
                            json, out existingMeshes, out existingTextures);
                        existingFaceGenMismatch = InternalMugshotMetadata.TryReadFaceGenMismatch(json);
                        existingPhysicsNotices = InternalMugshotMetadata.TryReadPhysicsConfigNotices(json);
                        existingOutfitAssets = InternalMugshotMetadata.TryReadMissingOutfitAssets(json);
                        existingDataFolderAssets = InternalMugshotMetadata.TryReadDataFolderAssets(json);
                    }
                    return new GenerationResult(
                        Generated: false, AlreadyCurrent: true, OutputPath: savePath,
                        Source: GenerationSource.InternalRenderer,
                        MissingMeshes: existingMeshes,
                        MissingTextures: existingTextures,
                        FaceFinderExternalUrl: null,
                        InMemoryImageBytes: null)
                    { FaceGenMismatch = existingFaceGenMismatch, PhysicsConfigNotices = existingPhysicsNotices, MissingOutfitAssets = existingOutfitAssets, DataFolderAssets = existingDataFolderAssets };
                }

                var missingMeshes = new List<string>();
                var missingTextures = new List<string>();
                var faceGenMismatch = new List<string>();
                var physicsNotices = new List<string>();
                var missingOutfitAssets = new List<string>();
                var dataFolderAssets = new List<string>();
                bool generated = await _internalGenerator.GenerateAsync(
                    npcFormKey, sourceMod, savePath, token, missingMeshes, missingTextures,
                    assetValidatedOnly, faceGenMismatch, targetNpcFormKey, physicsNotices,
                    missingOutfitAssets, dataFolderAssets, logThisRender);
                return new GenerationResult(
                    Generated: generated,
                    AlreadyCurrent: false,
                    OutputPath: generated ? savePath : null,
                    Source: generated ? GenerationSource.InternalRenderer : GenerationSource.None,
                    MissingMeshes: missingMeshes,
                    MissingTextures: missingTextures,
                    FaceFinderExternalUrl: null,
                    InMemoryImageBytes: null)
                { FaceGenMismatch = faceGenMismatch.Count > 0 ? faceGenMismatch[0] : null, PhysicsConfigNotices = physicsNotices, MissingOutfitAssets = missingOutfitAssets, DataFolderAssets = dataFolderAssets };
            }
            else
            {
                using var capture = _renderLogs.Start(npcFormKey, modSetting.DisplayName, RenderLogKind.LegacyMugshot, logThisRender);
                // FindNpcNifPath also handles the folderless Base Game and Creation Club entries.
                string nifPath = await _portraitCreator.FindNpcNifPath(npcFormKey, modSetting);
                if (string.IsNullOrWhiteSpace(nifPath))
                {
                    capture?.Append($"Could not locate the FaceGen NIF for {npcFormKey}.");
                    return GenerationResult.None;
                }

                bool autoGenerated = modSetting.DisplayName == VM_Mods.BaseGameModSettingName ||
                                     modSetting.DisplayName == VM_Mods.CreationClubModsettingName;
                if (!forceRegenerate && !_stalenessChecker.NeedsRegeneration(
                        savePath, npcFormKey, nifPath,
                        modSetting.CorrespondingFolderPaths, autoGenerated))
                {
                    return new GenerationResult(
                        Generated: false, AlreadyCurrent: true, OutputPath: savePath,
                        Source: GenerationSource.LegacyRenderer,
                        MissingMeshes: Array.Empty<string>(),
                        MissingTextures: Array.Empty<string>(),
                        FaceFinderExternalUrl: null,
                        InMemoryImageBytes: null);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
                bool generated = await _portraitCreator.GeneratePortraitAsync(
                    nifPath, modSetting.CorrespondingFolderPaths, savePath, token,
                    writeLog: capture == null ? null : capture.Append);
                return new GenerationResult(
                    Generated: generated,
                    AlreadyCurrent: false,
                    OutputPath: generated ? savePath : null,
                    Source: generated ? GenerationSource.LegacyRenderer : GenerationSource.None,
                    MissingMeshes: Array.Empty<string>(),
                    MissingTextures: Array.Empty<string>(),
                    FaceFinderExternalUrl: null,
                    InMemoryImageBytes: null);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"BatchMugshotGenerator renderer failed for {npcFormKey} ({modSetting.DisplayName}): {ex.Message}");
            _eventLogger.Log($"BATCH_GEN renderer error for {npcFormKey}: {ex.Message}", "BATCH_GEN_ERROR");
            return GenerationResult.None;
        }
    }
}
