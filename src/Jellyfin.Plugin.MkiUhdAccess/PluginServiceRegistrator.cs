using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.MkiUhdAccess.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.MkiUhdAccess;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
	public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
	{
		if (DuplicateGuard.IsSuperseded)
		{
			// A newer copy of this plugin is loaded; leave all hooks to it.
			return;
		}

		serviceCollection.AddSingleton<AccessService>();
		serviceCollection.AddHostedService(sp => sp.GetRequiredService<AccessService>());
		// Jellyfin waits for these before it answers the request that created or changed the user, so a new user never
		// has a moment with 4K.
		serviceCollection.AddScoped<IEventConsumer<UserCreatedEventArgs>, UserWatcher>();
		serviceCollection.AddScoped<IEventConsumer<UserUpdatedEventArgs>, UserWatcher>();
	}
}
