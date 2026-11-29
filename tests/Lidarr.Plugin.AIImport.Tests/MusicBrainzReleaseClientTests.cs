using System.Net;
using System.Text;
using Lidarr.Plugin.AIImport.Discovery;
using Lidarr.Plugin.AIImport.MusicBrainz;

namespace Lidarr.Plugin.AIImport.Tests;

[TestFixture]
public sealed class MusicBrainzReleaseClientTests
{
    [Test]
    public async Task Candidate_limit_bounds_the_best_candidates_without_blocking_model_selection()
    {
        var exactId = Guid.NewGuid();
        var normalizedId = Guid.NewGuid();
        using var handler = new DelegateHandler(request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/release/", StringComparison.Ordinal))
                return ReleaseResponse(request.RequestUri, exactId);
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            if (query.Contains("release:\"LIMIT ROCKET (2026) [WEB FLAC 24／48]\"", StringComparison.Ordinal))
                return SearchResponse(exactId, 2, 100);
            if (query.Contains("release:\"LIMIT ROCKET\"", StringComparison.Ordinal))
                return SearchResponse(normalizedId, 2, 90);
            return JsonResponse("{\"count\":0,\"offset\":0,\"releases\":[]}");
        });
        using var http = new HttpClient(handler);
        var client = new MusicBrainzReleaseClient(http, TimeProvider.System);

