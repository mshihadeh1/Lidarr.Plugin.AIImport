using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lidarr.Plugin.AIImport.Discovery;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport.Manual;
using NzbDrone.Core.Music;
using Lidarr.Plugin.AIImport.Workflows;
using Lidarr.Plugin.AIImport.Filesystem;
using NzbDrone.Core.History;
using NzbDrone.Core.Download;
using Lidarr.Plugin.AIImport.Approval;

namespace Lidarr.Plugin.AIImport.Lidarr;

public interface IInProcessLidarrGateway
{
    string Version { get; }
    IReadOnlyList<QueueCandidate> GetTrackedDownloads();
    IReadOnlyList<SourceFileCandidate> GetManualImports(string downloadId);
    ManualImportScanResult GetManualImportScan(string downloadId) =>
        new(GetManualImports(downloadId), 0, 0);
    ManualImportScanResult GetUntrackedManualImportScan(string folderPath);
    IReadOnlyList<ReleaseCandidate> GetReleaseCandidates(int albumId);
    IReadOnlySet<string> GetRejectedImportSources() => new HashSet<string>(StringComparer.Ordinal);
    void RemoveVerifiedImportFromActivity(string downloadId) =>
        throw new NotSupportedException("Verified activity cleanup is unavailable from this gateway.");
}

public sealed class InProcessLidarrGateway : IInProcessLidarrGateway
{
    private readonly ITrackedDownloadService _trackedDownloads;
    private readonly IManualImportService _manualImports;
    private readonly IAlbumService _albums;
    private readonly IReleaseService _releases;
    private readonly ITrackService _tracks;
    private readonly IRuntimeInfo _runtimeInfo;
    private readonly IConfigFileProvider _config;
    private readonly ImportedSourceReconciler _importedSources;
    private readonly IProvideDownloadClient _downloadClients;
    private readonly ApprovalStore _approvals;

    public InProcessLidarrGateway(
        ITrackedDownloadService trackedDownloads,
        IManualImportService manualImports,
        IAlbumService albums,
        IReleaseService releases,
        ITrackService tracks,
        IRuntimeInfo runtimeInfo,
        IConfigFileProvider config,
        IAppFolderInfo appFolderInfo,
        IHistoryService history,
        IMediaFileService mediaFiles,
        IFileIdentityProvider identities,
        IProvideDownloadClient downloadClients,
        ApprovalStore approvals)
    {
        _trackedDownloads = trackedDownloads;
        _manualImports = manualImports;
        _albums = albums;
        _releases = releases;
        _tracks = tracks;
        _runtimeInfo = runtimeInfo;
        _config = config;
        _importedSources = new ImportedSourceReconciler(history, mediaFiles, tracks, identities);
        _downloadClients = downloadClients;
        _approvals = approvals;
        new StandaloneStatePaths(appFolderInfo).ConfigureAuthorizationEnvironment();
    }

    public string Version => typeof(ITrackedDownloadService).Assembly.GetName().Version?.ToString() ?? string.Empty;

