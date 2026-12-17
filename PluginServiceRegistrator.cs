using Jellyfin.Plugin.SubtitleCat.Providers;
using Jellyfin.Plugin.SubtitleCat.Util;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Subtitles;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SubtitleCat
{
    /// <summary>
    /// Registers <see cref="ThunderSubtitleProvider"/> and <see cref="SubtitleCatProvider"/>
    /// with Jellyfin's DI container, sharing a single <see cref="RecentDownloadTracker"/>
    /// so both sources coordinate duplicate-download protection.
    /// </summary>
    public class PluginServiceRegistrator : IPluginServiceRegistrator
    {
        /// <inheritdoc />
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            serviceCollection.AddSingleton<RecentDownloadTracker>();
            serviceCollection.AddSingleton<ISubtitleProvider, ThunderSubtitleProvider>();
            serviceCollection.AddSingleton<ISubtitleProvider, SubtitleCatProvider>();
        }
    }
}
