using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moonfin.Calendar;

namespace Moonfin.Server.Services;

/// <summary>An episode Jellyfin has a file for, used to tell which of Sonarr's episodes the library already holds.</summary>
public sealed record LibraryEpisode(Guid Id, int? Season, int? Episode, int? EpisodeEnd, int? TvdbId);

/// <summary>The ids a Jellyfin series carries that Sonarr can be searched by.</summary>
public sealed record SonarrSeriesKey(int? TvdbId, int? TmdbId);

/// <summary>
/// Requests single episodes from Sonarr and reports where each episode of a season stands.
/// Only Sonarr's own state is used: nothing is stored here. A request rescans the series on disk
/// first, so an episode whose file was just deleted counts as missing even before Sonarr's own
/// scheduled scan. Only the episodes asked for are searched, never a whole season or series.
/// </summary>
public static class SonarrEpisodes
{
    /// <summary>Most episodes one request may name.</summary>
    public const int MaxRequestSize = 50;

    /// <summary>How long a request waits for Sonarr's disk rescan before giving up without searching.</summary>
    public static readonly TimeSpan DefaultRescanTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private static readonly string[] ActiveCommandStates = ["queued", "started"];

    // ---------------------------------------------------------------------------------------
    // Season status
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Every episode Sonarr lists for one season of the series, each with its state, and the
    /// Jellyfin item it matches when the library has it.
    /// </summary>
    public static async Task<ArrAnswer> ReadSeasonAsync(
        ArrSend send,
        SonarrSeriesKey key,
        int season,
        IReadOnlyList<LibraryEpisode> library,
        DateTime nowUtc)
    {
        var (series, error) = await ResolveSeriesAsync(send, key).ConfigureAwait(false);
        if (error != null) return error;
        if (series == null)
        {
            return Json(200, new JsonObject { ["inSonarr"] = false, ["episodes"] = new JsonArray() });
        }

        var seriesId = Int(series["id"])!.Value;
        var (episodes, episodesError) = await ReadArrayAsync(send, EpisodesPath(seriesId, season)).ConfigureAwait(false);
        if (episodes == null) return episodesError!;

        var (queue, queueError) = await ReadArrayAsync(send, QueuePath(seriesId)).ConfigureAwait(false);
        if (queue == null) return queueError!;

        // The command list only adds "searching". A Sonarr that won't list commands still has a
        // useful answer, so it's left out rather than failing the page.
        var (commands, _) = await ReadArrayAsync(send, "api/v3/command").ConfigureAwait(false);
        commands ??= new JsonArray();

        var queueByEpisode = QueueByEpisode(queue);
        var seriesSearch = ArrQueue.IsSearching(commands, isSonarr: true, seriesId);
        var episodeSearches = SearchedEpisodeIds(commands);

        var shaped = new JsonArray();
        foreach (var episode in episodes.OfType<JsonObject>().OrderBy(e => Int(e["episodeNumber"]) ?? 0))
        {
            if (Int(episode["id"]) is not int id) continue;

            queueByEpisode.TryGetValue(id, out var queued);
            var searching = seriesSearch || episodeSearches.Contains(id);
            var match = MatchLibrary(episode, library);

            var item = new JsonObject
            {
                ["id"] = id,
                ["seasonNumber"] = Int(episode["seasonNumber"]),
                ["episodeNumber"] = Int(episode["episodeNumber"]),
                ["title"] = Text(episode["title"]),
                ["overview"] = Text(episode["overview"]),
                ["airDateUtc"] = Text(episode["airDateUtc"]),
                ["monitored"] = Bool(episode["monitored"]) ?? false,
                ["hasFile"] = Bool(episode["hasFile"]) ?? false,
                ["state"] = State(episode, queued, searching, nowUtc),
            };

            if (match != null) item["jellyfinId"] = match.Id.ToString("N");
            if (ImageUrl(episode) is string image) item["imageUrl"] = image;
            if (queued != null)
            {
                if (Progress(queued) is int progress) item["progress"] = progress;
                if (QueueMessage(queued) is string message) item["message"] = message;
            }

            shaped.Add(item);
        }

        return Json(200, new JsonObject
        {
            ["inSonarr"] = true,
            ["sonarrSeriesId"] = seriesId,
            ["seriesMonitored"] = Bool(series["monitored"]) ?? false,
            ["rescanning"] = RescanCommandId(commands, seriesId) != null,
            ["episodes"] = shaped,
        });
    }

