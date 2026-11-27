using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Moonfin.Calendar;
using Moonfin.Server.Services;
using Xunit;

namespace Moonfin.Server.Tests;

public class SonarrEpisodesTests
{
    private static readonly DateTime Now = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SonarrSeriesKey Key = new(TvdbId: 81189, TmdbId: 1396);
    private static readonly Func<TimeSpan, Task> NoWait = _ => Task.CompletedTask;

    private const string Series = """[{"id":5,"tvdbId":81189,"tmdbId":1396,"monitored":true}]""";

    // E1 on disk, E2 missing and unmonitored, E3 missing and monitored, E4 not aired yet.
    private const string SeasonOne = """
        [
          {"id":101,"seasonNumber":1,"episodeNumber":1,"tvdbId":9001,"title":"One","airDateUtc":"2026-01-01T02:00:00Z","monitored":true,"hasFile":true},
          {"id":102,"seasonNumber":1,"episodeNumber":2,"tvdbId":9002,"title":"Two","airDateUtc":"2026-01-08T02:00:00Z","monitored":false,"hasFile":false,
           "images":[{"coverType":"screenshot","remoteUrl":"https://artworks.thetvdb.com/e2.jpg"}]},
          {"id":103,"seasonNumber":1,"episodeNumber":3,"tvdbId":9003,"title":"Three","airDateUtc":"2026-01-15T02:00:00Z","monitored":true,"hasFile":false},
          {"id":104,"seasonNumber":1,"episodeNumber":4,"tvdbId":9004,"title":"Four","airDateUtc":"2027-01-01T02:00:00Z","monitored":true,"hasFile":false}
        ]
        """;

    private static readonly List<LibraryEpisode> Library =
        [new LibraryEpisode(Guid.Parse("11111111-1111-1111-1111-111111111111"), 1, 1, null, 9001)];

    // -------------------------------------------------------------------------------------
    // Season status
    // -------------------------------------------------------------------------------------

    [Fact]
    public async Task SeasonListsEveryEpisodeWithItsState()
    {
        var arr = SeasonArr(queue: """[{"episodeId":103,"status":"downloading","trackedDownloadState":"downloading","size":1000,"sizeleft":250}]""");

        var body = Json(await SonarrEpisodes.ReadSeasonAsync(arr.Send, Key, 1, Library, Now));

        Assert.True((bool?)body["inSonarr"]);
        Assert.Equal(5, (int?)body["sonarrSeriesId"]);
        var episodes = body["episodes"]!.AsArray();
        Assert.Equal(new string?[] { "available", "missing", "downloading", "notAired" }, episodes.Select(e => (string?)e!["state"]).ToArray());
        Assert.Equal("11111111111111111111111111111111", (string?)episodes[0]!["jellyfinId"]);
        Assert.Null(episodes[1]!["jellyfinId"]);
        Assert.Equal("https://artworks.thetvdb.com/e2.jpg", (string?)episodes[1]!["imageUrl"]);
        Assert.Equal(75, (int?)episodes[2]!["progress"]);
    }

    [Fact]
    public async Task MonitoredMissingEpisodeIsRequestedAndOneBeingSearchedIsSearching()
    {
        var arr = SeasonArr(commands: """[{"id":9,"name":"EpisodeSearch","status":"started","body":{"episodeIds":[102]}}]""");

        var episodes = Json(await SonarrEpisodes.ReadSeasonAsync(arr.Send, Key, 1, Library, Now))["episodes"]!.AsArray();

        Assert.Equal("searching", (string?)episodes[1]!["state"]);
        Assert.Equal("requested", (string?)episodes[2]!["state"]);
    }

    [Theory]
    [InlineData("""{"status":"completed","trackedDownloadState":"importPending","trackedDownloadStatus":"ok"}""", "importing")]
    [InlineData("""{"status":"completed","trackedDownloadState":"importBlocked","trackedDownloadStatus":"warning"}""", "failed")]
    [InlineData("""{"status":"failed","trackedDownloadState":"downloading"}""", "failed")]
    [InlineData("""{"status":"downloading","trackedDownloadState":"downloading","trackedDownloadStatus":"ok"}""", "downloading")]
    public void QueueRecordsMapToStates(string record, string expected)
    {
        Assert.Equal(expected, SonarrEpisodes.QueueState(JsonNode.Parse(record)!.AsObject()));
    }