        var result = await client.SearchAsync(
            [Source("one", "One", 1, "LIMIT ROCKET (2026) [WEB FLAC 24／48]"), Source("two", "Two", 2, "LIMIT ROCKET (2026) [WEB FLAC 24／48]")],
            1, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Candidates, Has.Count.EqualTo(1));
            Assert.That(result.Candidates[0].ReleaseMusicBrainzId, Is.EqualTo(exactId.ToString("D")));
            Assert.That(result.Explanation, Does.Contain("bounded"));
        });
    }

    [Test]
    public async Task Candidate_limit_keeps_exact_track_count_evidence_ahead_of_a_higher_scoring_broad_result()
    {
        var exactId = Guid.NewGuid();
        var broadId = Guid.NewGuid();
        using var handler = new DelegateHandler(request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/release/", StringComparison.Ordinal))
                return ReleaseResponse(request.RequestUri, exactId);
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            return query.Contains("tracks:2", StringComparison.Ordinal)
                ? SearchResponse(exactId, 2, 90)
                : SearchResponse(broadId, 2, 100);
        });
        using var http = new HttpClient(handler);

        var result = await new MusicBrainzReleaseClient(http, TimeProvider.System).SearchAsync(
            [Source("one", "One", 1, "SPECIFIC ALBUM"), Source("two", "Two", 2, "SPECIFIC ALBUM")],
            1, CancellationToken.None);

        Assert.That(result.Candidates.Single().ReleaseMusicBrainzId, Is.EqualTo(exactId.ToString("D")));
    }

    [Test]
    public async Task Falls_back_to_album_candidates_that_can_cover_a_single_song_source()
    {
        var releaseId = Guid.NewGuid();
        var releaseGroupId = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        var recordings = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var queries = new List<string>();
        using var handler = new DelegateHandler(request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/release/", StringComparison.Ordinal))
            {
                return JsonResponse($$$"""
                    {"id":"{{{releaseId:D}}}","title":"Album","release-group":{"id":"{{{releaseGroupId:D}}}"},
                     "artist-credit":[{"artist":{"id":"{{{artistId:D}}}","name":"BURNOUT SYNDROMES"}}],
                     "media":[{"position":1,"tracks":[
                       {"position":1,"title":"One","length":123000,"recording":{"id":"{{{recordings[0]:D}}}","title":"One"}},
                       {"position":2,"title":"Two","length":124000,"recording":{"id":"{{{recordings[1]:D}}}","title":"Two"}}
                     ]}]}
                    """);
            }

            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            queries.Add(query);
            if (query.Contains("tracks:1", StringComparison.Ordinal))
                return JsonResponse("{\"count\":0,\"offset\":0,\"releases\":[]}");
            return SearchResponse(releaseId, 2);
        });
        using var http = new HttpClient(handler);

        var result = await new MusicBrainzReleaseClient(http, TimeProvider.System).SearchAsync(
            [Source("one", "One", 1, "Album")], 5, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Candidates.Single().Tracks, Has.Count.EqualTo(2));
            Assert.That(queries, Has.Some.Contains("tracks:1"));
            Assert.That(queries, Has.Some.Not.Contains("tracks:"));
        });
    }

    [Test]
    public void Rejects_an_incomplete_successful_search_page()
    {
        var releaseId = Guid.NewGuid();
        using var handler = new DelegateHandler(_ => JsonResponse($$$"""
            {"count":2,"offset":0,"releases":[{"id":"{{{releaseId:D}}}","score":100,"media":[{"track-count":2}]}]}
            """));
        using var http = new HttpClient(handler);
        var client = new MusicBrainzReleaseClient(http, TimeProvider.System);

        Assert.That(async () => await client.SearchAsync(
                [Source("one", "One", 1, "INCOMPLETE PAGE"), Source("two", "Two", 2, "INCOMPLETE PAGE")], 5, CancellationToken.None),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("incomplete result page"));
    }

    [Test]
    public async Task Falls_back_to_a_normalized_release_title_with_track_count_before_giving_up()
    {
        var releaseId = Guid.NewGuid();
        var releaseGroupId = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        var recordings = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var queries = new List<string>();
        using var handler = new DelegateHandler(request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/release/", StringComparison.Ordinal))
            {
                return JsonResponse($$$"""
                    {
                      "id":"{{{releaseId:D}}}",
                      "title":"ROCKET",
                      "date":"2026-01-01",
                      "country":"JP",
                      "release-group":{"id":"{{{releaseGroupId:D}}}"},
                      "artist-credit":[{"artist":{"id":"{{{artistId:D}}}","name":"BURNOUT SYNDROMES"}}],
                      "media":[{"position":1,"tracks":[
                        {"position":1,"title":"One","length":123000,"recording":{"id":"{{{recordings[0]:D}}}","title":"One"}},
                        {"position":2,"title":"Two","length":124000,"recording":{"id":"{{{recordings[1]:D}}}","title":"Two"}}
                      ]}]
                    }
                    """);
            }

            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            queries.Add(query);
            if (!query.Contains("release:\"ROCKET\"", StringComparison.Ordinal))
                return JsonResponse("{\"count\":0,\"offset\":0,\"releases\":[]}");
            return JsonResponse($$$"""
                {"count":1,"offset":0,"releases":[{"id":"{{{releaseId:D}}}","score":100,"media":[{"track-count":2}]}]}
                """);
        });
        using var http = new HttpClient(handler);
        var client = new MusicBrainzReleaseClient(http, TimeProvider.System);
        var files = new[]
        {
            Source("one", "One", 1),
            Source("two", "Two", 2)
        };

        var result = await client.SearchAsync(files, 5, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Candidates, Has.Count.EqualTo(1));
            Assert.That(result.Candidates[0].ReleaseMusicBrainzId, Is.EqualTo(releaseId.ToString("D")));
            Assert.That(queries, Has.Some.Contains("tracks:2"));
            Assert.That(queries, Has.Some.Contains("release:\"ROCKET\""));
        });
    }

    [Test]
    public async Task Treats_null_optional_track_numbers_and_lengths_as_missing_values()
    {
        var releaseId = Guid.NewGuid();
        var releaseGroupId = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        var recordingId = Guid.NewGuid();
        using var handler = new DelegateHandler(_ => JsonResponse($$$"""
            {
              "id":"{{{releaseId:D}}}",
              "title":"Nullable Metadata Album",
              "release-group":{"id":"{{{releaseGroupId:D}}}"},
              "artist-credit":[{"artist":{"id":"{{{artistId:D}}}","name":"Nullable Metadata Artist"}}],
              "media":[{"position":null,"tracks":[
                {"position":null,"title":"Track One","length":null,"recording":{"id":"{{{recordingId:D}}}","title":"Track One"}}
              ]}]
            }
            """));
        using var http = new HttpClient(handler);
        var client = new MusicBrainzReleaseClient(http, TimeProvider.System);

        var result = await client.GetAsync(releaseId, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.Tracks, Has.Count.EqualTo(1));
            Assert.That(result.Tracks[0].DiscNumber, Is.EqualTo(1));
            Assert.That(result.Tracks[0].TrackNumber, Is.EqualTo(1));
            Assert.That(result.Tracks[0].DurationMs, Is.Zero);
        });
    }

    [Test]
    public async Task Retries_one_transient_service_failure_then_returns_the_authoritative_release()
    {
        var releaseId = Guid.NewGuid();
        var releaseGroupId = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        var recordingId = Guid.NewGuid();
        var calls = 0;
        using var handler = new DelegateHandler(_ =>
        {
            calls++;
            if (calls == 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var json = $$$"""
                {
                  "id":"{{{releaseId:D}}}",
                  "title":"Acceptance Album",
                  "date":"2026-01-01",
                  "country":"US",
                  "release-group":{"id":"{{{releaseGroupId:D}}}"},
                  "artist-credit":[{"artist":{"id":"{{{artistId:D}}}","name":"Acceptance Artist"}}],
                  "media":[{"position":1,"tracks":[{"position":1,"title":"Track One","length":123000,"recording":{"id":"{{{recordingId:D}}}","title":"Track One"}}]}]
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var client = new MusicBrainzReleaseClient(http, TimeProvider.System);

        var result = await client.GetAsync(releaseId, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.ReleaseMusicBrainzId, Is.EqualTo(releaseId.ToString("D")));
            Assert.That(result.Tracks, Has.Count.EqualTo(1));
        });
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private static SourceFileCandidate Source(string id, string title, int track,
        string album = "ROCKET (2026) [WEB FLAC 24／48]") =>
        new(id, $"{track:00} - {title}.flac", "BURNOUT SYNDROMES",
            album, title, 1, [track], 123000, null, []);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage SearchResponse(Guid releaseId, int tracks, int score = 100) => JsonResponse($$$"""
        {"count":1,"offset":0,"releases":[{"id":"{{{releaseId:D}}}","score":{{{score}}},"media":[{"track-count":{{{tracks}}}}]}]}
        """);

    private static HttpResponseMessage ReleaseResponse(Uri uri, Guid expectedId)
    {
        Assert.That(uri.AbsolutePath, Does.Contain(expectedId.ToString("D")));
        return JsonResponse($$$"""
            {"id":"{{{expectedId:D}}}","title":"LIMIT ROCKET","release-group":{"id":"{{{Guid.NewGuid():D}}}"},
             "artist-credit":[{"artist":{"id":"{{{Guid.NewGuid():D}}}","name":"BURNOUT SYNDROMES"}}],
             "media":[{"position":1,"tracks":[
               {"position":1,"title":"One","length":123000,"recording":{"id":"{{{Guid.NewGuid():D}}}","title":"One"}},
               {"position":2,"title":"Two","length":124000,"recording":{"id":"{{{Guid.NewGuid():D}}}","title":"Two"}}
             ]}]}
            """);
    }
}
