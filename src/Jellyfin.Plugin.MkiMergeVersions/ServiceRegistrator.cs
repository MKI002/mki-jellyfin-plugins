using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.MkiMergeVersions;

public class ServiceRegistrator : IPluginServiceRegistrator
{
	public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
	{
		if (DuplicateGuard.IsSuperseded)
		{
			// A newer copy of this plugin is loaded; leave all hooks to it.
			return;
		}

		ServiceCollectionHostedServiceExtensions.AddHostedService<QuietWatcher>(serviceCollection);
		serviceCollection.AddSingleton<VersionNameFilter>();
		// An MVC filter, not request middleware: it runs after Jellyfin has authorized the request and only sees the
		// answer Jellyfin is about to send.
		serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<VersionNameFilter>());
	}
}