    // ---------------------------------------------------------------------------------------
    // Requests
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Rescans the series, then monitors and searches the episodes asked for that are still
    /// missing. Episodes already on disk, downloading, being searched or not aired yet are left
    /// alone and reported, so asking twice starts nothing new.
    /// </summary>
    public static async Task<ArrAnswer> RequestAsync(
        ArrSend send,
        SonarrSeriesKey key,
        IReadOnlyCollection<int> episodeIds,
        IReadOnlyList<LibraryEpisode> library,
        DateTime nowUtc,
        Func<TimeSpan, Task> delay,
        TimeSpan? rescanTimeout = null,
        Action<string>? log = null)
    {
        var ids = episodeIds.Distinct().ToList();
        if (ids.Count == 0) return Error(400, "noEpisodes", "No episodes were named.");
        if (ids.Count > MaxRequestSize) return Error(400, "tooManyEpisodes", $"At most {MaxRequestSize} episodes can be requested at once.");
        if (ids.Any(id => id <= 0)) return Error(400, "invalidEpisodeId", "Episode ids must be positive.");

        var (series, error) = await ResolveSeriesAsync(send, key).ConfigureAwait(false);
        if (error != null) return error;
        if (series == null) return Error(404, "notInSonarr", "Sonarr doesn't manage this series.");

        var seriesId = Int(series["id"])!.Value;

        // Every id has to be one of this series' episodes, so a request can't reach another show.
        var (before, beforeError) = await ReadArrayAsync(send, EpisodesPath(seriesId, null)).ConfigureAwait(false);
        if (before == null) return beforeError!;
        var known = before.OfType<JsonObject>().Select(e => Int(e["id"])).OfType<int>().ToHashSet();
        var foreign = ids.Where(id => !known.Contains(id)).ToList();
        if (foreign.Count > 0)
        {
            return Error(400, "episodeNotInSeries", "Some episodes don't belong to this series: " + string.Join(", ", foreign));
        }

        // Rescan the series on disk so a file deleted since Sonarr's last scan counts as missing.
        var rescan = await RescanAsync(send, seriesId, delay, rescanTimeout ?? DefaultRescanTimeout, log).ConfigureAwait(false);
        if (rescan != null) return rescan;

        var (episodes, episodesError) = await ReadArrayAsync(send, EpisodesPath(seriesId, null)).ConfigureAwait(false);
        if (episodes == null) return episodesError!;
        var (queue, queueError) = await ReadArrayAsync(send, QueuePath(seriesId)).ConfigureAwait(false);
        if (queue == null) return queueError!;
        var (commands, _) = await ReadArrayAsync(send, "api/v3/command").ConfigureAwait(false);
        commands ??= new JsonArray();

        var byId = episodes.OfType<JsonObject>()
            .Where(e => Int(e["id"]) is not null)
            .GroupBy(e => Int(e["id"])!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        var queueByEpisode = QueueByEpisode(queue);
        var searched = SearchedEpisodeIds(commands);

        var results = new JsonArray();
        var toSearch = new List<int>();
        var toMonitor = new List<int>();
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var episode))
            {
                // Gone between the two reads, such as a series refresh dropping it.
                results.Add(Outcome(id, "episodeNotFound"));
                continue;
            }

