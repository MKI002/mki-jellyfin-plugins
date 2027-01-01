using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiUhdAccess.Services;

// Keeps two things in line with the settings: the tag on every 4K file, and that tag in the "blocked tags" of every
// user who is not on the list. Hiding is then done by Jellyfin itself, in every list, version picker and playback
// answer, for every app.
public class AccessService : IHostedService
{
	private static readonly TimeSpan SameCut = TimeSpan.FromSeconds(15);

	private readonly ILibraryManager _library;

	private readonly IUserManager _users;

	private readonly IUserDataManager _userData;

	private readonly ILogger<AccessService> _logger;

	// One pass over the library at a time. Users are not locked: applying them twice does no harm.
	private readonly SemaphoreSlim _pass = new(1, 1);

	private readonly Channel<Guid> _touched = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

	private readonly CancellationTokenSource _stop = new();

	private int _waiting;

	public AccessService(ILibraryManager library, IUserManager users, IUserDataManager userData, ILogger<AccessService> logger)
	{
		_library = library;
		_users = users;
		_userData = userData;
		_logger = logger;
	}

	public static AccessService? Current { get; private set; }

	// True while a change of the settings is still being applied.
	public bool Busy => Volatile.Read(ref _waiting) > 0;

	public DateTime? LastPass { get; private set; }

