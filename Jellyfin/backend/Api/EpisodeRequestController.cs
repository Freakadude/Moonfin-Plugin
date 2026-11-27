using System.Globalization;
using System.Net.Mime;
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
    private readonly SeerrSessionService _sessionService;
    private readonly ILibraryManager _libraryManager;
    private readonly SeriesResyncService _resync;
    private readonly ILogger<EpisodeRequestController> _logger;

    public EpisodeRequestController(
        SeerrSessionService sessionService,
        ILibraryManager libraryManager,
        SeriesResyncService resync,
        ILogger<EpisodeRequestController> logger)
    {
        _sessionService = sessionService;
        _libraryManager = libraryManager;
        _resync = resync;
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
            // Either Sonarr imported a file Jellyfin hasn't scanned yet, or the file was deleted
            // and Sonarr hasn't noticed. Both sides look again, and the next status says which.
            answer = SonarrEpisodes.WithField(answer, "libraryRefreshQueued", _resync.ScanJellyfin(series));
            answer = SonarrEpisodes.WithField(answer, "sonarrRescanQueued", await _resync.RescanSonarrAsync(series, HttpContext.RequestAborted));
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
            answer = SonarrEpisodes.WithField(answer, "libraryRefreshQueued", _resync.ScanJellyfin(series));
        }

        return Answer(answer);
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

    private static SonarrSeriesKey KeyOf(Series series) => SeriesResyncService.KeyOf(series);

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
