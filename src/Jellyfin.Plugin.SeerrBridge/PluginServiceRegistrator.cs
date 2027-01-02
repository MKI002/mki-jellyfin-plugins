using Jellyfin.Plugin.SeerrBridge.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SeerrBridge;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
	public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
	{
		if (DuplicateGuard.IsSuperseded)
		{
			// A newer copy of this plugin is loaded; leave all hooks to it.
			return;
		}

		ServiceCollectionServiceExtensions.AddSingleton<ImportTracker>(serviceCollection);
		ServiceCollectionServiceExtensions.AddSingleton<SeerrClient>(serviceCollection);
		ServiceCollectionServiceExtensions.AddSingleton<MkiRepository>(serviceCollection);
		ServiceCollectionServiceExtensions.AddSingleton<IStartupFilter, LegacyAuthHeader>(serviceCollection);
		ServiceCollectionServiceExtensions.AddSingleton<IStartupFilter, SsoBridge>(serviceCollection);
		ServiceCollectionServiceExtensions.AddSingleton<SeerrSessions>(serviceCollection);
		ServiceCollectionHostedServiceExtensions.AddHostedService(serviceCollection, (System.IServiceProvider s) => ServiceProviderServiceExtensions.GetRequiredService<SeerrSessions>(s));
		ServiceCollectionHostedServiceExtensions.AddHostedService<WebPatcher>(serviceCollection);
		ServiceCollectionHostedServiceExtensions.AddHostedService<LibraryWatcher>(serviceCollection);
	}
}