    [Fact]
    public async Task ASeriesSonarrDoesNotHaveSaysSo()
    {
        var arr = new FakeArr().On("api/v3/series?tvdbId=81189", "[]").On("api/v3/series", "[]");

        var body = Json(await SonarrEpisodes.ReadSeasonAsync(arr.Send, Key, 1, Library, Now));

        Assert.False((bool?)body["inSonarr"]);
    }

    [Fact]
    public async Task TheSeriesIsFoundByTmdbIdWhenTvdbFindsNothing()
    {
        var arr = SeasonArr().On("api/v3/series?tvdbId=81189", "[]").On("api/v3/series", Series);

        var body = Json(await SonarrEpisodes.ReadSeasonAsync(arr.Send, Key, 1, Library, Now));

        Assert.True((bool?)body["inSonarr"]);
    }

    [Fact]
    public async Task ASeriesWithoutProviderIdsIsRefused()
    {
        var answer = await SonarrEpisodes.ReadSeasonAsync(new FakeArr().Send, new SonarrSeriesKey(null, null), 1, Library, Now);

        Assert.Equal(400, answer.StatusCode);
        Assert.Equal("noProviderIds", (string?)Json(answer)["error"]);
    }

    [Fact]
    public async Task AnUnreachableSonarrIsA502()
    {
        var answer = await SonarrEpisodes.ReadSeasonAsync((_, _, _) => Task.FromResult(ArrAnswer.Unreachable), Key, 1, Library, Now);

        Assert.Equal(502, answer.StatusCode);
        Assert.Equal("sonarrUnreachable", (string?)Json(answer)["error"]);
    }

    // -------------------------------------------------------------------------------------
    // Library matching
    // -------------------------------------------------------------------------------------

    [Fact]
    public void MatchingPrefersTheTvdbEpisodeIdOverNumbers()
    {
        // Jellyfin files this episode as S01E05 (TMDB order) while Sonarr says S01E02.
        var library = new List<LibraryEpisode> { new(Guid.NewGuid(), 1, 5, null, 9002) };
        var episode = JsonNode.Parse("""{"seasonNumber":1,"episodeNumber":2,"tvdbId":9002}""")!.AsObject();

        Assert.Same(library[0], SonarrEpisodes.MatchLibrary(episode, library));
    }

    [Fact]
    public void NumbersDoNotMatchWhenTheTvdbIdsDisagree()
    {
        var library = new List<LibraryEpisode> { new(Guid.NewGuid(), 1, 2, null, 7777) };
        var episode = JsonNode.Parse("""{"seasonNumber":1,"episodeNumber":2,"tvdbId":9002}""")!.AsObject();

        Assert.Null(SonarrEpisodes.MatchLibrary(episode, library));
    }

    [Fact]
    public void AMultiEpisodeFileCoversEveryEpisodeInItsRange()
    {
        var library = new List<LibraryEpisode> { new(Guid.NewGuid(), 1, 2, 3, null) };
        var episode = JsonNode.Parse("""{"seasonNumber":1,"episodeNumber":3}""")!.AsObject();

        Assert.Same(library[0], SonarrEpisodes.MatchLibrary(episode, library));
    }

    // -------------------------------------------------------------------------------------
    // Requests
    // -------------------------------------------------------------------------------------

    [Fact]
    public async Task ARequestRescansThenMonitorsAndSearchesOnlyThatEpisode()
    {
        var arr = RequestArr();

        var answer = await SonarrEpisodes.RequestAsync(arr.Send, Key, [102], Library, Now, NoWait);

        Assert.Equal(200, answer.StatusCode);
        var body = Json(answer);
        Assert.Equal(1, (int?)body["searched"]);
        Assert.Equal(77, (int?)body["commandId"]);
        Assert.Equal("searching", (string?)body["results"]![0]!["outcome"]);

        var writes = arr.Requested.Where(r => !r.StartsWith("api/", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "POST api/v3/command", "PUT api/v3/episode/monitor", "POST api/v3/command" }, writes);
        Assert.Contains("\"name\":\"RescanSeries\"", arr.Bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"seriesId\":5", arr.Bodies[0], StringComparison.Ordinal);
        Assert.Equal("""{"episodeIds":[102],"monitored":true}""", arr.Bodies[1]);
        Assert.Equal("""{"name":"EpisodeSearch","episodeIds":[102]}""", arr.Bodies[2]);

        // The rescan finished before the episodes were read again.
        Assert.True(arr.Requested.IndexOf("api/v3/command/50") < arr.Requested.LastIndexOf("api/v3/episode?seriesId=5"));
    }

