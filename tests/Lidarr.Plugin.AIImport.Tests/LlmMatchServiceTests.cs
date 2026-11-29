using System.Text.Json;
using Lidarr.Plugin.AIImport.Configuration;
using Lidarr.Plugin.AIImport.Discovery;
using Lidarr.Plugin.AIImport.Llm;
using Lidarr.Plugin.AIImport.Matching;

namespace Lidarr.Plugin.AIImport.Tests;

[TestFixture]
public sealed class LlmMatchServiceTests
{
    [Test]
    public void Autonomous_mode_requires_the_model_to_choose_the_best_verified_ids_even_at_low_confidence()
    {
        const string sourceId = "Source-ID-With-Exact-Case";
        var client = new CapturingClient("""{"schemaVersion":1,"status":"proposed","artistId":5,"albumId":10,"releaseId":101,"confidence":0.01,"explanation":"best supplied match","tracks":[{"sourceFileId":"Source-ID-With-Exact-Case","trackId":1001,"confidence":0.02}]}""");
        var files = new[]
        {
            new SourceFileCandidate(sourceId, "song.flac", "Artist", "Album", "Song", 1, [1], 180000, null, [])
        };
        var releases = new[]
        {
            new ReleaseCandidate(10, 101, "Artist", "Album", "release-id", "Album", string.Empty,
                [new TrackCandidate(1001, "Song", 1, "1", 180000, null, "recording-id", false)], 5)
        };

        var proposal = new LlmMatchService(client).Match(
            new AiImportSettings { YoloMode = true }, files, releases, [101]);

        Assert.Multiple(() =>
        {
            Assert.That(proposal.ReleaseId, Is.EqualTo(101));
            Assert.That(proposal.Confidence, Is.EqualTo(0.01m));
            Assert.That(proposal.Tracks.Single().SourceFileId, Is.EqualTo(sourceId));
            Assert.That(client.SystemPrompt, Does.Contain("must choose"));
            Assert.That(client.SystemPrompt, Does.Contain("Confidence is advisory"));
            using var payload = JsonDocument.Parse(client.UserPrompt!);
            Assert.That(payload.RootElement.GetProperty("sourceFiles")[0].GetProperty("sourceFileId").GetString(), Is.EqualTo(sourceId));
        });
    }

    private sealed class CapturingClient(string response) : IOpenAiChatClient
    {
        public string? SystemPrompt { get; private set; }
        public string? UserPrompt { get; private set; }
        public Task<LlmTestResult> TestConnectionAsync(AiImportSettings settings, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> CompleteMusicBrainzSelectionAsync(AiImportSettings settings, string systemPrompt, string userPrompt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> CompleteJsonAsync(AiImportSettings settings, string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            SystemPrompt = systemPrompt;
            UserPrompt = userPrompt;
            return Task.FromResult(response);
        }
    }
}