	public string? Problem { get; private set; }

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Current = this;
		_library.ItemAdded += OnTouched;
		_library.ItemUpdated += OnTouched;
		Plugin.ConfigSaved += OnConfigSaved;
		_ = Task.Run(WatchAsync, CancellationToken.None);
		return Task.CompletedTask;
	}

	public Task StopAsync(CancellationToken cancellationToken)
	{
		_library.ItemAdded -= OnTouched;
		_library.ItemUpdated -= OnTouched;
		Plugin.ConfigSaved -= OnConfigSaved;
		_stop.Cancel();
		return Task.CompletedTask;
	}

	private void OnConfigSaved() => _ = ApplyAsync(_stop.Token);

	// Brings users and library in line with the settings. Turning on blocks the users first, turning off frees them first:
	// either way the change counts at once, and the tags follow.
	public async Task ApplyAsync(CancellationToken ct)
	{
		Interlocked.Increment(ref _waiting);
		try
		{
			await _pass.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				string? problem = null;
				foreach (var id in _users.GetUsersIds().ToList())
				{
					if (!await ApplyToUserAsync(id).ConfigureAwait(false))
					{
						problem = "A user's settings could not be changed. See the Jellyfin log.";
					}
				}
				int marked = 0, freed = 0;
				foreach (var item in Candidates())
				{
					ct.ThrowIfCancellationRequested();
					bool on = Plugin.Active && Uhd.Is4K(item);
					try
					{
						if (await SaveMarkAsync(item, on, ct).ConfigureAwait(false))
						{
							_ = on ? marked++ : freed++;
						}
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						problem = "A 4K file could not be marked. See the Jellyfin log.";
						_logger.LogError(ex, "MKI 4K Access: could not change the mark of {Item}", item.Name);
					}
				}
				if (marked + freed > 0)
				{
					_logger.LogInformation("MKI 4K Access: {Marked} 4K files restricted, {Freed} released", marked, freed);
				}
				Problem = problem;
				LastPass = DateTime.UtcNow;
			}
			finally
			{
				_pass.Release();
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			Problem = "The last check failed. See the Jellyfin log.";
			_logger.LogError(ex, "MKI 4K Access: applying the settings failed");
		}
		finally
		{
			Interlocked.Decrement(ref _waiting);
		}
	}

	// Blocks or frees one user. Only the blocked tag changes, everything else in the user's settings stays. False on an error.
	public async Task<bool> ApplyToUserAsync(Guid userId)
	{
		try
		{
			var user = _users.GetUserById(userId);
			if (user == null)
			{
				return true;
			}
			var policy = _users.GetUserDto(user).Policy;
			bool block = Plugin.Active && !Plugin.IsAllowed(userId, policy.IsAdministrator);
			var tags = policy.BlockedTags ?? Array.Empty<string>();
			if (IsBlocked(tags) == block)
			{
				return true;
			}
			var others = tags.Where(t => !string.Equals(t, Uhd.Tag, StringComparison.OrdinalIgnoreCase));
			if (block)
			{
				KeepPlace(user);
			}
			policy.BlockedTags = (block ? others.Append(Uhd.Tag) : others).ToArray();
			await _users.UpdatePolicyAsync(userId, policy).ConfigureAwait(false);
			_logger.LogInformation("MKI 4K Access: 4K is now {State} for {User}", block ? "hidden" : "open", user.Username);
			return true;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "MKI 4K Access: could not change the access of user {User}", userId);
			return false;
		}
	}

	// Someone halfway through the 4K file goes on at the same spot in the version they keep, and a movie they finished in
	// 4K stays watched. Jellyfin keeps both per file, so they would be hidden together with the 4K one.
	private void KeepPlace(User user)
	{
		foreach (var file in Files())
		{
			try
			{
				var from = _userData.GetUserData(user, file);
				if (from == null || (from.PlaybackPositionTicks <= 0 && !from.Played))
				{
					continue;
				}
				var versions = file.GetAllVersions().Where(v => !Uhd.Is4K(v)).ToList();
				var target = versions.FirstOrDefault(v => !v.PrimaryVersionId.HasValue) ?? versions.FirstOrDefault();
				var has = target == null ? null : _userData.GetUserData(user, target);
				if (target == null || has == null || has.LastPlayedDate > from.LastPlayedDate)
				{
					continue;
				}
				// A second later than the 4K file: Continue Watching shows only the version watched last, and when that is the
				// hidden one the movie is missing there.
				var change = new UpdateUserItemDataDto { LastPlayedDate = from.LastPlayedDate?.AddSeconds(1) };
				if (from.Played && !has.Played)
				{
					change.Played = true;
				}
				// Another cut has other spots: only the same length keeps the position.
				if (from.PlaybackPositionTicks > 0 && Math.Abs((target.RunTimeTicks ?? 0) - (file.RunTimeTicks ?? 0)) <= SameCut.Ticks)
				{
					change.PlaybackPositionTicks = from.PlaybackPositionTicks;
				}
				_userData.SaveUserData(user, target, change, UserDataSaveReason.UpdateUserData);
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "MKI 4K Access: could not carry over the position of {User} in {Item}", user.Username, file.Name);
			}
		}
	}

	public static bool IsBlocked(IEnumerable<string>? blockedTags) =>
		(blockedTags ?? Array.Empty<string>()).Contains(Uhd.Tag, StringComparer.OrdinalIgnoreCase);

	// Every file larger than 1440p (too wide, or too tall), and everything that still carries the tag.
	private List<Video> Candidates() =>
		Query(q => q.MinWidth = Uhd.MaxLongSide + 1)
			.Concat(Query(q => q.MinHeight = Uhd.MaxShortSide + 1))
			.Concat(Query(q => q.Tags = new[] { Uhd.Tag }))
			.DistinctBy(v => v.Id)
			.Where(v => Uhd.Is4K(v) || Uhd.HasTag(v))
			.ToList();

	private IEnumerable<Video> Query(Action<InternalItemsQuery> narrow)
	{
		var query = new InternalItemsQuery
		{
			IncludeItemTypes = Uhd.Kinds,
			IsVirtualItem = false,
			Recursive = true,
			// Also the versions that hide behind another one, whether Jellyfin or Merge Versions linked them.
			IncludeOwnedItems = true
		};
		narrow(query);
		// The entry Jellyfin works with, not a second copy of it from the database.
		return _library.GetItemList(query).Select(i => _library.GetItemById(i.Id) ?? i).OfType<Video>();
	}

	public IReadOnlyList<Video> Files() => Candidates().Where(Uhd.Is4K).ToList();

	// Written as an import, not as an edit: Jellyfin then saves it in its database only and leaves .nfo files alone.
	private static async Task<bool> SaveMarkAsync(Video item, bool on, CancellationToken ct)
	{
		if (!Uhd.Mark(item, on))
		{
			return false;
		}
		await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, ct).ConfigureAwait(false);
		return true;
	}

	private void OnTouched(object? sender, ItemChangeEventArgs e)
	{
		if (e.Item is Video video && Uhd.Kinds.Contains(video.GetBaseItemKind()) && Uhd.HasTag(video) != (Plugin.Active && Uhd.Is4K(video)))
		{
			_touched.Writer.TryWrite(video.Id);
		}
	}

	private async Task WatchAsync()
	{
		try
		{
			await foreach (var id in _touched.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
			{
				try
				{
					if (_library.GetItemById(id) is Video video)
					{
						await SaveMarkAsync(video, Plugin.Active && Uhd.Is4K(video), _stop.Token).ConfigureAwait(false);
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					_logger.LogError(ex, "MKI 4K Access: could not check a changed file");
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
	}

	// Jellyfin calls this on a request thread and removes the plugin right after, so it waits, but never for long.
	public void LiftForUninstall()
	{
		try
		{
			if (!Task.Run(() => ApplyAsync(CancellationToken.None)).Wait(TimeSpan.FromSeconds(60)))
			{
				_logger.LogWarning("MKI 4K Access: removing the marks takes longer than expected and continues until Jellyfin restarts");
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "MKI 4K Access: could not lift the restriction while uninstalling");
		}
	}
}
