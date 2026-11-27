using MediaBrowser.Controller;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

/// <summary>
/// Housekeeping for the personal episode-requests build, which follows upstream releases on its
/// own. It tells admins in Moonfin when a new version of the plugin started, and restarts
/// Jellyfin at night when an installed plugin update is waiting for one, as long as nobody is
/// watching anything.
/// </summary>
public class EpisodeRequestsMaintenanceService : IHostedService, IDisposable
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan NoticeLasts = TimeSpan.FromDays(7);

    private readonly IServerApplicationHost _appHost;
    private readonly ISystemManager _systemManager;
    private readonly ISessionManager _sessionManager;
    private readonly MoonfinSettingsService _settings;
    private readonly ILogger<EpisodeRequestsMaintenanceService> _logger;
    private Timer? _timer;

    public EpisodeRequestsMaintenanceService(
        IServerApplicationHost appHost,
        ISystemManager systemManager,
        ISessionManager sessionManager,
        MoonfinSettingsService settings,
        ILogger<EpisodeRequestsMaintenanceService> logger)
    {
        _appHost = appHost;
        _systemManager = systemManager;
        _sessionManager = sessionManager;
        _settings = settings;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            AnnounceNewVersion();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't post the Moonbase update notice");
        }

        _timer = new Timer(_ => CheckRestart(), null, CheckEvery, CheckEvery);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The upstream version a build of this fork is based on. The fork numbers its builds
    /// MAJOR.MINOR.(PATCH*100+90).N, so 3.2.190.7 is upstream 3.2.1. Null for any other number.
    /// </summary>
    internal static string? UpstreamVersionOf(Version version) =>
        version.Build >= 90 && (version.Build - 90) % 100 == 0
            ? $"{version.Major}.{version.Minor}.{(version.Build - 90) / 100}"
            : null;

    private void AnnounceNewVersion()
    {
        var plugin = MoonfinPlugin.Instance;
        if (plugin == null) return;

        var config = plugin.Configuration;
        var running = plugin.Version.ToString();
        if (string.Equals(config.EpisodeRequestsLastVersion, running, StringComparison.Ordinal)) return;

        var firstRun = string.IsNullOrEmpty(config.EpisodeRequestsLastVersion);
        config.EpisodeRequestsLastVersion = running;

        // The very first start of this code is the install itself, which needs no notice.
        if (!firstRun)
        {
            var upstream = UpstreamVersionOf(plugin.Version);
            var now = DateTime.UtcNow;
            var message = new ServerMessage
            {
                Id = "moonbase-updated-" + running,
                Title = "Moonbase updated",
                Body = upstream == null
                    ? $"Moonbase {running} is now running, with your episode requests."
                    : $"Moonbase {running} is now running: the official Moonbase {upstream} plus your episode requests.",
                Color = ServerMessage.ColorBlue,
                Delivery = ServerMessage.DeliveryInbox,
                Audience = ServerMessage.AudienceAdmins,
                StartUtc = now,
                EndUtc = now + NoticeLasts,
                CreatedUtc = now,
            };
            message.Sanitize();
            config.Messages.RemoveAll(m => m.Id.StartsWith("moonbase-updated-", StringComparison.Ordinal));
            config.Messages.Insert(0, message);
            ServerMessage.Prune(config.Messages);
            _logger.LogInformation("Moonbase {Version} started; told admins in Moonfin", running);
        }

        plugin.SaveConfiguration();
        if (!firstRun) _settings.BroadcastSystemEvent("messagesChanged");
    }

    private void CheckRestart()
    {
        try
        {
            var config = MoonfinPlugin.Instance?.Configuration;
            if (config?.NightlyRestartForUpdates != true || !_appHost.HasPendingRestart) return;

            var hour = Math.Clamp(config.NightlyRestartHour, 0, 23);
            var now = DateTime.Now;
            if (now.Hour != hour) return;

            if (_sessionManager.Sessions.Any(s => s.NowPlayingItem != null))
            {
                _logger.LogInformation("A Jellyfin restart is waiting, but someone is watching; trying again later");
                return;
            }

            _logger.LogInformation("Restarting Jellyfin to finish installing a plugin update, as set in Moonbase");
            _systemManager.Restart();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't check for a waiting Jellyfin restart");
        }
    }
}
