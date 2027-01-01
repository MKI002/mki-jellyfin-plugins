using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Events;

namespace Jellyfin.Plugin.MkiUhdAccess.Services;

// New users start without 4K, and saving a user's settings page (which sends the whole list of blocked tags) cannot
// drop the restriction. The service only writes when something differs, so its own change does not start a loop.
public class UserWatcher : IEventConsumer<UserCreatedEventArgs>, IEventConsumer<UserUpdatedEventArgs>
{
	private readonly AccessService _access;

	public UserWatcher(AccessService access)
	{
		_access = access;
	}

	public Task OnEvent(UserCreatedEventArgs eventArgs) => _access.ApplyToUserAsync(eventArgs.Argument.Id);

	public Task OnEvent(UserUpdatedEventArgs eventArgs) => _access.ApplyToUserAsync(eventArgs.Argument.Id);
}
