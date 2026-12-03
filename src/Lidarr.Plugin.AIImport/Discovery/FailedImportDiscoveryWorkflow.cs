using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Lidarr.Plugin.AIImport.Approval;
using Lidarr.Plugin.AIImport.Configuration;
using Lidarr.Plugin.AIImport.Diagnostics;
using Lidarr.Plugin.AIImport.Lidarr;
using Lidarr.Plugin.AIImport.Llm;
using Lidarr.Plugin.AIImport.Matching;
using Lidarr.Plugin.AIImport.MusicBrainz;
using Lidarr.Plugin.AIImport.Workflows;

namespace Lidarr.Plugin.AIImport.Discovery;

public sealed class FailedImportDiscoveryWorkflow : IAiImportDiscoverWorkflow
{
    private enum YoloMutationOutcome { None, Mutated, Halted }
    public const string CompatibleLidarrVersion = "3.1.2.4913";
    public const int MaxUntrackedFoldersPerScan = 25;
    private static readonly SemaphoreSlim DiscoveryGate = new(1, 1);

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".aif", ".aiff", ".ape", ".wv", ".alac"
    };

    private readonly IInProcessLidarrGateway _gateway;
    private readonly DeterministicMatcher _matcher;
    private readonly ILlmMatchService? _llm;
    private readonly StandaloneAnalysisStore? _analysisStore;
    private readonly IYoloLibraryAdder? _yolo;
    private readonly IMusicBrainzResolutionService? _musicBrainz;
    private readonly IYoloImportCoordinator? _yoloCoordinator;

    public FailedImportDiscoveryWorkflow(
        IInProcessLidarrGateway gateway,
        DeterministicMatcher matcher,
        ILlmMatchService? llm)
    {
        _gateway = gateway;
        _matcher = matcher;
        _llm = llm;
    }

    public FailedImportDiscoveryWorkflow(
        IInProcessLidarrGateway gateway,
        DeterministicMatcher matcher,
        ILlmMatchService? llm,
        StandaloneAnalysisStore analysisStore)
        : this(gateway, matcher, llm)
    {
        _analysisStore = analysisStore;
    }

    public FailedImportDiscoveryWorkflow(
        IInProcessLidarrGateway gateway,
        DeterministicMatcher matcher,
        ILlmMatchService? llm,
        StandaloneAnalysisStore analysisStore,
        IYoloLibraryAdder yoloLibraryAdder)
        : this(gateway, matcher, llm, analysisStore)
    {
        _yolo = yoloLibraryAdder;
    }

    public FailedImportDiscoveryWorkflow(
        IInProcessLidarrGateway gateway,
        DeterministicMatcher matcher,
        ILlmMatchService? llm,
        StandaloneAnalysisStore analysisStore,
        IYoloLibraryAdder yoloLibraryAdder,
        IMusicBrainzResolutionService musicBrainz)
        : this(gateway, matcher, llm, analysisStore, yoloLibraryAdder)
    {
        _musicBrainz = musicBrainz;
    }

    public FailedImportDiscoveryWorkflow(
        IInProcessLidarrGateway gateway,
        DeterministicMatcher matcher,
        ILlmMatchService? llm,
        StandaloneAnalysisStore analysisStore,
        IYoloLibraryAdder yoloLibraryAdder,
        IMusicBrainzResolutionService musicBrainz,
        IYoloImportCoordinator yoloCoordinator)
        : this(gateway, matcher, llm, analysisStore, yoloLibraryAdder, musicBrainz)
    {
        _yoloCoordinator = yoloCoordinator;
    }

    public AiImportDiscoverResult Discover(
        AiImportSettings settings,
        Action<AiImportJobProgress>? progress = null,
        Func<bool>? stopRequested = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfStopRequested(stopRequested);
        Report(progress, "starting", "Reading Lidarr import state", 5);
        DiscoveryGate.Wait();
        try
        {
            var allDiagnostics = new List<AiImportDiscoveryDiagnostic>();
            var mutations = 0;
            var completedAlbums = 0;
            var rejectedSources = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                ThrowIfStopRequested(stopRequested);
                var pass = DiscoverCore(settings, mutations < 25, progress, completedAlbums, stopRequested, rejectedSources);
                allDiagnostics.AddRange(pass.Result.Diagnostics);
                if (!pass.Mutated)
                    return pass.Result with { Diagnostics = allDiagnostics.ToArray(), YoloContinuation = false };
                mutations++;
                if (pass.CompletedAlbum) completedAlbums++;
                if (mutations != 25) continue;

                // Never expose the snapshot that preceded the final allowed mutation.
                var fresh = DiscoverCore(settings, false, progress, completedAlbums, stopRequested, rejectedSources).Result;
                allDiagnostics.AddRange(fresh.Diagnostics);
                allDiagnostics.Add(new AiImportDiscoveryDiagnostic(
                    "yolo-batch", 0, 0,
                    "YOLO stopped after 25 successful mutations. A later discovery may continue from this fresh state."));
                return fresh with { Diagnostics = allDiagnostics.ToArray(), YoloContinuation = true };
            }
        }
        finally
        {
            DiscoveryGate.Release();
        }
    }

    private (AiImportDiscoverResult Result, bool Mutated, bool CompletedAlbum) DiscoverCore(
        AiImportSettings settings,
        bool allowMutation,
        Action<AiImportJobProgress>? progress,
        int completedAlbums,
        Func<bool>? stopRequested,
        HashSet<string> rejectedSources)
    {
        AiImportWorkflowDiagnostics.Info("discover", "started", detail: $"yolo={settings.YoloMode}");
        if (!string.Equals(_gateway.Version, CompatibleLidarrVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Lidarr {CompatibleLidarrVersion} is required; running version is {_gateway.Version}.");
        }

        Report(progress, "fresh-snapshot", "Scanning Lidarr's blocked and failed import queue", 10,
            completedAlbums: completedAlbums);
        rejectedSources.UnionWith(_gateway.GetRejectedImportSources());
        var failed = _gateway.GetTrackedDownloads()
            .Where(x => !rejectedSources.Contains("queue:" + x.DownloadId))
            .Where(x => x.State is TrackedImportState.ImportBlocked or TrackedImportState.ImportFailed ||
                        settings.YoloMode && x.State == TrackedImportState.Imported)
            .GroupBy(x => x.DownloadId, StringComparer.Ordinal)
            .Select(x => x.OrderBy(item => item.Id).First())
            .OrderBy(x => x.Id)
            .ThenBy(x => x.DownloadId, StringComparer.Ordinal)
            .ToArray();

        var analyses = new List<AiImportAnalysisDto>();
        var diagnostics = new List<AiImportDiscoveryDiagnostic>();
        var automationHalted = false;
        for (var failedIndex = 0; failedIndex < failed.Length; failedIndex++)
        {
            ThrowIfStopRequested(stopRequested);
            var item = failed[failedIndex];
            var queuePercent = 12 + (failed.Length == 0 ? 0 : (failedIndex * 18 / failed.Length));
            Report(progress, "scanning-queue", $"Inspecting {item.Title}", queuePercent,
                item.Title, 5, completedAlbums: completedAlbums);
            AiImportAnalysisDto? candidate = null;
            try
            {
                var scan = _gateway.GetManualImportScan(item.DownloadId);
                Report(progress, "matching", $"Matching {item.Title} to Lidarr tracks", Math.Max(queuePercent, 30),
                    item.Title, 20, 0, scan.Files.Count, completedAlbums);
                var analysis = AnalyzeScan(
                    scan, item.DownloadId, null, AiImportSourceKinds.Queue, item.Title, item.AlbumId, settings,
                    out var diagnostic, progress, Math.Max(queuePercent, 30), completedAlbums);
                if (diagnostic is not null) diagnostics.Add(diagnostic);
                if (analysis is not null)
                {
                    analyses.Add(analysis);
                    candidate = analysis;
                    ReportPreview(progress, analyses, diagnostics, settings.YoloMode,
                        Math.Max(queuePercent, 30), item.Title, completedAlbums);
                }
                else if (scan.FullyVerifiedForCleanup)
                {
                    if (settings.YoloMode && allowMutation && !automationHalted)
                    {
                        ThrowIfStopRequested(stopRequested);
                        if (diagnostic is not null) diagnostics.Remove(diagnostic);
                        try
                        {
                            using var admission = AiImportMutationAdmission.Admit(stopRequested);
                            _gateway.RemoveVerifiedImportFromActivity(item.DownloadId);
                            diagnostics.Add(new AiImportDiscoveryDiagnostic(
                                item.DownloadId, scan.AlreadyImportedCount, 0,
                                "Removed the fully verified import from Lidarr Activity and its download client without deleting source data; rediscovering from a fresh snapshot."));
                            _analysisStore?.Replace([]);
                            return (new AiImportDiscoverResult([], diagnostics.ToArray(), true), true, false);
                        }
                        catch (AiImportStopRequestedException)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            diagnostics.Add(new AiImportDiscoveryDiagnostic(
                                item.DownloadId, scan.AlreadyImportedCount, 0,
                                $"The import is verified, but its stale Lidarr activity entry could not be removed: {exception.Message} Automatic processing stopped."));
                            automationHalted = true;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A download may disappear between the tracked-download snapshot and its manual-import scan.
                // Skip only that stale item; never let it hide other independently reviewable candidates.
            }
            if (candidate is not null && TryProcess(candidate) is { } outcome) return outcome;
        }

        foreach (var candidate in ScanUntrackedFolders(settings, diagnostics, progress, completedAlbums, stopRequested))
        {
            if (candidate.FolderPath is { } folder && rejectedSources.Contains("folder:" + folder)) continue;
            analyses.Add(candidate);
            ReportPreview(progress, analyses, diagnostics, settings.YoloMode, 50, candidate.Title, completedAlbums);
            if (TryProcess(candidate) is { } outcome) return outcome;
        }

        ThrowIfStopRequested(stopRequested);
        SaveAnalyses(analyses);
        Report(progress, "saving-results", "Saving AI Import results", 96, completedAlbums: completedAlbums);
        AiImportWorkflowDiagnostics.Info(
            "discover", "completed", detail: $"queue={failed.Length};analyses={analyses.Count};diagnostics={diagnostics.Count}");
        return (new AiImportDiscoverResult(analyses.ToArray(), diagnostics.ToArray(), settings.YoloMode), false, false);

        (AiImportDiscoverResult Result, bool Mutated, bool CompletedAlbum)? TryProcess(AiImportAnalysisDto candidate)
        {
            if (!settings.YoloMode || !allowMutation || automationHalted) return null;
            ThrowIfStopRequested(stopRequested);
            var sourceKey = candidate.FolderPath is { } folder ? "folder:" + folder : "queue:" + candidate.DownloadId;
            if (rejectedSources.Contains(sourceKey)) return null;
            var current = new List<AiImportAnalysisDto> { candidate };
            switch (ApplyYoloMode(current, settings, diagnostics, progress, completedAlbums, stopRequested))
            {
                case YoloMutationOutcome.Mutated:
                    _analysisStore?.Replace([]);
                    return (new AiImportDiscoverResult([], diagnostics.ToArray(), true), true, false);
                case YoloMutationOutcome.Halted:
                    automationHalted = true;
                    return null;
            }

            candidate = analyses[^1] = current[0];
            if (_analysisStore is null || _yoloCoordinator is null || candidate.Proposal.Status != ProposalStatus.Proposed)
                return null;

            SaveAnalyses(current);
            var result = _yoloCoordinator.ProcessNext(current, progress, completedAlbums, stopRequested);
            if (result is null) return null;
            diagnostics.Add(new AiImportDiscoveryDiagnostic(
                result.AnalysisId, 0, result.Status == "indeterminate" ? 1 : 0,
                $"YOLO import {result.Status}: {result.Message}"));
            if (result.Status == "complete")
            {
                _analysisStore.Replace([]);
                rejectedSources.Add(sourceKey);
                if (!string.IsNullOrWhiteSpace(candidate.DownloadId))
                {
                    try
                    {
                        using var admission = AiImportMutationAdmission.Admit(stopRequested);
                        _gateway.RemoveVerifiedImportFromActivity(candidate.DownloadId);
                        diagnostics.Add(new AiImportDiscoveryDiagnostic(
                            candidate.DownloadId, candidate.Files.Count, 0,
                            "Post-reconciliation cleanup removed the fully verified album from its download client and Lidarr Activity without deleting source data."));
                    }
                    catch (AiImportStopRequestedException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        diagnostics.Add(new AiImportDiscoveryDiagnostic(
                            candidate.DownloadId, candidate.Files.Count, 0,
                            $"The import was verified, but post-reconciliation Activity cleanup was rejected: {exception.Message}"));
                    }
                }
                return (new AiImportDiscoverResult([], diagnostics.ToArray(), true), true, true);
            }
            if (result.Status is "pending" or "indeterminate" or "reconciliation-failed")
            {
                rejectedSources.Add(sourceKey);
                diagnostics.Add(new AiImportDiscoveryDiagnostic(
                    candidate.DownloadId, 0, result.Status == "indeterminate" ? 1 : 0,
                    "The uncertain import was rejected from unattended batches; reconciliation may continue, but this source will not be resubmitted."));
                _analysisStore.Replace([]);
                return (new AiImportDiscoverResult([], diagnostics.ToArray(), true), true, false);
            }

            if (result.Status == "approval-failed") rejectedSources.Add(sourceKey);
            else automationHalted = true;
            return null;
        }
    }

    private void SaveAnalyses(IEnumerable<AiImportAnalysisDto> analyses) =>
        _analysisStore?.Replace(analyses.Select(x => new StoredStandaloneAnalysis(x.AnalysisId, x.DownloadId, x.Proposal)
        {
            FolderPath = x.FolderPath,
            AutomatedOverride = x.AutomatedOverride
        }).ToArray());

    private IEnumerable<AiImportAnalysisDto> ScanUntrackedFolders(
        AiImportSettings settings,
        List<AiImportDiscoveryDiagnostic> diagnostics,
        Action<AiImportJobProgress>? progress,
        int completedAlbums,
        Func<bool>? stopRequested)
    {
        var roots = AiImportSettingsValidator.SplitScanRoots(settings.ScanRoots);
        foreach (var root in roots)
        {
            ThrowIfStopRequested(stopRequested);
            if (!Path.IsPathFullyQualified(root))
            {
                diagnostics.Add(new AiImportDiscoveryDiagnostic(root, 0, 0, "Skipped: untracked scan folder must be an absolute path."));
                continue;
            }
            if (!Directory.Exists(root))
            {
                diagnostics.Add(new AiImportDiscoveryDiagnostic(root, 0, 0, "Skipped: untracked scan folder does not exist."));
                continue;
            }

            var candidates = EnumerateCandidateAlbumFolders(root)
                .ToArray();
            var capped = candidates
                .OrderByDescending(x => SafeLastWriteTimeUtc(x))
                .Take(MaxUntrackedFoldersPerScan)
                .ToArray();
            if (capped.Length < candidates.Length)
            {
                diagnostics.Add(new AiImportDiscoveryDiagnostic(root, 0, 0,
                    $"Scanned the {MaxUntrackedFoldersPerScan} newest album folders; {candidates.Length - capped.Length} older folders were skipped. Move finished albums out of the scan folder to import them."));
            }

            for (var folderIndex = 0; folderIndex < capped.Length; folderIndex++)
            {
                ThrowIfStopRequested(stopRequested);
                var folder = capped[folderIndex];
                var title = Path.GetFileName(folder.TrimEnd('/', '\\'));
                var folderPercent = 34 + (capped.Length == 0 ? 0 : folderIndex * 16 / capped.Length);
                Report(progress, "scanning-folders", $"Scanning {title}", folderPercent,
                    title, 5, completedAlbums: completedAlbums);
                AiImportAnalysisDto? analysis = null;
                try
                {
                    var scan = _gateway.GetUntrackedManualImportScan(folder);
                    Report(progress, "matching", $"Matching {title} to Lidarr tracks", Math.Max(folderPercent, 50),
                        title, 20, 0, scan.Files.Count, completedAlbums);
                    analysis = AnalyzeScan(
                        scan, string.Empty, folder, AiImportSourceKinds.Folder,
                        title, null, settings, out var diagnostic, progress, Math.Max(folderPercent, 50), completedAlbums);
                    if (diagnostic is not null) diagnostics.Add(diagnostic);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
                {
                    diagnostics.Add(new AiImportDiscoveryDiagnostic(folder, 0, 0,
                        $"Skipped {Path.GetFileName(folder)}: {exception.Message}"));
                }
                if (analysis is not null) yield return analysis;
            }
        }
    }

    internal static IEnumerable<string> EnumerateCandidateAlbumFolders(string root)
    {
        var folders = new List<string>();
        foreach (var sub in SafeEnumerateDirectories(root))
        {
            folders.Add(sub);
            foreach (var nested in SafeEnumerateDirectories(sub))
            {
                folders.Add(nested);
            }
        }
        return folders
            .Where(ContainsTopLevelAudioFile)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal);
    }

    private static bool ContainsTopLevelAudioFile(string folder)
    {
        if (!Directory.Exists(folder)) return false;
        var files = SafeEnumerateFiles(folder);
        var inspected = 0;
        foreach (var file in files)
        {
            if (Path.GetExtension(file).Length > 0 && AudioExtensions.Contains(Path.GetExtension(file)))
                return true;
            if (++inspected >= 500) break;
        }
        return false;
    }

    private static DateTime SafeLastWriteTimeUtc(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path)
    {
        try
        {
            return Directory.EnumerateFiles(path);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private AiImportAnalysisDto? AnalyzeScan(
        ManualImportScanResult scan,
        string downloadId,
        string? folderPath,
        string sourceKind,
        string title,
        int? queueAlbumId,
        AiImportSettings settings,
        out AiImportDiscoveryDiagnostic? diagnostic,
        Action<AiImportJobProgress>? progress,
        int overallPercent,
        int completedAlbums)
    {
        var files = scan.Files;
        var sourceId = string.IsNullOrWhiteSpace(downloadId) ? folderPath ?? string.Empty : downloadId;
        diagnostic = scan.AlreadyImportedCount == 0 && scan.IndeterminateCount == 0 && scan.RolledBackCount == 0
            ? null
            : new AiImportDiscoveryDiagnostic(
                sourceId,
                scan.AlreadyImportedCount,
                scan.IndeterminateCount,
                scan.RolledBackCount > 0
                    ? "Files from a rolled-back import were excluded; Lidarr activity cleanup is not allowed for this mixed source."
                    : scan.IndeterminateCount == 0
                    ? "Files already imported as verified hardlinks were excluded."
                    : "Files with contradictory import evidence were excluded and require Lidarr reconciliation.");
        if (files.Count == 0) return null;
        var albumIds = GetCandidateAlbumIds(files, queueAlbumId);
        var candidates = albumIds.SelectMany(_gateway.GetReleaseCandidates)
            .GroupBy(x => x.Id)
            .Select(x => x.First())
            .OrderBy(x => x.Id)
            .ToArray();

        var deterministic = _matcher.Match(files, candidates);
        var proposal = ToProposal(deterministic, candidates);
        var usedLlm = false;
        if (ShouldUseLlm(deterministic, settings, files.Count) && _llm is not null)
        {
            usedLlm = true;
            Report(progress, "asking-ai", $"AI is ranking verified releases for {title}",
                Math.Max(overallPercent, 55), title, 35, 0, files.Count, completedAlbums);
            try
            {
                proposal = _llm.Match(settings, files, candidates, deterministic.RankedReleaseIds);
            }
            catch (Exception exception) when (exception is ProposalValidationException or HttpRequestException or LlmProtocolException or TaskCanceledException)
            {
                proposal = ManualReview($"Local-model ranking failed safely: {exception.Message}");
            }
        }

        try
        {
            proposal = StrictProposalValidator.Validate(proposal, files, candidates);
        }
        catch (ProposalValidationException exception)
        {
            proposal = ManualReview($"Proposal failed strict validation: {exception.Message}");
        }

        var proposalBeforeYolo = proposal;
        proposal = PromoteYoloProposal(proposal, deterministic, files, candidates, settings);
        // Every unattended YOLO proposal is machine-authorized, including mappings that were
        // already deterministic before YOLO promotion. Carry explicit provenance so only the
        // audited automatic-identification rejections may be bypassed during authoritative review.
        var automatedOverride = settings.YoloMode && proposal.Status == ProposalStatus.Proposed;

        var safeFiles = files.Select(x => new SourceFileDto(
            x.Id, x.Name, x.Artist, x.Album, x.Title, x.DiscNumber, x.TrackNumbers.ToArray(), x.DurationMs)).ToArray();
        var safeCandidates = candidates.Select(x => new ReleaseCandidateDto(
            x.AlbumId, x.Id, x.ArtistId, x.Artist, x.Title, x.ForeignReleaseId,
            x.Tracks.Select(track => new ReleaseTrackDto(
                track.Id, track.Title, track.DiscNumber, track.TrackNumber, track.DurationMs, track.HasFile)).ToArray())).ToArray();
        var taggedAddition = GetLibraryAddition(files);
        var libraryAddition = taggedAddition is not null && !candidates.Any(x =>
            string.Equals(x.ForeignReleaseId, taggedAddition.ReleaseMusicBrainzId, StringComparison.OrdinalIgnoreCase))
            ? taggedAddition
            : null;
        if (settings.YoloMode && proposal.Status == ProposalStatus.ManualReview &&
            libraryAddition is null && _musicBrainz is not null)
        {
            try
            {
                var attempt = _musicBrainz.Resolve(settings, files);
                if (attempt.Result is not null)
                {
                    var resolved = attempt.Result;
                    libraryAddition = resolved.Addition;
                    proposal = proposal with
                    {
                        Explanation = $"{proposal.Explanation} MusicBrainz YOLO resolution selected {resolved.Addition.ReleaseMusicBrainzId} " +
                                      $"at {resolved.Confidence.ToString("P0", CultureInfo.InvariantCulture)} confidence from {resolved.CandidateCount} verified candidates."
                    };
                }
                else
                {
                    proposal = proposal with
                    {
                        Explanation = $"{proposal.Explanation} MusicBrainz YOLO resolution did not select a release: {attempt.Explanation}."
                    };
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
                                               InvalidDataException or LlmProtocolException)
            {
                proposal = proposal with
                {
                    Explanation = $"{proposal.Explanation} MusicBrainz resolution failed safely: {exception.Message}"
                };
            }
        }
        var analysisId = ComputeAnalysisId(sourceId, sourceKind, queueAlbumId, files, candidates, proposal);
        Report(progress, "validated", $"Validated mapping for {title}",
            Math.Max(overallPercent, 58), title, 55, 0, files.Count, completedAlbums);
        AiImportWorkflowDiagnostics.Info(
            "discover", "analysis-created", analysisId,
            $"source={sourceKind};files={files.Count};candidates={candidates.Length};status={proposal.Status};llm={usedLlm}");
        return new AiImportAnalysisDto(
            analysisId,
            downloadId,
            title,
            proposal,
            safeFiles,
            safeCandidates,
            usedLlm,
            libraryAddition,
            sourceKind,
            folderPath,
            automatedOverride);
    }

    private static void ThrowIfStopRequested(Func<bool>? stopRequested)
    {
        if (stopRequested?.Invoke() == true) throw new AiImportStopRequestedException();
    }

    private static void Report(
        Action<AiImportJobProgress>? progress,
        string stage,
        string message,
        int overallPercent,
        string? album = null,
        int? albumPercent = null,
        int completedFiles = 0,
        int totalFiles = 0,
        int completedAlbums = 0,
        AiImportDiscoverResult? preview = null) =>
        progress?.Invoke(new AiImportJobProgress(
            stage, message, overallPercent, album, albumPercent,
            completedFiles, totalFiles, completedAlbums, Preview: preview));

    private static void ReportPreview(
        Action<AiImportJobProgress>? progress,
        IReadOnlyList<AiImportAnalysisDto> analyses,
        IReadOnlyList<AiImportDiscoveryDiagnostic> diagnostics,
        bool yoloMode,
        int overallPercent,
        string album,
        int completedAlbums) =>
        Report(progress, "collecting-review", "Publishing safe read-only review results", overallPercent,
            album, 60, totalFiles: analyses.LastOrDefault()?.Files.Count ?? 0,
            completedAlbums: completedAlbums,
            preview: new AiImportDiscoverResult(analyses.ToArray(), diagnostics.ToArray(), yoloMode));

    internal static LibraryAdditionDto? GetLibraryAddition(IReadOnlyList<SourceFileCandidate> files)
    {
        if (files.Count == 0) return null;
        var artistIds = files.Select(x => x.ArtistMusicBrainzId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var albumIds = files.Select(x => x.AlbumMusicBrainzId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var releaseIds = files.Select(x => x.ReleaseMusicBrainzId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (artistIds.Length != 1 || albumIds.Length != 1 || releaseIds.Length != 1 ||
            !Guid.TryParse(artistIds[0], out var artistId) || !Guid.TryParse(albumIds[0], out var albumId) ||
            !Guid.TryParse(releaseIds[0], out var releaseId) || artistId == Guid.Empty || albumId == Guid.Empty ||
            releaseId == Guid.Empty) return null;
        if (files.Any(x => string.IsNullOrWhiteSpace(x.Artist) || string.IsNullOrWhiteSpace(x.Album))) return null;
        var artists = files.Select(x => x.Artist.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var albums = files.Select(x => x.Album.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (artists.Length != 1 || albums.Length != 1) return null;
        return new LibraryAdditionDto(artistId.ToString(), albumId.ToString(), releaseId.ToString(), artists[0], albums[0]);
    }

    internal static int[] GetCandidateAlbumIds(
        IReadOnlyList<SourceFileCandidate> files,
        int? queueAlbumId) =>
        files.Select(x => x.AlbumId)
            .Append(queueAlbumId)
            .Where(x => x is > 0)
            .Select(x => x!.Value)
            .Distinct()
            .OrderBy(x => x)
            .ToArray();

    private static MatchProposal ToProposal(DeterministicResult result, IReadOnlyList<ReleaseCandidate> candidates)
    {
        if (result.Status == DeterministicStatus.Proposed && result.ReleaseId.HasValue)
        {
            var release = candidates.Single(x => x.Id == result.ReleaseId.Value);
            if (release.ArtistId.HasValue)
            {
                return new MatchProposal(
                    1, ProposalStatus.Proposed, release.ArtistId, release.AlbumId, release.Id,
                    result.Confidence, result.Explanation, result.Tracks);
            }
        }

        return ManualReview(result.Explanation, result.Confidence);
    }

    internal static bool ShouldUseLlm(DeterministicResult result, AiImportSettings settings, int sourceFileCount)
    {
        if (result.Status == DeterministicStatus.NeedsLlm) return true;
        return settings.YoloMode &&
               result.Status == DeterministicStatus.ManualReview &&
               result.BestReleaseId is > 0 &&
               result.RankedReleaseIds.Contains(result.BestReleaseId.Value) &&
               result.BestMappings is { } mappings &&
               mappings.Count == sourceFileCount;
    }

    private static MatchProposal ManualReview(string explanation, decimal confidence = 0m) =>
        new(1, ProposalStatus.ManualReview, null, null, null, confidence, explanation, Array.Empty<TrackProposal>());

    private static MatchProposal PromoteYoloProposal(
        MatchProposal proposal,
        DeterministicResult deterministic,
        IReadOnlyList<SourceFileCandidate> files,
        IReadOnlyList<ReleaseCandidate> candidates,
        AiImportSettings settings)
    {
        if (!settings.YoloMode || proposal.Status != ProposalStatus.ManualReview ||
            deterministic.BestReleaseId is not > 0 ||
            deterministic.BestMappings is not { Count: > 0 } ||
            deterministic.BestMappings.Count != files.Count)
        {
            return proposal;
        }

        var bestRelease = candidates.FirstOrDefault(x => x.Id == deterministic.BestReleaseId.Value);
        if (bestRelease is null || bestRelease.ArtistId is not > 0)
        {
            return proposal;
        }

        var promoted = new MatchProposal(
            1,
            ProposalStatus.Proposed,
            bestRelease.ArtistId,
            bestRelease.AlbumId,
            bestRelease.Id,
            deterministic.Confidence,
            $"Best release mapping found (confidence {deterministic.Confidence.ToString("P0", CultureInfo.InvariantCulture)}). AI Import must revalidate it before submitting an import. No manual approval is needed.",
            deterministic.BestMappings);
        try
        {
            return StrictProposalValidator.Validate(promoted, files, candidates);
        }
        catch (ProposalValidationException)
        {
            // YOLO never weakens validation; an unsafe mapping stays in manual review.
            return proposal;
        }
    }

    private YoloMutationOutcome ApplyYoloMode(
        List<AiImportAnalysisDto> analyses,
        AiImportSettings settings,
        List<AiImportDiscoveryDiagnostic> diagnostics,
        Action<AiImportJobProgress>? progress,
        int completedAlbums,
        Func<bool>? stopRequested)
    {
        if (_yolo is null) return YoloMutationOutcome.None;

        for (var index = 0; index < analyses.Count; index++)
        {
            var analysis = analyses[index];
            var addition = analysis.LibraryAddition;
            if (addition is null) continue;
            var sourceId = string.IsNullOrWhiteSpace(analysis.DownloadId) ? analysis.FolderPath ?? string.Empty : analysis.DownloadId;
            try
            {
                using var admission = AiImportMutationAdmission.Admit(stopRequested);
                var created = _yolo.TryAddTaggedAlbum(addition, settings);
                if (created.State != "complete")
                {
                    diagnostics.Add(new AiImportDiscoveryDiagnostic(
                        sourceId, 0, 0,
                        $"YOLO mode: {created.Outcome ?? "automatic library addition did not complete"}. Automatic processing stopped."));
                    return YoloMutationOutcome.Halted;
                }
                if (!created.Mutated)
                {
                    var scan = string.Equals(analysis.SourceKind, AiImportSourceKinds.Folder, StringComparison.Ordinal)
                        ? _gateway.GetUntrackedManualImportScan(analysis.FolderPath
                            ?? throw new InvalidDataException("The verified folder analysis no longer has a source path."))
                        : _gateway.GetManualImportScan(analysis.DownloadId);
                    var refreshed = AnalyzeScan(
                        scan,
                        analysis.DownloadId,
                        analysis.FolderPath,
                        analysis.SourceKind,
                        analysis.Title,
                        created.AlbumId,
                        settings,
                        out var refreshDiagnostic,
                        progress,
                        62,
                        completedAlbums);
                    if (refreshDiagnostic is not null) diagnostics.Add(refreshDiagnostic);
                    if (refreshed is null || refreshed.Proposal.Status != ProposalStatus.Proposed ||
                        refreshed.Proposal.AlbumId != created.AlbumId ||
                        refreshed.Proposal.ReleaseId != created.ReleaseId ||
                        refreshed.LibraryAddition is not null)
                    {
                        diagnostics.Add(new AiImportDiscoveryDiagnostic(sourceId, 0, 0,
                            $"YOLO mode: {created.Outcome ?? "the exact library entities were already verified"}, but the remaining files could not be mapped to that verified release. Automatic processing stopped."));
                        return YoloMutationOutcome.Halted;
                    }
                    analyses[index] = refreshed;
                    diagnostics.Add(new AiImportDiscoveryDiagnostic(sourceId, 0, 0,
                        $"YOLO mode: {created.Outcome ?? "the exact library entities were already verified; no library change was needed"}. Mapped the remaining files to the verified release and continuing to import without a library rescan."));
                    return YoloMutationOutcome.None;
                }
                diagnostics.Add(new AiImportDiscoveryDiagnostic(sourceId, 0, 0,
                    "YOLO mode: verified library addition completed; discarding the full snapshot and rediscovering."));
                return YoloMutationOutcome.Mutated;
            }
            catch (AiImportStopRequestedException)
            {
                throw;
            }
            catch (Exception exception)
            {
                diagnostics.Add(new AiImportDiscoveryDiagnostic(
                    sourceId, 0, 0,
                    $"YOLO mode: automatic library addition failed ({exception.Message}). Automatic processing stopped."));
                return YoloMutationOutcome.Halted;
            }
        }
        return YoloMutationOutcome.None;
    }

    public static string ComputeAnalysisId(
        string sourceId,
        string sourceKind,
        int? queueAlbumId,
        IReadOnlyList<SourceFileCandidate> files,
        IReadOnlyList<ReleaseCandidate> candidates,
        MatchProposal proposal)
    {
        var snapshot = new
        {
            version = 4,
            sourceId,
            sourceKind,
            queueAlbumId,
            files = files.OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => new
            {
                x.Id, x.Artist, x.Album, x.Title, x.DiscNumber, x.TrackNumbers, x.DurationMs,
                x.TrackMusicBrainzId, x.ArtistMusicBrainzId, x.AlbumMusicBrainzId,
                x.ReleaseMusicBrainzId, x.RecordingMusicBrainzId,
                x.ArtistId, x.AlbumId, x.SuggestedReleaseId, x.SuggestedTrackIds, x.SourcePath,
                rejections = x.Rejections.OrderBy(value => value, StringComparer.Ordinal)
            }),
            candidates = candidates.OrderBy(x => x.Id),
            proposal
        };
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }
}