    [Fact]
    public async Task AMonitoredEpisodeIsSearchedWithoutChangingItsMonitoring()
    {
        var arr = RequestArr();

        await SonarrEpisodes.RequestAsync(arr.Send, Key, [103], Library, Now, NoWait);

        Assert.DoesNotContain("PUT api/v3/episode/monitor", arr.Requested);
        Assert.Equal("""{"name":"EpisodeSearch","episodeIds":[103]}""", arr.Bodies.Last());
    }

    [Fact]
    public async Task SeveralEpisodesGoInOneSearch()
    {
        var arr = RequestArr();

        var body = Json(await SonarrEpisodes.RequestAsync(arr.Send, Key, [102, 103], Library, Now, NoWait));

        Assert.Equal(2, (int?)body["searched"]);
        Assert.Equal("""{"name":"EpisodeSearch","episodeIds":[102,103]}""", arr.Bodies.Last());
        Assert.Equal("""{"episodeIds":[102],"monitored":true}""", arr.Bodies[1]);
    }

    [Fact]
    public async Task EpisodesAlreadyHandledAreReportedAndNotSearched()
    {
        var arr = RequestArr(
            queue: """[{"episodeId":103,"status":"downloading"}]""",
            commands: """[{"id":9,"name":"EpisodeSearch","status":"queued","body":{"episodeIds":[102]}}]""");

        var body = Json(await SonarrEpisodes.RequestAsync(arr.Send, Key, [101, 102, 103, 104], Library, Now, NoWait));

        Assert.Equal(0, (int?)body["searched"]);
        Assert.Equal(
            new string?[] { "alreadyAvailable", "alreadySearching", "alreadyDownloading", "notAired" },
            body["results"]!.AsArray().Select(r => (string?)r!["outcome"]).ToArray());
        Assert.DoesNotContain(arr.Bodies, b => b.Contains("EpisodeSearch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFileJellyfinHasNotScannedYetIsReportedAsSuch()
    {
        var arr = RequestArr();

        var body = Json(await SonarrEpisodes.RequestAsync(arr.Send, Key, [101], library: [], Now, NoWait));

        Assert.Equal("onDiskWaitingForJellyfin", (string?)body["results"]![0]!["outcome"]);
    }

    [Fact]
    public async Task AnEpisodeThatTheRescanFoundMissingIsSearched()
    {
        // Before the rescan Sonarr still thinks E1 is on disk; after it, the file is gone.
        var afterRescan = SeasonOne.Replace("\"monitored\":true,\"hasFile\":true", "\"monitored\":true,\"hasFile\":false", StringComparison.Ordinal);
        var arr = RequestArr().OnSequence("api/v3/episode?seriesId=5", SeasonOne, afterRescan);

        var body = Json(await SonarrEpisodes.RequestAsync(arr.Send, Key, [101], Library, Now, NoWait));

        Assert.Equal("searching", (string?)body["results"]![0]!["outcome"]);
        Assert.Equal("""{"name":"EpisodeSearch","episodeIds":[101]}""", arr.Bodies.Last());
    }

    [Fact]
    public async Task ARescanAlreadyRunningIsJoinedInsteadOfStartingAnother()
    {
        var arr = RequestArr(commands: """[{"id":60,"name":"RefreshSeries","status":"started","body":{"seriesId":5}}]""")
            .OnSequence("api/v3/command/60", """{"id":60,"status":"started"}""", """{"id":60,"status":"completed"}""");

        await SonarrEpisodes.RequestAsync(arr.Send, Key, [102], Library, Now, NoWait);

        Assert.DoesNotContain(arr.Bodies, b => b.Contains("RescanSeries", StringComparison.Ordinal));
        Assert.Equal(2, arr.Requested.Count(r => r == "api/v3/command/60"));
    }

    [Fact]
    public async Task ARescanThatDoesNotFinishInTimeSearchesNothing()
    {
        var arr = RequestArr().On("api/v3/command/50", """{"id":50,"status":"started"}""");
        var waits = 0;

        var answer = await SonarrEpisodes.RequestAsync(arr.Send, Key, [102], Library, Now, _ => { waits++; return Task.CompletedTask; }, TimeSpan.FromSeconds(5));

        Assert.Equal(503, answer.StatusCode);
        Assert.Equal("rescanTimeout", (string?)Json(answer)["error"]);
        Assert.Equal(5, waits);
        Assert.DoesNotContain(arr.Bodies, b => b.Contains("EpisodeSearch", StringComparison.Ordinal));
        Assert.DoesNotContain("PUT api/v3/episode/monitor", arr.Requested);
    }

    [Fact]
    public async Task AFailedRescanSearchesNothing()
    {
        var arr = RequestArr().On("api/v3/command/50", """{"id":50,"status":"failed"}""");

        var answer = await SonarrEpisodes.RequestAsync(arr.Send, Key, [102], Library, Now, NoWait);

        Assert.Equal(502, answer.StatusCode);
        Assert.DoesNotContain(arr.Bodies, b => b.Contains("EpisodeSearch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEpisodeFromAnotherSeriesIsRefusedBeforeAnythingIsChanged()
    {
        var arr = RequestArr();

        var answer = await SonarrEpisodes.RequestAsync(arr.Send, Key, [102, 999], Library, Now, NoWait);

        Assert.Equal(400, answer.StatusCode);
        Assert.Equal("episodeNotInSeries", (string?)Json(answer)["error"]);
        Assert.Empty(arr.Bodies);
    }

    [Fact]
    public async Task AFileOnlySonarrHasIsSpottedForALibraryScan()
    {
        var onDiskOnly = await SonarrEpisodes.ReadSeasonAsync(SeasonArr().Send, Key, 1, library: [], Now);
        var inLibrary = await SonarrEpisodes.ReadSeasonAsync(SeasonArr().Send, Key, 1, Library, Now);

        Assert.True(SonarrEpisodes.HasFileJellyfinLacks(onDiskOnly.Body));
        Assert.False(SonarrEpisodes.HasFileJellyfinLacks(inLibrary.Body));
    }

    [Fact]
    public async Task ARequestOutcomeCanBeFoundAndAFieldAdded()
    {
        var answer = await SonarrEpisodes.RequestAsync(RequestArr().Send, Key, [101], library: [], Now, NoWait);

        Assert.True(SonarrEpisodes.HasOutcome(answer.Body, "onDiskWaitingForJellyfin"));
        Assert.False(SonarrEpisodes.HasOutcome(answer.Body, "searching"));
        var marked = SonarrEpisodes.WithField(answer, "libraryRefreshQueued", true);
        Assert.Equal(200, marked.StatusCode);
        Assert.True((bool?)Json(marked)["libraryRefreshQueued"]);
        Assert.Equal("onDiskWaitingForJellyfin", (string?)Json(marked)["results"]![0]!["outcome"]);
    }

    [Fact]
    public async Task AStartedRescanDoesNotWaitForSonarr()
    {
        var arr = RequestArr();

        Assert.True(await SonarrEpisodes.StartRescanAsync(arr.Send, Key));

        Assert.Single(arr.Bodies);
        Assert.Contains("\"name\":\"RescanSeries\"", arr.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("api/v3/command/50", arr.Requested);
    }

    [Fact]
    public async Task NoRescanIsStartedWhileOneIsRunning()
    {
        var arr = RequestArr(commands: """[{"id":60,"name":"RescanSeries","status":"started","body":{"seriesId":5}}]""");

        Assert.False(await SonarrEpisodes.StartRescanAsync(arr.Send, Key));
        Assert.Empty(arr.Bodies);
    }

    [Fact]
    public async Task NoRescanIsStartedForASeriesSonarrDoesNotHave()
    {
        var arr = new FakeArr().On("api/v3/series?tvdbId=81189", "[]").On("api/v3/series", "[]");

        Assert.False(await SonarrEpisodes.StartRescanAsync(arr.Send, Key));
        Assert.Empty(arr.Bodies);
    }

    [Fact]
    public async Task ARequestForASeriesSonarrDoesNotHaveIs404()
    {
        var arr = new FakeArr().On("api/v3/series?tvdbId=81189", "[]").On("api/v3/series", "[]");

        var answer = await SonarrEpisodes.RequestAsync(arr.Send, Key, [102], Library, Now, NoWait);

        Assert.Equal(404, answer.StatusCode);
        Assert.Empty(arr.Bodies);
    }

    [Theory]
    [InlineData(new int[0], "noEpisodes")]
    [InlineData(new[] { 0 }, "invalidEpisodeId")]
    public async Task BadEpisodeListsAreRefused(int[] ids, string error)
    {
        var answer = await SonarrEpisodes.RequestAsync(new FakeArr().Send, Key, ids, Library, Now, NoWait);

        Assert.Equal(400, answer.StatusCode);
        Assert.Equal(error, (string?)Json(answer)["error"]);
    }

    [Fact]
    public async Task TooManyEpisodesAreRefused()
    {
        var ids = Enumerable.Range(1, SonarrEpisodes.MaxRequestSize + 1).ToArray();

        var answer = await SonarrEpisodes.RequestAsync(new FakeArr().Send, Key, ids, Library, Now, NoWait);

        Assert.Equal("tooManyEpisodes", (string?)Json(answer)["error"]);
    }

    // -------------------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------------------

    private static FakeArr SeasonArr(string queue = "[]", string commands = "[]") =>
        new FakeArr()
            .On("api/v3/series?tvdbId=81189", Series)
            .On("api/v3/episode?seriesId=5&seasonNumber=1&includeImages=true", SeasonOne)
            .On("api/v3/queue/details?seriesId=5", queue)
            .On("api/v3/command", commands);

    private static FakeArr RequestArr(string queue = "[]", string commands = "[]") =>
        new FakeArr()
            .On("api/v3/series?tvdbId=81189", Series)
            .On("api/v3/episode?seriesId=5", SeasonOne)
            .On("api/v3/queue/details?seriesId=5", queue)
            .On("api/v3/command", commands)
            .On("api/v3/command", """{"id":50,"name":"RescanSeries","status":"queued"}""", HttpMethod.Post)
            .OnSequence("api/v3/command/50", """{"id":50,"status":"queued"}""", """{"id":50,"status":"completed"}""")
            .On("api/v3/episode/monitor", "[]", HttpMethod.Put)
            .OnPostBody("api/v3/command", "EpisodeSearch", """{"id":77,"name":"EpisodeSearch","status":"queued"}""");

    private static JsonObject Json(ArrAnswer answer) =>
        JsonNode.Parse(Encoding.UTF8.GetString(answer.Body!))!.AsObject();

    private sealed class FakeArr
    {
        private readonly Dictionary<string, Queue<string>> _answers = new();
        private readonly Dictionary<string, string> _postByName = new();

        public List<string> Requested { get; } = new();

        public List<string> Bodies { get; } = new();

        public FakeArr On(string path, string body, HttpMethod? method = null)
        {
            _answers[(method ?? HttpMethod.Get).Method + " " + path] = new Queue<string>([body]);
            return this;
        }

        /// <summary>Answers in turn; the last answer repeats.</summary>
        public FakeArr OnSequence(string path, params string[] bodies)
        {
            _answers["GET " + path] = new Queue<string>(bodies);
            return this;
        }

        /// <summary>A POST whose body names this command gets its own answer.</summary>
        public FakeArr OnPostBody(string path, string commandName, string body)
        {
            _postByName[path + "|" + commandName] = body;
            return this;
        }

        public Task<ArrAnswer> Send(HttpMethod method, string path, byte[]? body)
        {
            var key = method.Method + " " + path;
            Requested.Add(method == HttpMethod.Get ? path : key);
            var text = body == null ? null : Encoding.UTF8.GetString(body);
            if (text != null) Bodies.Add(text);

            if (method == HttpMethod.Post && text != null)
            {
                var name = (string?)JsonNode.Parse(text)?["name"];
                if (name != null && _postByName.TryGetValue(path + "|" + name, out var special))
                {
                    return Task.FromResult(new ArrAnswer(201, Encoding.UTF8.GetBytes(special)));
                }
            }

            if (!_answers.TryGetValue(key, out var queue)) return Task.FromResult(new ArrAnswer(404, Encoding.UTF8.GetBytes("{}")));
            var answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            return Task.FromResult(new ArrAnswer(200, Encoding.UTF8.GetBytes(answer)));
        }
    }
}
