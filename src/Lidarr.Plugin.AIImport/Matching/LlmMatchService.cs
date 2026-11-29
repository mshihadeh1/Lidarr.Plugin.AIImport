using System.Text.Json;
using Lidarr.Plugin.AIImport.Configuration;
using Lidarr.Plugin.AIImport.Discovery;
using Lidarr.Plugin.AIImport.Llm;

namespace Lidarr.Plugin.AIImport.Matching;

public interface ILlmMatchService
{
    MatchProposal Match(
        AiImportSettings settings,
        IReadOnlyList<SourceFileCandidate> files,
        IReadOnlyList<ReleaseCandidate> candidates,
        IReadOnlyList<int> rankedReleaseIds);
}

public sealed class LlmMatchService : ILlmMatchService
{
    private const string ReviewSystemPrompt = """
        Match every source file to exactly one track from exactly one supplied Lidarr release candidate.
        Prefer complete, consistent lidarrSuggestedReleaseId and lidarrSuggestedTrackIds values, but independently reject suggestions that are missing from the supplied candidates.
        Use tagged artist, album, title, disc, track number, duration, and MusicBrainz identifiers as supporting evidence.
        Return only JSON with exactly these root properties:
        schemaVersion, status, artistId, albumId, releaseId, confidence, explanation, tracks.
        status is proposed or manualReview. A proposed result maps every sourceFileId exactly once to a unique available trackId.
        A manualReview result uses null IDs and an empty tracks array.
        """;

    private const string AutonomousSystemPrompt = """
        Match every source file to exactly one distinct available track from exactly one supplied Lidarr release candidate.
        This is autonomous best-match selection: when any supplied release permits a complete one-to-one mapping, you must choose
        the best such release and return proposed. The source may be a complete album, a partial album, or one song; a release may
        contain extra tracks. Prefer complete, consistent lidarrSuggestedReleaseId and lidarrSuggestedTrackIds values, but independently
        reject suggestions absent from the supplied candidates. Use tagged artist, album, title, disc, track number, duration, and
        MusicBrainz identifiers as evidence. Cosmetic punctuation, capitalization, Unicode, transliteration, localization, edition text,
        and small duration differences are not blockers. Confidence is advisory and must not cause manualReview.
        Preserve every supplied sourceFileId exactly. Return only supplied positive artistId, albumId, releaseId, and trackId values.
        Return only JSON with exactly these root properties:
        schemaVersion, status, artistId, albumId, releaseId, confidence, explanation, tracks.
        status must be proposed whenever a complete mapping exists. manualReview is allowed only when no supplied release can map every
        source exactly once, and then uses null IDs and an empty tracks array.
        """;

    private readonly IOpenAiChatClient _client;

    public LlmMatchService(IOpenAiChatClient client)
    {
        _client = client;
    }

    public MatchProposal Match(
        AiImportSettings settings,
        IReadOnlyList<SourceFileCandidate> files,
        IReadOnlyList<ReleaseCandidate> candidates,
        IReadOnlyList<int> rankedReleaseIds)
    {
        var ranked = rankedReleaseIds.Distinct().ToArray();
        var verified = candidates.Where(x => ranked.Contains(x.Id)).OrderBy(x => Array.IndexOf(ranked, x.Id)).ToArray();
        if (verified.Length == 0 || verified.Length != ranked.Length)
        {
            throw new ProposalValidationException("LLM candidate ranking referenced an unavailable release.");
        }

        var payload = new
        {
            sourceFiles = files.OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => new
            {
                sourceFileId = x.Id,
                x.Name,
                x.Artist,
                x.Album,
                x.Title,
                x.DiscNumber,
                x.TrackNumbers,
                x.DurationMs,
                x.TrackMusicBrainzId,
                x.ArtistMusicBrainzId,
                x.AlbumMusicBrainzId,
                x.ReleaseMusicBrainzId,
                x.RecordingMusicBrainzId,
                lidarrSuggestedReleaseId = x.SuggestedReleaseId,
                lidarrSuggestedTrackIds = x.SuggestedTrackIds
            }),
            releaseCandidates = verified.Select(x => new
            {
                artistId = x.ArtistId,
                albumId = x.AlbumId,
                releaseId = x.Id,
                x.Artist,
                releaseTitle = x.Title,
                x.AlbumTitle,
                x.Disambiguation,
                x.ForeignReleaseId,
                tracks = x.Tracks.Where(track => !track.HasFile).OrderBy(track => track.Id).Select(track => new
                {
                    trackId = track.Id,
                    track.Title,
                    track.DiscNumber,
                    track.TrackNumber,
                    track.DurationMs,
                    track.ForeignTrackId,
                    track.ForeignRecordingId
                })
            })
        };

        var output = _client.CompleteJsonAsync(
            settings,
            settings.YoloMode ? AutonomousSystemPrompt : ReviewSystemPrompt,
            JsonSerializer.Serialize(payload),
            CancellationToken.None).GetAwaiter().GetResult();
        return StrictProposalValidator.ParseAndValidate(output, files, verified);
    }
}
