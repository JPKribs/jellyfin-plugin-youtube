using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeAudio.Services;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.YouTubeAudio.Tests;

/// <summary>
/// Tests for removing the versions installed under the plugin's old name.
/// </summary>
[Collection("Plugin")]
public sealed class OldVersionCleanupTests
{
    /// <summary>
    /// Only replaced versions of this plugin are removed.
    /// True: the superseded one goes, and the running one, a newer one, and other plugins stay.
    /// False: uninstalling brings an old version back, or a plugin that is in use is deleted.
    /// </summary>
    [Fact]
    public async Task Start_RemovesOnlyReplacedVersions()
    {
        using var fx = new ServiceFixture();
        fx.Plugin.SetAttributes("/plugins/now/plugin.dll", "/plugins/now", new Version(1, 0, 0, 0));
        var old = Version(fx.Plugin.Id, "0.0.0.1", PluginStatus.Superseded);
        var manager = Substitute.For<IPluginManager>();
        manager.Plugins.Returns(new List<LocalPlugin>
        {
            old,
            Version(fx.Plugin.Id, "0.0.0.2", PluginStatus.Active),
            Version(fx.Plugin.Id, "999.0.0.0", PluginStatus.Superseded),
            Version(Guid.NewGuid(), "0.0.0.1", PluginStatus.Superseded)
        });

        await new OldVersionCleanupService(manager, NullLogger<OldVersionCleanupService>.Instance).StartAsync(CancellationToken.None);

        manager.Received(1).RemovePlugin(old);
        manager.ReceivedWithAnyArgs(1).RemovePlugin(old);
    }

    private static LocalPlugin Version(Guid id, string version, PluginStatus status)
        => new("/plugins/" + version, true, new PluginManifest { Id = id, Name = "YouTube Audio", Version = version, Status = status });
}