    public IReadOnlyList<QueueCandidate> GetTrackedDownloads()
    {
        _ = _runtimeInfo.Mode;
        _ = _config.Branch;
        return LidarrDatabaseBusyRetry.Execute(() => _trackedDownloads.GetTrackedDownloads().ToArray())
            .Where(x => x.DownloadItem is not null)
            .Where(x =>
            {
                var item = x.ImportItem ?? x.DownloadItem;
                var path = item?.OutputPath.FullPath;
                return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
                    (Directory.Exists(path) || File.Exists(path));
            })
            .Select(x =>
            {
                var item = x.ImportItem ?? x.DownloadItem;
                return new QueueCandidate(
                    StableQueueId(item.DownloadId),
                    x.RemoteAlbum?.Albums?.Select(album => (int?)album.Id).FirstOrDefault(),
                    item.Title ?? string.Empty,
                    ToState(x.State),
                    item.DownloadId ?? string.Empty);
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.DownloadId))
            .OrderBy(x => x.Id)
            .ThenBy(x => x.DownloadId, StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<SourceFileCandidate> GetManualImports(string downloadId) =>
        GetManualImportScan(downloadId).Files;

    public ManualImportScanResult GetManualImportScan(string downloadId)
    {
        if (string.IsNullOrWhiteSpace(downloadId))
        {
            throw new ArgumentException("A tracked download ID is required.", nameof(downloadId));
        }

        var tracked = LidarrDatabaseBusyRetry.Execute(() => _trackedDownloads.Find(downloadId))
            ?? throw new InvalidDataException("The tracked download no longer exists.");
        var item = tracked.ImportItem ?? tracked.DownloadItem
            ?? throw new InvalidDataException("The tracked download has no import item.");
        var path = item.OutputPath.FullPath;
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidDataException("The tracked download output path is not absolute.");
        }

        var artist = tracked.RemoteAlbum?.Artist;
        var files = LidarrDatabaseBusyRetry.Execute(() =>
            _manualImports.GetMediaFiles(path, downloadId, artist, FilterFilesType.None, false).ToArray());
        var pending = new List<ManualImportItem>();
        var alreadyImported = 0;
        var rolledBack = 0;
        var indeterminate = 0;
        var audits = _approvals.GetImportSourceAuditsAsync(CancellationToken.None).GetAwaiter().GetResult();
        foreach (var file in FilterPendingDownloadFiles(files, downloadId))
        {
            switch (_importedSources.Classify(file, downloadId, null, audits))
            {
                case ExistingImportClassification.Pending:
                    pending.Add(file);
                    break;
                case ExistingImportClassification.AlreadyImported:
                    alreadyImported++;
                    break;
                case ExistingImportClassification.RolledBack:
                    rolledBack++;
                    break;
                case ExistingImportClassification.Indeterminate:
                    indeterminate++;
                    break;
            }
        }

        var result = pending.Select(file =>
        {
            var tags = file.Tags;
            return new SourceFileCandidate(
                OpaqueSourceId(downloadId, file.Path),
                file.Name ?? Path.GetFileName(file.Path),
                tags?.ArtistTitle ?? file.Artist?.Name ?? string.Empty,
                tags?.AlbumTitle ?? file.Album?.Title ?? string.Empty,
                tags?.Title ?? string.Empty,
                tags?.DiscNumber ?? 0,
                tags?.TrackNumbers ?? Array.Empty<int>(),
                tags is null ? 0 : checked((int)Math.Min(int.MaxValue, tags.Duration.TotalMilliseconds)),
                NullIfBlank(tags?.TrackMBId),
                file.Rejections?.Select(x => x.Reason).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray() ?? Array.Empty<string>(),
                file.Artist?.Id > 0 ? file.Artist.Id : null,
                file.Album?.Id > 0 ? file.Album.Id : null,
                NullIfBlank(tags?.ArtistMBId),
                NullIfBlank(tags?.AlbumMBId),
                NullIfBlank(tags?.ReleaseMBId),
                NullIfBlank(tags?.RecordingMBId))
            {
                SourcePath = file.Path,
                Quality = JsonSerializer.SerializeToNode(file.Quality)?.AsObject()
                    ?? throw new InvalidDataException("Lidarr manual-import quality is missing."),
                IndexerFlags = file.IndexerFlags,
                DownloadId = file.DownloadId ?? downloadId,
                Size = file.Size,
                ManualImportId = file.Id,
                SuggestedReleaseId = file.Release?.Id > 0 ? file.Release.Id : null,
                SuggestedTrackIds = file.Tracks?.Where(track => track.Id > 0).Select(track => track.Id)
                    .Distinct().OrderBy(id => id).ToArray() ?? Array.Empty<int>()
            };
        }).ToArray();

        if (result.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != result.Length)
        {
            throw new InvalidDataException("Lidarr returned duplicate manual-import source identities.");
        }

        return new ManualImportScanResult(result, alreadyImported, indeterminate)
        {
            RolledBackCount = rolledBack
        };
    }

    public ManualImportScanResult GetUntrackedManualImportScan(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Path.IsPathFullyQualified(folderPath))
        {
            throw new ArgumentException("An absolute scan folder is required.", nameof(folderPath));
        }
        if (!Directory.Exists(folderPath))
        {
            throw new DirectoryNotFoundException("The scan folder no longer exists.");
        }

        var files = LidarrDatabaseBusyRetry.Execute(() =>
                _manualImports.GetMediaFiles(folderPath, null, null, FilterFilesType.None, false).ToArray())
            // Lidarr includes existing library decisions when IncludeExisting is true.
            // An untracked-folder scan may consume only files physically returned from
            // the requested folder, never sibling downloads or library destinations.
            .Where(x => IsSourceInsideScanFolder(folderPath, x.Path))
            .Where(x => string.IsNullOrWhiteSpace(x.DownloadId))
            .ToArray();
        var pending = new List<ManualImportItem>();
        var alreadyImported = 0;
        var rolledBack = 0;
        var indeterminate = 0;
        var audits = _approvals.GetImportSourceAuditsAsync(CancellationToken.None).GetAwaiter().GetResult();
        foreach (var file in files)
        {
            switch (_importedSources.Classify(file, string.Empty, folderPath, audits))
            {
                case ExistingImportClassification.Pending:
                    pending.Add(file);
                    break;
                case ExistingImportClassification.AlreadyImported:
                    alreadyImported++;
                    break;
                case ExistingImportClassification.RolledBack:
                    rolledBack++;
                    break;
                case ExistingImportClassification.Indeterminate:
                    indeterminate++;
                    break;
            }
        }

        var result = pending
            .Select(file =>
            {
                var tags = file.Tags;
                return new SourceFileCandidate(
                    OpaqueSourceId(folderPath, file.Path),
                    file.Name ?? Path.GetFileName(file.Path),
                    tags?.ArtistTitle ?? file.Artist?.Name ?? string.Empty,
                    tags?.AlbumTitle ?? file.Album?.Title ?? string.Empty,
                    tags?.Title ?? string.Empty,
                    tags?.DiscNumber ?? 0,
                    tags?.TrackNumbers ?? Array.Empty<int>(),
                    tags is null ? 0 : checked((int)Math.Min(int.MaxValue, tags.Duration.TotalMilliseconds)),
                    NullIfBlank(tags?.TrackMBId),
                    file.Rejections?.Select(x => x.Reason).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray() ?? Array.Empty<string>(),
                    file.Artist?.Id > 0 ? file.Artist.Id : null,
                    file.Album?.Id > 0 ? file.Album.Id : null,
                    NullIfBlank(tags?.ArtistMBId),
                    NullIfBlank(tags?.AlbumMBId),
                    NullIfBlank(tags?.ReleaseMBId),
                    NullIfBlank(tags?.RecordingMBId))
                {
                    SourcePath = file.Path,
                    Quality = JsonSerializer.SerializeToNode(file.Quality)?.AsObject()
                        ?? throw new InvalidDataException("Lidarr manual-import quality is missing."),
                    IndexerFlags = file.IndexerFlags,
                    DownloadId = null,
                    Size = file.Size,
                    ManualImportId = file.Id,
                    SuggestedReleaseId = file.Release?.Id > 0 ? file.Release.Id : null,
                    SuggestedTrackIds = file.Tracks?.Where(track => track.Id > 0).Select(track => track.Id)
                        .Distinct().OrderBy(id => id).ToArray() ?? Array.Empty<int>()
                };
            })
            .ToArray();

        if (result.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != result.Length)
        {
            throw new InvalidDataException("Lidarr returned duplicate manual-import source identities.");
        }

        return new ManualImportScanResult(result, alreadyImported, indeterminate)
        {
            RolledBackCount = rolledBack
        };
    }

