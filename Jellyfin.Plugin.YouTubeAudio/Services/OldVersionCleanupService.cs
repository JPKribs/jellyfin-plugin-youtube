using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeAudio.Services;

/// <summary>
/// Removes the versions of this plugin that were installed as "YouTube Audio". Jellyfin deletes old versions by name, so
/// it leaves those, and would turn one on again once this plugin is uninstalled.
/// </summary>
public sealed class OldVersionCleanupService : IHostedService
{
    private readonly IPluginManager _pluginManager;
    private readonly ILogger<OldVersionCleanupService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OldVersionCleanupService"/> class.
    /// </summary>
    /// <param name="pluginManager">Jellyfin's plugin manager.</param>
    /// <param name="logger">The logger.</param>
    public OldVersionCleanupService(IPluginManager pluginManager, ILogger<OldVersionCleanupService> logger)
    {
        _pluginManager = pluginManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not { } current)
        {
            return Task.CompletedTask;
        }

        try
        {
            var old = _pluginManager.Plugins
                .Where(plugin => plugin.Id == current.Id && plugin.Version < current.Version && plugin.Manifest.Status == PluginStatus.Superseded)
                .ToList();
            foreach (var plugin in old)
            {
                if (_pluginManager.RemovePlugin(plugin))
                {
                    _logger.LogInformation("Removed version {Version}, which this one replaced", plugin.Version);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove the versions this one replaced");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