            string outcome;
            if (Bool(episode["hasFile"]) == true)
            {
                outcome = MatchLibrary(episode, library) != null ? "alreadyAvailable" : "onDiskWaitingForJellyfin";
            }
            else if (queueByEpisode.ContainsKey(id))
            {
                outcome = "alreadyDownloading";
            }
            else if (!HasAired(episode, nowUtc))
            {
                outcome = "notAired";
            }
            else if (searched.Contains(id))
            {
                outcome = "alreadySearching";
            }
            else
            {
                outcome = "searching";
                toSearch.Add(id);
                if (Bool(episode["monitored"]) != true) toMonitor.Add(id);
            }

            results.Add(Outcome(id, outcome));
        }

        int? commandId = null;
        if (toSearch.Count > 0)
        {
            if (toMonitor.Count > 0)
            {
                var monitor = await send(
                    HttpMethod.Put,
                    "api/v3/episode/monitor",
                    JsonSerializer.SerializeToUtf8Bytes(new { episodeIds = toMonitor, monitored = true })).ConfigureAwait(false);
                if (!monitor.Ok) return Failed(monitor, "monitorFailed", "Sonarr refused to monitor the episodes.");
            }

            var search = await send(
                HttpMethod.Post,
                "api/v3/command",
                JsonSerializer.SerializeToUtf8Bytes(new { name = "EpisodeSearch", episodeIds = toSearch })).ConfigureAwait(false);
            if (!search.Ok) return Failed(search, "searchFailed", "Sonarr refused to start the search.");
            commandId = Int(ParseObject(search.Body)?["id"]);

            log?.Invoke($"Sonarr series {seriesId}: monitored {toMonitor.Count} and searching {toSearch.Count} episode(s): {string.Join(", ", toSearch)}");
        }

        var answer = new JsonObject
        {
            ["sonarrSeriesId"] = seriesId,
            ["seriesMonitored"] = Bool(series["monitored"]) ?? false,
            ["searched"] = toSearch.Count,
            ["results"] = results,
        };
        if (commandId != null) answer["commandId"] = commandId;
        return Json(200, answer);
    }

    /// <summary>
    /// Starts a disk rescan of the series in Sonarr without waiting for it, so a file deleted
    /// outside Sonarr stops counting as on disk. Nothing is started when Sonarr doesn't have the
    /// series or a rescan of it is already running. True when one was started.
    /// </summary>
    public static async Task<bool> StartRescanAsync(ArrSend send, SonarrSeriesKey key)
    {
        var (series, error) = await ResolveSeriesAsync(send, key).ConfigureAwait(false);
        if (error != null || series == null) return false;
        var seriesId = Int(series["id"])!.Value;

        var (commands, _) = await ReadArrayAsync(send, "api/v3/command").ConfigureAwait(false);
        if (commands != null && RescanCommandId(commands, seriesId) != null) return false;

        var started = await send(
            HttpMethod.Post,
            "api/v3/command",
            JsonSerializer.SerializeToUtf8Bytes(new { name = "RescanSeries", seriesId })).ConfigureAwait(false);
        return started.Ok;
    }

    /// <summary>Runs a disk rescan of the series and waits for it. Null when it finished.</summary>
    private static async Task<ArrAnswer?> RescanAsync(ArrSend send, int seriesId, Func<TimeSpan, Task> delay, TimeSpan timeout, Action<string>? log)
    {
        // Join a rescan or refresh of this series that's already running instead of queueing another.
        var (commands, _) = await ReadArrayAsync(send, "api/v3/command").ConfigureAwait(false);
        var commandId = commands == null ? null : RescanCommandId(commands, seriesId);

        if (commandId == null)
        {
            var started = await send(
                HttpMethod.Post,
                "api/v3/command",
                JsonSerializer.SerializeToUtf8Bytes(new { name = "RescanSeries", seriesId })).ConfigureAwait(false);
            if (!started.Ok) return Failed(started, "rescanFailed", "Sonarr refused to rescan the series.");
            commandId = Int(ParseObject(started.Body)?["id"]);
            if (commandId == null) return Error(502, "rescanFailed", "Sonarr didn't say which rescan it started.");
        }

        var polls = (int)Math.Ceiling(timeout.TotalSeconds / PollInterval.TotalSeconds);
        for (var i = 0; i <= polls; i++)
        {
            var status = await send(HttpMethod.Get, "api/v3/command/" + commandId.Value.ToString(CultureInfo.InvariantCulture), null).ConfigureAwait(false);
            if (!status.Ok) return Failed(status, "rescanFailed", "Couldn't read the rescan's progress from Sonarr.");

            var state = Text(ParseObject(status.Body)?["status"]);
            if (string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase)) return null;
            if (state is not null && !ActiveCommandStates.Contains(state, StringComparer.OrdinalIgnoreCase))
            {
                return Error(502, "rescanFailed", "Sonarr's rescan of the series ended as " + state + ".");
            }

            if (i < polls) await delay(PollInterval).ConfigureAwait(false);
        }

        log?.Invoke($"Sonarr series {seriesId}: rescan {commandId} still running after {timeout.TotalSeconds}s, nothing searched");
        return Error(503, "rescanTimeout", "Sonarr is still updating its list of files. Nothing was searched; try again in a moment.");
    }

    // ---------------------------------------------------------------------------------------
    // Matching and state
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Finds the series in Sonarr by its TVDB id, then by its TMDB id. Null series with no error
    /// means Sonarr doesn't have it.
    /// </summary>
    internal static async Task<(JsonObject? Series, ArrAnswer? Error)> ResolveSeriesAsync(ArrSend send, SonarrSeriesKey key)
    {
        if (key.TvdbId is not > 0 && key.TmdbId is not > 0)
        {
            return (null, Error(400, "noProviderIds", "The series has no TVDB or TMDB id, so it can't be matched to Sonarr."));
        }

        if (key.TvdbId is int tvdb and > 0)
        {
            var (byTvdb, error) = await ReadArrayAsync(send, "api/v3/series?tvdbId=" + tvdb.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            if (byTvdb == null) return (null, error);
            // Sonarr filters by the query itself; the tvdbId check guards against one that ignores it.
            var found = byTvdb.OfType<JsonObject>().FirstOrDefault(s =>
                Int(s["id"]) > 0 && (Int(s["tvdbId"]) ?? tvdb) == tvdb);
            if (found != null) return (found, null);
        }

        if (key.TmdbId is int tmdb and > 0)
        {
            var (all, error) = await ReadArrayAsync(send, "api/v3/series").ConfigureAwait(false);
            if (all == null) return (null, error);
            var found = all.OfType<JsonObject>().FirstOrDefault(s => Int(s["id"]) > 0 && Int(s["tmdbId"]) == tmdb);
            if (found != null) return (found, null);
        }

        return (null, null);
    }

    /// <summary>
    /// The library episode that is this Sonarr episode: the same TVDB episode id, otherwise the same
    /// season and episode number. Numbers alone aren't trusted when both sides carry TVDB ids that
    /// differ, which is what a different episode order (TMDB against TVDB) looks like.
    /// </summary>
    internal static LibraryEpisode? MatchLibrary(JsonObject episode, IReadOnlyList<LibraryEpisode> library)
    {
        var tvdb = Int(episode["tvdbId"]);
        if (tvdb is > 0 && library.FirstOrDefault(l => l.TvdbId == tvdb) is { } byId)
        {
            return byId;
        }

        var season = Int(episode["seasonNumber"]);
        var number = Int(episode["episodeNumber"]);
        if (season == null || number == null) return null;

        return library.FirstOrDefault(l =>
            l.Season == season
            && l.Episode is int first
            && number >= first
            && number <= (l.EpisodeEnd ?? first)
            && (tvdb is not > 0 || l.TvdbId is not > 0 || l.TvdbId == tvdb));
    }

    internal static string State(JsonObject episode, JsonObject? queued, bool searching, DateTime nowUtc)
    {
        if (Bool(episode["hasFile"]) == true) return "available";
        if (queued != null) return QueueState(queued);
        if (!HasAired(episode, nowUtc)) return "notAired";
        if (searching) return "searching";
        return Bool(episode["monitored"]) == true ? "requested" : "missing";
    }

    internal static string QueueState(JsonObject queued)
    {
        var status = Text(queued["status"]);
        var trackedStatus = Text(queued["trackedDownloadStatus"]);
        var trackedState = Text(queued["trackedDownloadState"]);

        if (Is(status, "failed") || Is(trackedStatus, "error") || Is(trackedState, "failedPending") || Is(trackedState, "importBlocked"))
        {
            return "failed";
        }

        if (Is(trackedState, "importPending") || Is(trackedState, "importing") || Is(trackedState, "imported"))
        {
            return "importing";
        }

        return "downloading";
    }

    private static bool HasAired(JsonObject episode, DateTime nowUtc) =>
        DateTime.TryParse(Text(episode["airDateUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var aired)
        && aired <= nowUtc;

    private static int? Progress(JsonObject queued)
    {
        var size = Double(queued["size"]);
        var left = Double(queued["sizeleft"]);
        if (size is not > 0 || left == null) return null;
        return (int)Math.Clamp(Math.Round((size.Value - left.Value) / size.Value * 100), 0, 100);
    }

    private static string? QueueMessage(JsonObject queued)
    {
        var text = Text(queued["errorMessage"]);
        if (string.IsNullOrWhiteSpace(text) && queued["statusMessages"] is JsonArray messages)
        {
            text = messages.OfType<JsonObject>()
                .SelectMany(m => (m["messages"] as JsonArray ?? new JsonArray()).Select(Text))
                .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
        }

        return string.IsNullOrWhiteSpace(text) ? null : ArrQueue.RedactPaths(text);
    }

    private static string? ImageUrl(JsonObject episode)
    {
        if (episode["images"] is not JsonArray images) return null;
        var screenshot = images.OfType<JsonObject>().FirstOrDefault(i => Is(Text(i["coverType"]), "screenshot"));
        var url = Text(screenshot?["remoteUrl"]);
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? url
            : null;
    }

    private static Dictionary<int, JsonObject> QueueByEpisode(JsonArray queue)
    {
        var map = new Dictionary<int, JsonObject>();
        foreach (var record in queue.OfType<JsonObject>())
        {
            if (Int(record["episodeId"]) is int id && !map.ContainsKey(id)) map[id] = record;
        }

        return map;
    }

    /// <summary>Episodes named by an EpisodeSearch that is queued or running.</summary>
    internal static HashSet<int> SearchedEpisodeIds(JsonArray commands)
    {
        var ids = new HashSet<int>();
        foreach (var command in commands.OfType<JsonObject>())
        {
            if (!IsActive(command) || !Is(Text(command["name"]), "EpisodeSearch")) continue;
            if ((command["body"] as JsonObject)?["episodeIds"] is not JsonArray named) continue;
            foreach (var id in named.Select(Int).OfType<int>()) ids.Add(id);
        }

        return ids;
    }

    /// <summary>A queued or running rescan or refresh of the series, which also rescans its files.</summary>
    internal static int? RescanCommandId(JsonArray commands, int seriesId) =>
        commands.OfType<JsonObject>()
            .Where(c => IsActive(c)
                && (Is(Text(c["name"]), "RescanSeries") || Is(Text(c["name"]), "RefreshSeries"))
                && Int((c["body"] as JsonObject)?["seriesId"]) == seriesId)
            .Select(c => Int(c["id"]))
            .FirstOrDefault(id => id != null);

    private static bool IsActive(JsonObject command) =>
        Text(command["status"]) is string status && ActiveCommandStates.Contains(status, StringComparer.OrdinalIgnoreCase);

    private static string EpisodesPath(int seriesId, int? season) =>
        "api/v3/episode?seriesId=" + seriesId.ToString(CultureInfo.InvariantCulture)
        + (season == null ? string.Empty : "&seasonNumber=" + season.Value.ToString(CultureInfo.InvariantCulture) + "&includeImages=true");

    private static string QueuePath(int seriesId) =>
        "api/v3/queue/details?seriesId=" + seriesId.ToString(CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------------------------------
    // Reading our own answers
    // ---------------------------------------------------------------------------------------

    /// <summary>Whether a season answer lists an episode Sonarr has a file for but Jellyfin doesn't.</summary>
    public static bool HasFileJellyfinLacks(byte[]? seasonAnswer) =>
        (ParseObject(seasonAnswer)?["episodes"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Any(e => Bool(e["hasFile"]) == true && e["jellyfinId"] is null);

    /// <summary>Whether a request answer has this outcome for any episode.</summary>
    public static bool HasOutcome(byte[]? requestAnswer, string outcome) =>
        (ParseObject(requestAnswer)?["results"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Any(r => Is(Text(r["outcome"]), outcome));

    /// <summary>The answer with one more true or false field at its top level.</summary>
    public static ArrAnswer WithField(ArrAnswer answer, string name, bool value)
    {
        if (ParseObject(answer.Body) is not JsonObject body) return answer;
        body[name] = value;
        return Json(answer.StatusCode, body);
    }

    // ---------------------------------------------------------------------------------------
    // JSON helpers
    // ---------------------------------------------------------------------------------------

    private static async Task<(JsonArray? Items, ArrAnswer? Error)> ReadArrayAsync(ArrSend send, string path)
    {
        var answer = await send(HttpMethod.Get, path, null).ConfigureAwait(false);
        if (!answer.Ok) return (null, Failed(answer, "sonarrError", "Sonarr couldn't be read."));
        if (ParseNode(answer.Body) is JsonArray items) return (items, null);
        return (null, Error(502, "sonarrUnreadable", "Sonarr's answer couldn't be read."));
    }

    private static JsonObject Outcome(int id, string outcome) => new() { ["id"] = id, ["outcome"] = outcome };

    private static ArrAnswer Failed(ArrAnswer answer, string code, string message) =>
        answer.StatusCode == 0
            ? Error(502, "sonarrUnreachable", "Sonarr can't be reached.")
            : Error(502, code, message + " (Sonarr answered " + answer.StatusCode.ToString(CultureInfo.InvariantCulture) + ")");

    internal static ArrAnswer Error(int status, string code, string message) =>
        Json(status, new JsonObject { ["error"] = code, ["message"] = message });

    private static ArrAnswer Json(int status, JsonObject body) =>
        new(status, Encoding.UTF8.GetBytes(body.ToJsonString()));

    private static JsonNode? ParseNode(byte[]? body)
    {
        if (body == null || body.Length == 0) return null;
        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject? ParseObject(byte[]? body) => ParseNode(body) as JsonObject;

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static int? Int(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number)
            ? number
            : node is JsonValue raw && raw.TryGetValue<int>(out var direct) ? direct : null;

    private static double? Double(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number
            ? element.GetDouble()
            : node is JsonValue raw && raw.TryGetValue<double>(out var direct) ? direct : null;

    private static bool? Bool(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<JsonElement>(out var element)
            ? element.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : node is JsonValue raw && raw.TryGetValue<bool>(out var direct) ? direct : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<JsonElement>(out var element)
            ? element.ValueKind == JsonValueKind.String ? element.GetString() : null
            : node is JsonValue raw && raw.TryGetValue<string>(out var direct) ? direct : null;
}
