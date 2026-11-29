using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lidarr.Plugin.AIImport.Approval;
using Lidarr.Plugin.AIImport.Filesystem;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport.Manual;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

namespace Lidarr.Plugin.AIImport.Lidarr;

internal enum ExistingImportClassification
{
    Pending,
    AlreadyImported,
    RolledBack,
    Indeterminate
}

internal sealed class ImportedSourceReconciler
{
    private readonly IHistoryService _history;
    private readonly IMediaFileService _mediaFiles;
    private readonly ITrackService _tracks;
    private readonly IFileIdentityProvider _identities;

    public ImportedSourceReconciler(
        IHistoryService history,
        IMediaFileService mediaFiles,
        ITrackService tracks,
        IFileIdentityProvider identities)
    {
        _history = history;
        _mediaFiles = mediaFiles;
        _tracks = tracks;
        _identities = identities;
    }

    public ExistingImportClassification Classify(
        ManualImportItem source,
        string downloadId,
        string? folderPath = null,
        IReadOnlyList<AuditedImportSource>? audits = null)
    {
        var audited = ClassifyByImportAudit(source, downloadId, folderPath, audits ?? []);
        if (audited is not null) return audited.Value;
        if (string.IsNullOrWhiteSpace(downloadId)) return ExistingImportClassification.Pending;
        var historyItems = _history.Find(downloadId, EntityHistoryEventType.TrackFileImported).ToArray();
        if (historyItems.Length > 100) return ExistingImportClassification.Indeterminate;
        var matches = historyItems
            .Where(item => item.Data.TryGetValue("droppedPath", out var path) &&
                string.Equals(path, source.Path, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0) return ClassifyByCurrentHardlinkIdentity(historyItems, source, downloadId);
        if (matches.Length != 1) return ExistingImportClassification.Indeterminate;

        try
        {
            var history = matches[0];
            var fileId = ParsePositive(history.Data, "fileId");
            var importedPath = RequiredAbsolute(history.Data, "importedPath");
            if (history.ArtistId <= 0 || history.AlbumId <= 0 || history.TrackId <= 0 ||
                !string.Equals(history.DownloadId, downloadId, StringComparison.Ordinal) ||
                ParseLong(history.Data, "size") != source.Size ||
                ParseFlags(history.Data, "indexerFlags") != source.IndexerFlags ||
                !JsonNode.DeepEquals(ToJson(history.Quality), ToJson(source.Quality)))
                return ExistingImportClassification.Indeterminate;

            if (!CurrentStateMatches(history, source, fileId, importedPath))
                return ExistingImportClassification.Indeterminate;

            var sourceIdentityBefore = _identities.InspectAsync(source.Path, CancellationToken.None).GetAwaiter().GetResult();
            var destinationIdentity = _identities.InspectAsync(importedPath, CancellationToken.None).GetAwaiter().GetResult();
            if (!CurrentStateMatches(history, source, fileId, importedPath))
                return ExistingImportClassification.Indeterminate;
            var sourceIdentityAfter = _identities.InspectAsync(source.Path, CancellationToken.None).GetAwaiter().GetResult();
            return sourceIdentityBefore == sourceIdentityAfter &&
                sourceIdentityAfter.Device == destinationIdentity.Device &&
                sourceIdentityAfter.Inode == destinationIdentity.Inode && sourceIdentityAfter.Size == source.Size
                ? ExistingImportClassification.AlreadyImported
                : ExistingImportClassification.Indeterminate;
        }
        catch (Exception exception) when (exception is ArgumentException or ApplicationException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return ExistingImportClassification.Indeterminate;
        }
    }

    private ExistingImportClassification? ClassifyByImportAudit(
        ManualImportItem source,
        string downloadId,
        string? folderPath,
        IReadOnlyList<AuditedImportSource> audits)
    {
        var matches = audits.Where(audit =>
                string.Equals(audit.Approved.SourcePath, source.Path, StringComparison.Ordinal) &&
                string.Equals(audit.Reconciled.SourcePath, source.Path, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(downloadId)
                    ? string.IsNullOrWhiteSpace(audit.DownloadId) &&
                      string.Equals(audit.FolderPath, folderPath, StringComparison.Ordinal)
                    : string.Equals(audit.DownloadId, downloadId, StringComparison.Ordinal) &&
                      audit.FolderPath is null))
            .ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1) return ExistingImportClassification.Indeterminate;

        try
        {
            var audit = matches[0];
            if (audit.Approved.Size != source.Size || audit.Reconciled.Size != source.Size ||
                audit.Approved.IndexerFlags != source.IndexerFlags ||
                audit.Reconciled.IndexerFlags != source.IndexerFlags ||
                !JsonNode.DeepEquals(audit.Approved.Quality, ToJson(source.Quality)) ||
                !JsonNode.DeepEquals(audit.Reconciled.Quality, ToJson(source.Quality)))
                return ExistingImportClassification.Indeterminate;

            var sourceBefore = _identities.InspectAsync(source.Path, CancellationToken.None).GetAwaiter().GetResult();
            if (!PersistentIdentityMatches(sourceBefore, audit.Approved.Identity) ||
                sourceBefore.Device != audit.Reconciled.SourceDevice ||
                sourceBefore.Inode != audit.Reconciled.SourceInode || sourceBefore.Size != source.Size)
                return ExistingImportClassification.Indeterminate;

            if (audit.State == ApprovalState.RolledBack)
            {
                var sourceAfterRollback = _identities.InspectAsync(source.Path, CancellationToken.None).GetAwaiter().GetResult();
                return sourceBefore == sourceAfterRollback
                    ? ExistingImportClassification.RolledBack
                    : ExistingImportClassification.Indeterminate;
            }
            if (audit.State != ApprovalState.Succeeded)
                return ExistingImportClassification.Indeterminate;

            if (!CurrentStateMatches(audit, source))
                return ExistingImportClassification.Indeterminate;
            var destination = _identities.InspectAsync(audit.Reconciled.ImportedPath, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (!CurrentStateMatches(audit, source))
                return ExistingImportClassification.Indeterminate;
            var sourceAfter = _identities.InspectAsync(source.Path, CancellationToken.None).GetAwaiter().GetResult();
            return sourceBefore == sourceAfter && sourceAfter.Device == destination.Device &&
                sourceAfter.Inode == destination.Inode && destination.Size == source.Size
                ? ExistingImportClassification.AlreadyImported
                : ExistingImportClassification.Indeterminate;
        }
        catch (Exception exception) when (exception is ArgumentException or ApplicationException or InvalidDataException or
            IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return ExistingImportClassification.Indeterminate;
        }
    }

    private bool CurrentStateMatches(AuditedImportSource audit, ManualImportItem source)
    {
        var evidence = audit.Reconciled;
        var files = _mediaFiles.Get([evidence.TrackFileId]).Where(file => file.Id == evidence.TrackFileId).ToArray();
        if (files.Length != 1) return false;
        var file = files[0];
        if (file.Artist?.Value?.Id <= 0 || file.AlbumId <= 0 ||
            !string.Equals(file.Path, evidence.ImportedPath, StringComparison.Ordinal) ||
            file.Size != source.Size || (int)file.IndexerFlags != source.IndexerFlags ||
            !JsonNode.DeepEquals(ToJson(file.Quality), evidence.Quality))
            return false;
        var tracks = _tracks.GetTracks([evidence.TrackId]).Where(track => track.Id == evidence.TrackId).ToArray();
        return tracks.Length == 1 && tracks[0].HasFile && tracks[0].TrackFileId == evidence.TrackFileId &&
            tracks[0].AlbumId == file.AlbumId && tracks[0].Artist?.Value?.Id == file.Artist?.Value?.Id;
    }

    private ExistingImportClassification ClassifyByCurrentHardlinkIdentity(
        IReadOnlyList<EntityHistory> historyItems,
        ManualImportItem source,
        string downloadId)
    {
        try
        {
            var sourceIdentityBefore = _identities.InspectAsync(source.Path, CancellationToken.None).GetAwaiter().GetResult();
            var candidates = new List<(EntityHistory History, int FileId, string ImportedPath)>();
            foreach (var history in historyItems)
            {
                if (!string.Equals(history.DownloadId, downloadId, StringComparison.Ordinal) ||
                    history.ArtistId <= 0 || history.AlbumId <= 0 || history.TrackId <= 0 ||
                    ParseLong(history.Data, "size") != source.Size ||
                    ParseFlags(history.Data, "indexerFlags") != source.IndexerFlags ||
                    !JsonNode.DeepEquals(ToJson(history.Quality), ToJson(source.Quality)))
                    continue;

                var fileId = ParsePositive(history.Data, "fileId");
                var importedPath = RequiredAbsolute(history.Data, "importedPath");
                if (!CurrentStateMatches(history, source, fileId, importedPath)) continue;
                var destinationIdentity = _identities.InspectAsync(importedPath, CancellationToken.None).GetAwaiter().GetResult();
                if (sourceIdentityBefore.Device == destinationIdentity.Device &&
                    sourceIdentityBefore.Inode == destinationIdentity.Inode &&
                    sourceIdentityBefore.Size == source.Size && destinationIdentity.Size == source.Size)
                    candidates.Add((history, fileId, importedPath));
            }

            if (candidates.Count == 0) return ExistingImportClassification.Pending;
            if (candidates.Count != 1) return ExistingImportClassification.Indeterminate;
            var candidate = candidates[0];
            if (!CurrentStateMatches(candidate.History, source, candidate.FileId, candidate.ImportedPath))
                return ExistingImportClassification.Indeterminate;
            var sourceIdentityAfter = _identities.InspectAsync(source.Path, CancellationToken.None).GetAwaiter().GetResult();
            return sourceIdentityBefore == sourceIdentityAfter
                ? ExistingImportClassification.AlreadyImported
                : ExistingImportClassification.Indeterminate;
        }
        catch (Exception exception) when (exception is ArgumentException or ApplicationException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return ExistingImportClassification.Indeterminate;
        }
    }

    private bool CurrentStateMatches(EntityHistory history, ManualImportItem source, int fileId, string importedPath)
    {
        var files = _mediaFiles.Get([fileId]).Where(file => file.Id == fileId).ToArray();
        if (files.Length != 1) return false;
        var file = files[0];
        if (file.Artist?.Value?.Id != history.ArtistId || file.AlbumId != history.AlbumId ||
            !string.Equals(file.Path, importedPath, StringComparison.Ordinal) ||
            file.Size != source.Size || (int)file.IndexerFlags != source.IndexerFlags ||
            !JsonNode.DeepEquals(ToJson(file.Quality), ToJson(source.Quality)))
            return false;

        var tracks = _tracks.GetTracks([history.TrackId]).Where(track => track.Id == history.TrackId).ToArray();
        if (tracks.Length != 1) return false;
        var track = tracks[0];
        return track.HasFile && track.TrackFileId == fileId && track.AlbumId == history.AlbumId &&
            track.Artist?.Value?.Id == history.ArtistId;
    }

    private static bool PersistentIdentityMatches(FileIdentity current, FileIdentity approved) =>
        current.Device == approved.Device && current.Inode == approved.Inode &&
        current.Size == approved.Size &&
        current.MtimeSeconds == approved.MtimeSeconds &&
        current.MtimeNanoseconds == approved.MtimeNanoseconds &&
        current.Mode == approved.Mode && current.Uid == approved.Uid && current.Gid == approved.Gid;

    private static JsonObject ToJson(object value) =>
        JsonSerializer.SerializeToNode(value)?.AsObject() ?? throw new InvalidDataException("Quality evidence is missing.");
    private static string Required(IReadOnlyDictionary<string, string> data, string name) =>
        data.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidDataException($"History {name} is missing.");
    private static string RequiredAbsolute(IReadOnlyDictionary<string, string> data, string name)
    {
        var value = Required(data, name);
        return Path.IsPathFullyQualified(value) ? value : throw new InvalidDataException($"History {name} is invalid.");
    }
    private static int ParsePositive(IReadOnlyDictionary<string, string> data, string name) =>
        int.TryParse(Required(data, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value : throw new InvalidDataException($"History {name} is invalid.");
    private static long ParseLong(IReadOnlyDictionary<string, string> data, string name) =>
        long.TryParse(Required(data, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value : throw new InvalidDataException($"History {name} is invalid.");
    private static int ParseFlags(IReadOnlyDictionary<string, string> data, string name)
    {
        var text = Required(data, name);
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)) return numeric;
        if (Enum.TryParse<IndexerFlags>(text, out var flags)) return (int)flags;
        throw new InvalidDataException($"History {name} is invalid.");
    }
}
