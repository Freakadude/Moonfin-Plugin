using System.Collections.Concurrent;
using System.Globalization;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

/// <summary>
/// Keeps Jellyfin and Sonarr agreeing on which episodes are on disk, for episode requests.
/// Neither watches the other: a file Sonarr imports isn't in Jellyfin until it scans, and a file
/// deleted through Jellyfin still counts as downloaded in Sonarr until Sonarr rescans. This asks
/// each side to look again for one series at a time, and rescans Sonarr whenever Jellyfin deletes
/// an episode.
/// </summary>
public class SeriesResyncService : IHostedService
{
    private static readonly TimeSpan JellyfinScanCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SonarrRescanCooldown = TimeSpan.FromSeconds(30);

    // Deleting a season removes its episodes one by one, so Sonarr is asked once they've settled.
    private static readonly TimeSpan DeleteSettle = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<Guid, DateTime> _lastJellyfinScan = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastSonarrRescan = new();
    private readonly ConcurrentDictionary<Guid, long> _lastDelete = new();

    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly SeerrSessionService _sessionService;
    private readonly ILogger<SeriesResyncService> _logger;

    public SeriesResyncService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        SeerrSessionService sessionService,
        ILogger<SeriesResyncService> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _sessionService = sessionService;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved -= OnItemRemoved;
        return Task.CompletedTask;
    }

    /// <summary>Whether episode requests, and so this syncing, are turned on.</summary>
    internal static bool Enabled()
    {
        var config = MoonfinPlugin.Instance?.Configuration;
        return config?.EpisodeRequestsEnabled == true
            && config.SeerrEnabled
            && !string.IsNullOrEmpty(config.GetEffectiveSeerrUrl());
    }

    internal static SonarrSeriesKey KeyOf(Series series) =>
        new(PositiveInt(series.GetProviderId(MetadataProvider.Tvdb)), PositiveInt(series.GetProviderId(MetadataProvider.Tmdb)));

    /// <summary>
    /// Asks Jellyfin to scan the series' folder for new files, like "Scan for new and updated
    /// files" on the series in Jellyfin's own menu. At most once every couple of minutes per
    /// series. True when a scan was queued.
    /// </summary>
    public bool ScanJellyfin(Series series)
    {
        if (!Claim(_lastJellyfinScan, series.Id, JellyfinScanCooldown)) return false;

        var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.Default,
            ImageRefreshMode = MetadataRefreshMode.Default,
            ReplaceAllMetadata = false,
            ReplaceAllImages = false,
        };
        _providerManager.QueueRefresh(series.Id, options, RefreshPriority.High);
        _logger.LogInformation("Scanning {Series} in Jellyfin for new files", series.Name);
        return true;
    }

    /// <summary>
    /// Asks Sonarr to rescan the series on disk, so a deleted file stops counting as downloaded.
    /// At most once every 30 seconds per series. True when a rescan was started.
    /// </summary>
    public async Task<bool> RescanSonarrAsync(Series series, CancellationToken cancellationToken = default)
    {
        if (!Claim(_lastSonarrRescan, series.Id, SonarrRescanCooldown)) return false;

        var (send, _) = await _sessionService.GetSonarrSenderAsync(cancellationToken).ConfigureAwait(false);
        if (send == null) return false;

        var started = await SonarrEpisodes.StartRescanAsync(send, KeyOf(series)).ConfigureAwait(false);
        if (started) _logger.LogInformation("Rescanning {Series} in Sonarr", series.Name);
        return started;
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not Episode episode || !Enabled()) return;
        var seriesId = episode.SeriesId;
        if (seriesId == Guid.Empty) return;

        var stamp = DateTime.UtcNow.Ticks;
        _lastDelete[seriesId] = stamp;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DeleteSettle).ConfigureAwait(false);

                // A later deletion in the same series takes over the wait.
                if (!_lastDelete.TryGetValue(seriesId, out var latest) || latest != stamp) return;
                if (_libraryManager.GetItemById(seriesId) is not Series series) return;

                _logger.LogInformation("An episode of {Series} was deleted in Jellyfin", series.Name);
                await RescanSonarrAsync(series).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't ask Sonarr to rescan series {SeriesId} after a deletion", seriesId);
            }
        });
    }

    private static bool Claim(ConcurrentDictionary<Guid, DateTime> last, Guid id, TimeSpan cooldown)
    {
        var now = DateTime.UtcNow;
        if (last.TryGetValue(id, out var previous) && now - previous < cooldown) return false;
        last[id] = now;
        return true;
    }

    private static int? PositiveInt(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;
}