    internal static bool IsSourceInsideScanFolder(string folderPath, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(sourcePath) ||
            !Path.IsPathFullyQualified(folderPath) || !Path.IsPathFullyQualified(sourcePath))
            return false;

        var relative = Path.GetRelativePath(Path.GetFullPath(folderPath), Path.GetFullPath(sourcePath));
        return !string.Equals(relative, ".", StringComparison.Ordinal) &&
               !Path.IsPathFullyQualified(relative) &&
               !string.Equals(relative, "..", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    internal static IReadOnlyList<ManualImportItem> FilterPendingDownloadFiles(
        IEnumerable<ManualImportItem> items,
        string downloadId)
    {
        if (string.IsNullOrWhiteSpace(downloadId))
            throw new ArgumentException("A tracked download ID is required.", nameof(downloadId));
        var pending = new List<ManualImportItem>();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.DownloadId)) continue;
            if (!string.Equals(item.DownloadId, downloadId, StringComparison.Ordinal))
                throw new InvalidDataException("Lidarr returned a manual-import source for a different download.");
            pending.Add(item);
        }
        return pending;
    }

    public IReadOnlyList<ReleaseCandidate> GetReleaseCandidates(int albumId)
    {
        if (albumId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(albumId));
        }

        var album = _albums.GetAlbum(albumId);
        if (album.Id != albumId || album.ArtistId <= 0)
        {
            throw new InvalidDataException("The Lidarr album ownership relationship is invalid.");
        }

        var artistName = album.Artist?.Value?.Name ?? string.Empty;
        var result = _releases.GetReleasesByAlbum(albumId)
            .OrderBy(x => x.Id)
            .Select(release =>
            {
                if (release.AlbumId != albumId || release.Id <= 0)
                {
                    throw new InvalidDataException("A Lidarr release does not belong to the requested album.");
                }

                var tracks = _tracks.GetTracksByRelease(release.Id).OrderBy(x => x.Id).Select(track =>
                {
                    if (track.Id <= 0 || track.AlbumReleaseId != release.Id)
                    {
                        throw new InvalidDataException("A Lidarr track does not belong to the requested release.");
                    }

                    return new TrackCandidate(
                        track.Id,
                        track.Title ?? string.Empty,
                        track.MediumNumber,
                        track.TrackNumber ?? string.Empty,
                        track.Duration,
                        NullIfBlank(track.ForeignTrackId),
                        NullIfBlank(track.ForeignRecordingId),
                        track.HasFile);
                }).ToArray();

                if (tracks.Select(x => x.Id).Distinct().Count() != tracks.Length)
                {
                    throw new InvalidDataException("Lidarr returned duplicate track IDs for a release.");
                }

                return new ReleaseCandidate(
                    albumId,
                    release.Id,
                    artistName,
                    release.Title ?? string.Empty,
                    NullIfBlank(release.ForeignReleaseId),
                    album.Title ?? string.Empty,
                    release.Disambiguation ?? string.Empty,
                    tracks,
                    album.ArtistId);
            }).ToArray();

        if (result.Select(x => x.Id).Distinct().Count() != result.Length)
        {
            throw new InvalidDataException("Lidarr returned duplicate release IDs for an album.");
        }

        return result;
    }

    public IReadOnlySet<string> GetRejectedImportSources() =>
        _approvals.GetRejectedImportSourcesAsync(CancellationToken.None).GetAwaiter().GetResult();

    public void RemoveVerifiedImportFromActivity(string downloadId)
    {
        if (string.IsNullOrWhiteSpace(downloadId))
            throw new ArgumentException("A tracked download ID is required.", nameof(downloadId));
        var tracked = LidarrDatabaseBusyRetry.Execute(() => _trackedDownloads.Find(downloadId))
            ?? throw new InvalidDataException("The verified import is no longer present in Lidarr activity.");
        if (tracked.State is not (TrackedDownloadState.ImportBlocked or TrackedDownloadState.ImportFailed or TrackedDownloadState.Imported))
            throw new InvalidOperationException("Only a completed, blocked, or failed tracked import may be removed from activity.");
        var initialItem = tracked.ImportItem ?? tracked.DownloadItem
            ?? throw new InvalidDataException("The tracked download has no import item.");
        var initialPath = initialItem.OutputPath.FullPath;
        if (!string.Equals(initialItem.DownloadId, downloadId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(initialPath) || !Path.IsPathFullyQualified(initialPath))
            throw new InvalidOperationException("Tracked download identity is incomplete before cleanup.");
        var initialState = tracked.State;
        var scan = GetManualImportScan(downloadId);
        if (!scan.FullyVerifiedForCleanup)
            throw new InvalidOperationException("A fresh scan did not classify every source as an already-imported verified hardlink.");
        var current = LidarrDatabaseBusyRetry.Execute(() => _trackedDownloads.Find(downloadId))
            ?? throw new InvalidOperationException("The tracked download disappeared during cleanup verification.");
        var currentItem = current.ImportItem ?? current.DownloadItem
            ?? throw new InvalidOperationException("The tracked download lost its import item during cleanup verification.");
        if (current.State != initialState ||
            !string.Equals(currentItem.DownloadId, downloadId, StringComparison.Ordinal) ||
            !string.Equals(currentItem.OutputPath.FullPath, initialPath, StringComparison.Ordinal))
            throw new InvalidOperationException("Tracked download identity changed during cleanup verification.");
        _approvals.BeginActivityCleanupAsync(downloadId, CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            var downloadClient = _downloadClients.Get(current.DownloadClient)
                ?? throw new InvalidOperationException("The tracked download client is unavailable.");
            downloadClient.RemoveItem(current.DownloadItem, false);
            if (downloadClient.GetItems().Any(item =>
                    string.Equals(item.DownloadId, downloadId, StringComparison.Ordinal)))
                throw new InvalidOperationException("The download client still reports the verified item after removal.");
            _trackedDownloads.StopTracking(downloadId);
            if (LidarrDatabaseBusyRetry.Execute(() => _trackedDownloads.Find(downloadId)) is not null)
                throw new InvalidOperationException("Lidarr still tracks the download after cleanup.");
        }
        catch (Exception exception)
        {
            try
            {
                _approvals.CompleteActivityCleanupAsync(
                    downloadId, false,
                    $"Activity cleanup is indeterminate: {exception.Message}",
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch { /* Preserve the external-state failure; the started audit remains durable and visibly incomplete. */ }
            throw;
        }
        _approvals.CompleteActivityCleanupAsync(
            downloadId, true,
            "Removed the verified item from its download client without deleting data, stopped Lidarr tracking, and verified that the activity entry was absent.",
            CancellationToken.None).GetAwaiter().GetResult();
    }

    private static TrackedImportState ToState(TrackedDownloadState state) => state switch
    {
        TrackedDownloadState.ImportBlocked => TrackedImportState.ImportBlocked,
        TrackedDownloadState.ImportFailed => TrackedImportState.ImportFailed,
        TrackedDownloadState.Imported => TrackedImportState.Imported,
        _ => TrackedImportState.Other
    };

    private static int StableQueueId(string downloadId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(downloadId ?? string.Empty));
        return Math.Max(1, BitConverter.ToInt32(hash, 0) & int.MaxValue);
    }

    private static string OpaqueSourceId(string downloadId, string path)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(downloadId + "\n" + path));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

}
