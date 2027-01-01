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
		serviceCollection.AddSingleton<Access4kFilter>();
		// MVC filters, not request middleware: they run after Jellyfin has authorized the request. The 4K filter is the
		// outermost one (lowest order): it sees a request before and an answer after every other filter, so names are
		// tidied while all versions are still there.
		serviceCollection.Configure<MvcOptions>(options =>
		{
			options.Filters.AddService<Access4kFilter>(int.MinValue);
			options.Filters.AddService<VersionNameFilter>();
		});
	}
}
