using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Mime;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moonfin.Calendar;
using Moonfin.Server.Services;

namespace Moonfin.Server.Api;

/// <summary>
/// Single-episode requests straight to Sonarr, for Jellyfin admins. Sonarr is reached through the
/// server Seerr has set up, so its API key never leaves this server. The series is always named by
/// its Jellyfin id and matched to Sonarr here, so a client can't point a request at another show.
/// </summary>
[ApiController]
[Route("Moonfin/Sonarr/Episodes")]
[Authorize(Policy = "RequiresElevation")]
[Produces(MediaTypeNames.Application.Json)]
public class EpisodeRequestController : ControllerBase
{
    // How long after asking Jellyfin to rescan a series it's asked again, at most.
    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<Guid, DateTime> LastRefresh = new();

    private readonly SeerrSessionService _sessionService;
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<EpisodeRequestController> _logger;

    public EpisodeRequestController(
        SeerrSessionService sessionService,
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        ILogger<EpisodeRequestController> logger)
    {
        _sessionService = sessionService;
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <summary>
    /// Every episode Sonarr lists for one season of a Jellyfin series, with its state
    /// (available, downloading, importing, failed, requested, missing, notAired, searching) and
    /// the Jellyfin episode it matches when the library has it.
    /// </summary>
    /// <param name="seriesId">The Jellyfin series id.</param>
    /// <param name="season">The season number.</param>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSeason([FromQuery] Guid seriesId, [FromQuery] int season)
    {
        if (Unavailable() is { } off) return off;
        if (season < 0) return BadRequest(new { error = "invalidSeason", message = "The season number can't be negative." });
        if (FindSeries(seriesId) is not Series series) return NotFound(new { error = "seriesNotFound", message = "There's no such series in the library." });

        var (send, error) = await _sessionService.GetSonarrSenderAsync(HttpContext.RequestAborted);
        if (send == null) return SonarrUnavailable(error);

        var answer = await SonarrEpisodes.ReadSeasonAsync(send, KeyOf(series), season, LibraryEpisodes(series), DateTime.UtcNow);
        if (answer.Ok && SonarrEpisodes.HasFileJellyfinLacks(answer.Body))
        {
            answer = SonarrEpisodes.WithField(answer, "libraryRefreshQueued", RefreshSeriesFiles(series));
        }

        return Answer(answer);
    }

    /// <summary>
    /// Rescans the series in Sonarr, then monitors and searches only the named episodes that are
    /// still missing. Repeating a request starts nothing new for episodes already on their way.
    /// </summary>
    [HttpPost("Request")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> RequestEpisodes([FromBody] EpisodeRequestBody? body)
    {
        if (Unavailable() is { } off) return off;
        if (body?.SeriesId is not Guid seriesId || body.SonarrEpisodeIds is not { Count: > 0 } ids)
        {
            return BadRequest(new { error = "invalidRequest", message = "seriesId and sonarrEpisodeIds are required." });
        }

        if (FindSeries(seriesId) is not Series series) return NotFound(new { error = "seriesNotFound", message = "There's no such series in the library." });

        var (send, error) = await _sessionService.GetSonarrSenderAsync(HttpContext.RequestAborted);
        if (send == null) return SonarrUnavailable(error);

        _logger.LogInformation(
            "Episode request for {Series} ({SeriesId}): Sonarr episodes {Episodes}",
            series.Name,
            seriesId,
            string.Join(", ", ids.Select(id => id.ToString(CultureInfo.InvariantCulture))));

        var answer = await SonarrEpisodes.RequestAsync(
            send,
            KeyOf(series),
            ids,
            LibraryEpisodes(series),
            DateTime.UtcNow,
            delay => Task.Delay(delay, HttpContext.RequestAborted),
            log: message => _logger.LogInformation("{Message}", message));

        if (answer.StatusCode >= 400)
        {
            _logger.LogWarning("Episode request for {SeriesId} failed with {Status}", seriesId, answer.StatusCode);
        }
        else if (SonarrEpisodes.HasOutcome(answer.Body, "onDiskWaitingForJellyfin"))
        {
            answer = SonarrEpisodes.WithField(answer, "libraryRefreshQueued", RefreshSeriesFiles(series));
        }

        return Answer(answer);
    }

    /// <summary>
    /// Asks Jellyfin to scan the series' folder for new files, like "Scan for new and updated
    /// files" on the series in Jellyfin's own menu. Only this series is scanned, and at most once
    /// every couple of minutes. True when a scan was queued.
    /// </summary>
    private bool RefreshSeriesFiles(Series series)
    {
        var now = DateTime.UtcNow;
        if (LastRefresh.TryGetValue(series.Id, out var last) && now - last < RefreshCooldown)
        {
            return false;
        }

        LastRefresh[series.Id] = now;
        var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.Default,
            ImageRefreshMode = MetadataRefreshMode.Default,
            ReplaceAllMetadata = false,
            ReplaceAllImages = false,
        };
        _providerManager.QueueRefresh(series.Id, options, RefreshPriority.High);
        _logger.LogInformation("Sonarr has a file Jellyfin lacks for {Series}; scanning the series for new files", series.Name);
        return true;
    }

    private IActionResult? Unavailable()
    {
        var config = MoonfinPlugin.Instance?.Configuration;
        if (config?.EpisodeRequestsEnabled != true)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "disabled", message = "Episode requests are turned off in Moonbase." });
        }

        if (config.SeerrEnabled != true || string.IsNullOrEmpty(config.GetEffectiveSeerrUrl()))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "seerrDisabled", message = "Episode requests need the Seerr integration, which is where Sonarr is set up." });
        }

        return null;
    }

    /// <summary>The series an id names. A season's or an episode's id is taken to mean its series.</summary>
    private Series? FindSeries(Guid id) =>
        id == Guid.Empty
            ? null
            : _libraryManager.GetItemById(id) switch
            {
                Series series => series,
                Season season => season.Series,
                Episode episode => episode.Series,
                _ => null
            };

    private static SonarrSeriesKey KeyOf(Series series) =>
        new(PositiveInt(series.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tvdb)), PositiveInt(series.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tmdb)));

    /// <summary>The series' episodes that have a file in Jellyfin, across every season.</summary>
    private List<LibraryEpisode> LibraryEpisodes(Series series)
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = [series.Id],
            IsVirtualItem = false,
            Recursive = true,
            EnableTotalRecordCount = false
        };

        return _libraryManager.GetItemsResult(query).Items
            .OfType<Episode>()
            .Select(e => new LibraryEpisode(
                e.Id,
                e.ParentIndexNumber,
                e.IndexNumber,
                e.IndexNumberEnd,
                PositiveInt(e.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tvdb))))
            .ToList();
    }

    private static int? PositiveInt(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;

    private IActionResult SonarrUnavailable(SeerrProxyResponse? error) =>
        StatusCode(
            error?.StatusCode is int status and >= 400 ? status : StatusCodes.Status503ServiceUnavailable,
            new { error = "sonarrUnavailable", message = "Sonarr can't be reached through Seerr. Check that Seerr has a Sonarr server and an admin has signed in to Seerr from Moonfin." });

    private IActionResult Answer(ArrAnswer answer)
    {
        Response.StatusCode = answer.StatusCode;
        return answer.Body == null ? new EmptyResult() : File(answer.Body, MediaTypeNames.Application.Json);
    }
}

/// <summary>Body of an episode request.</summary>
public class EpisodeRequestBody
{
    /// <summary>The Jellyfin series id.</summary>
    public Guid? SeriesId { get; set; }

    /// <summary>The Sonarr episode ids to request, as the season list returned them.</summary>
    public List<int>? SonarrEpisodeIds { get; set; }
}
