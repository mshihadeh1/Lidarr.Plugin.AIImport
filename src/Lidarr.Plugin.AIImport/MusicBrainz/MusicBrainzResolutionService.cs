using System.Text.Json;
using Lidarr.Plugin.AIImport.Configuration;
using Lidarr.Plugin.AIImport.Discovery;
using Lidarr.Plugin.AIImport.Llm;

namespace Lidarr.Plugin.AIImport.MusicBrainz;

public sealed record MusicBrainzResolutionResult(
    LibraryAdditionDto Addition,
    decimal Confidence,
    string Explanation,
    int CandidateCount);

public sealed record MusicBrainzResolutionAttempt(
    MusicBrainzResolutionResult? Result,
    string Explanation);

public interface IMusicBrainzResolutionService
{
    MusicBrainzResolutionAttempt Resolve(
        AiImportSettings settings,
        IReadOnlyList<SourceFileCandidate> files);
}

public sealed class MusicBrainzResolutionService : IMusicBrainzResolutionService
{
    private const string SystemPrompt = """
        Select the supplied MusicBrainz release that best accounts for every supplied source file.
        Judge the evidence as a music expert: artist identity, release context, disc/track positions, recording sequence,
        titles, track count, and durations. Minor punctuation, capitalization, Unicode, transliteration, localization,
        romanization, country/date metadata, and small duration differences do not by themselves make a release wrong.
        The source may be a complete album, a partial album, or one song. Extra tracks on a release are allowed; select
        the best release when every source file can map to a distinct track. Do not reject the best candidate merely
        because metadata is cosmetic, evidence is imperfect, or confidence is low. Confidence is advisory, not a gate.
        Prefer an English/Latin-script album and track listing when the request asks for English titles and the editions
        are otherwise equivalent. Select only a supplied releaseMusicBrainzId. Use notFound only when no supplied release
        can account for every source file; never use it merely to request human review or avoid choosing the best match.
        Confidence is between 0 and 1. Give one concise evidence-based explanation without narrating internal deliberation.
        Return only the required JSON object.
        """;

    private readonly IMusicBrainzReleaseClient _musicBrainz;
    private readonly IOpenAiChatClient _llm;

    public MusicBrainzResolutionService(IMusicBrainzReleaseClient musicBrainz, IOpenAiChatClient llm)
    {
        _musicBrainz = musicBrainz;
        _llm = llm;
    }

    public MusicBrainzResolutionAttempt Resolve(
        AiImportSettings settings,
        IReadOnlyList<SourceFileCandidate> files)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
            return new MusicBrainzResolutionAttempt(null, "the source folder contained no audio files");

        var search = _musicBrainz.SearchAsync(files, settings.MusicBrainzCandidateLimit, CancellationToken.None)
            .GetAwaiter().GetResult();
        // The authoritative release must have enough distinct tracks to cover the source,
        // but a one-song or partial source need not contain the entire release.
        var candidates = search.Candidates
            .Where(x => x.Tracks.Count >= files.Count)
            .OrderByDescending(x => settings.PreferEnglishMusicBrainzTitles ? EnglishPreferenceScore(x) : 0)
            .ThenByDescending(x => x.SearchScore)
            .ThenBy(x => x.ReleaseMusicBrainzId, StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
            return new MusicBrainzResolutionAttempt(null, search.Explanation);

        var payload = new
        {
            preferEnglishTitles = settings.PreferEnglishMusicBrainzTitles,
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
                x.RecordingMusicBrainzId
            }),
            releaseCandidates = candidates.Select(x => new
            {
                x.ReleaseMusicBrainzId,
                x.ReleaseGroupMusicBrainzId,
                x.ArtistMusicBrainzId,
                x.Artist,
                x.Title,
                x.Date,
                x.Country,
                x.Disambiguation,
                x.SearchScore,
                tracks = x.Tracks.OrderBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).Select(t => new
                {
                    t.RecordingMusicBrainzId,
                    t.Title,
                    t.DiscNumber,
                    t.TrackNumber,
                    t.DurationMs
                })
            })
        };

        var output = _llm.CompleteMusicBrainzSelectionAsync(
            settings,
            SystemPrompt,
            JsonSerializer.Serialize(payload),
            CancellationToken.None).GetAwaiter().GetResult();
        var selection = ParseSelection(output);
        if (!string.Equals(selection.Status, "selected", StringComparison.Ordinal) || selection.ReleaseMusicBrainzId is null)
            return new MusicBrainzResolutionAttempt(null, $"the model declined to select an edition: {selection.Explanation}");
        var selected = candidates.SingleOrDefault(x =>
            string.Equals(x.ReleaseMusicBrainzId, selection.ReleaseMusicBrainzId, StringComparison.OrdinalIgnoreCase));
        if (selected is null)
            throw new LlmProtocolException("The model selected a MusicBrainz release that was not supplied.");

        return new MusicBrainzResolutionAttempt(
            new MusicBrainzResolutionResult(
                new LibraryAdditionDto(
                    selected.ArtistMusicBrainzId,
                    selected.ReleaseGroupMusicBrainzId,
                    selected.ReleaseMusicBrainzId,
                    selected.Artist,
                    selected.Title),
                selection.Confidence,
                selection.Explanation,
                candidates.Length),
            $"selected {selected.ReleaseMusicBrainzId} from {candidates.Length} structurally usable candidate(s)");
    }

    private static decimal EnglishPreferenceScore(MusicBrainzReleaseCandidate candidate)
    {
        var titles = candidate.Tracks.Select(x => x.Title).Prepend(candidate.Title).ToArray();
        var letters = titles.SelectMany(x => x).Count(char.IsLetter);
        if (letters == 0) return 0m;
        var latin = titles.SelectMany(x => x).Count(character =>
            char.IsLetter(character) && character <= '\u024f');
        return (decimal)latin / letters;
    }

    internal static MusicBrainzSelection ParseSelection(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new LlmProtocolException("MusicBrainz selection was not an object.");
            var expected = new HashSet<string>(StringComparer.Ordinal)
            {
                "status", "releaseMusicBrainzId", "confidence", "explanation"
            };
            var actual = root.EnumerateObject().Select(x => x.Name).ToArray();
            if (actual.Length != expected.Count || actual.Any(x => !expected.Contains(x)))
                throw new LlmProtocolException("MusicBrainz selection contained unknown or missing properties.");

            var status = root.GetProperty("status").GetString();
            var releaseId = root.GetProperty("releaseMusicBrainzId").ValueKind == JsonValueKind.Null
                ? null
                : root.GetProperty("releaseMusicBrainzId").GetString();
            var confidence = root.GetProperty("confidence").GetDecimal();
            var explanation = root.GetProperty("explanation").GetString();
            if (status is not ("selected" or "notFound") || confidence is < 0m or > 1m ||
                string.IsNullOrWhiteSpace(explanation) || status == "notFound" && releaseId is not null)
                throw new LlmProtocolException("MusicBrainz selection values were invalid.");
            if (status == "selected" && (!Guid.TryParse(releaseId, out var selectedId) || selectedId == Guid.Empty))
                throw new LlmProtocolException("MusicBrainz selection values were invalid.");
            return new MusicBrainzSelection(status, releaseId, confidence, explanation!);
        }
        catch (LlmProtocolException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new LlmProtocolException("The model returned a malformed MusicBrainz selection.");
        }
    }
}

public sealed record MusicBrainzSelection(
    string Status,
    string? ReleaseMusicBrainzId,
    decimal Confidence,
    string Explanation);
