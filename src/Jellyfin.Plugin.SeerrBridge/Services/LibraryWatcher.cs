using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrBridge.Services;

// Closes the gap between "imported" and "available" in Seerr. When Jellyfin adds a movie or an episode, Seerr is asked
// to run its own "Recently Added" scan, instead of the title waiting for the next scheduled one. In between, the
// downloads Seerr knows about are looked at regularly, so ImportTracker can tell when one has just finished.
public class LibraryWatcher : BackgroundService
{
	private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

	// A season arrives file by file: wait until nothing new came for a moment, but not for longer than a minute,
	// because Seerr only looks at the newest titles of each library.
	private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);

	private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);

	// Seerr's scheduled scans remain for anything that takes longer than this to be identified.
	private static readonly TimeSpan GiveUpOnItem = TimeSpan.FromMinutes(10);

	private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

	private const int MaxAttempts = 5;

	// A first library scan adds thousands of items; one Seerr scan per batch is all that is needed from them.
	private const int MaxWaiting = 500;

	private static readonly TimeSpan DownloadsEvery = TimeSpan.FromSeconds(30);

	private readonly ILibraryManager _library;

	private readonly IMediaSourceManager _mediaSources;

	private readonly SeerrClient _seerr;

	private readonly ILogger<LibraryWatcher> _logger;

	// Added items Jellyfin has not finished reading yet, with the time they were added.
	private readonly ConcurrentDictionary<Guid, DateTime> _waiting = new ConcurrentDictionary<Guid, DateTime>();

	// The batch the next scan is for: when its first and its latest title became ready.
	private DateTime? _firstReady;

	private DateTime _lastReady;

	private DateTime _notBefore = DateTime.MinValue;

	private int _attempts;

	private DateTime _nextDownloads = DateTime.MinValue;

	public LibraryWatcher(ILibraryManager library, IMediaSourceManager mediaSources, SeerrClient seerr, ILogger<LibraryWatcher> logger)
	{
		_library = library;
		_mediaSources = mediaSources;
		_seerr = seerr;
		_logger = logger;
	}

	private static PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? new PluginConfiguration();

	private static bool ScanWanted => Cfg.Enabled && Cfg.ScanOnImport && SeerrClient.Configured;

	public override void Dispose()
	{
		_library.ItemAdded -= OnAdded;
		base.Dispose();
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		_library.ItemAdded += OnAdded;
		using PeriodicTimer timer = new PeriodicTimer(Tick);
		try
		{
			while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
			{
				try
				{
					CollectReady();
					await ScanAsync(stoppingToken).ConfigureAwait(false);
					await LookAtDownloadsAsync(stoppingToken).ConfigureAwait(false);
				}
				catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
				{
					_logger.LogWarning(ex, "Watching for imported titles failed; trying again");
				}
			}
		}
		catch (OperationCanceledException)
		{
			// Jellyfin is shutting down.
		}
		finally
		{
			_library.ItemAdded -= OnAdded;
		}
	}

	private void OnAdded(object sender, ItemChangeEventArgs e)
	{
		if (e.Item is Movie or Episode && !e.Item.IsVirtualItem && !e.Item.ExtraType.HasValue && ScanWanted && _waiting.Count < MaxWaiting)
		{
			_waiting[e.Item.Id] = DateTime.UtcNow;
		}
	}

	// Jellyfin reports an item before it has read the file and looked up its ids. Seerr skips a title without them,
	// so a scan right away would miss exactly the title it was started for.
	private void CollectReady()
	{
		DateTime now = DateTime.UtcNow;
		foreach (KeyValuePair<Guid, DateTime> entry in _waiting)
		{
			BaseItem item = _library.GetItemById(entry.Key);
			if (item != null && SeerrCanRead(item))
			{
				_firstReady ??= now;
				_lastReady = now;
			}
			else if (item != null && now - entry.Value < GiveUpOnItem)
			{
				continue;
			}
			_waiting.TryRemove(entry.Key, out _);
		}
	}

	private bool SeerrCanRead(BaseItem item)
	{
		BaseItem identified = item is Episode episode ? episode.Series : item;
		return identified != null
			&& new[] { "Tmdb", "Tvdb", "Imdb", "AniDB" }.Any(id => !string.IsNullOrEmpty(identified.GetProviderId(id)))
			&& _mediaSources.GetMediaStreams(item.Id).Any(s => s.Type == MediaStreamType.Video);
	}

	private async Task ScanAsync(CancellationToken ct)
	{
		if (!ScanWanted)
		{
			_waiting.Clear();
			_firstReady = null;
			return;
		}
		DateTime now = DateTime.UtcNow;
		if (!_firstReady.HasValue || now < _notBefore || (now - _lastReady < Quiet && now - _firstReady.Value < LongestWait))
		{
			return;
		}
		switch (await _seerr.StartRecentScanAsync(ct).ConfigureAwait(false))
		{
			case ScanStart.Started:
				_logger.LogInformation("New titles in the library: started Seerr's Recently Added scan");
				break;
			case ScanStart.Busy:
				// That scan may already be past the new title, and starting another would abort it. Look again on the next tick.
				return;
			case ScanStart.Failed when ++_attempts < MaxAttempts:
				_notBefore = now + RetryAfter;
				return;
			default:
				_logger.LogWarning("Could not start Seerr's Recently Added scan; new titles show up with Seerr's next scheduled scan");
				break;
		}
		_firstReady = null;
		_attempts = 0;
	}

	private async Task LookAtDownloadsAsync(CancellationToken ct)
	{
		// Only the search results show the import status.
		if (!Cfg.Enabled || !Cfg.EnableSearch || !SeerrClient.Configured || DateTime.UtcNow < _nextDownloads)
		{
			return;
		}
		await _seerr.ObserveDownloadsAsync(ct).ConfigureAwait(false);
		_nextDownloads = DateTime.UtcNow + DownloadsEvery;
	}
}
