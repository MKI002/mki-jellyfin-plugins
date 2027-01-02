using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.MediaHero.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaHero.Services;

public sealed class HeroBuilder : IDisposable
{
	private sealed class Collector
	{
		public Dictionary<Guid, int> Needed { get; } = new Dictionary<Guid, int>();

		public Dictionary<Guid, List<(BaseItem Item, string Source)>> Buckets { get; } = new Dictionary<Guid, List<(BaseItem, string)>>();

		public HashSet<Guid> Seen { get; } = new HashSet<Guid>();

		// A source could not be read to the end, so the list may be shorter than it should be.
		public bool Incomplete { get; set; }

		public bool Done => Needed.Values.All((int v) => v <= 0);
	}

	private readonly ILibraryManager _libraryManager;

	private readonly IUserManager _userManager;

	private readonly JellyseerrClient _jellyseerr;

	private readonly ILogger<HeroBuilder> _logger;

	// One build at a time for the whole server, so a burst of requests cannot pile up work.
	private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

	private readonly Random _random = new Random();

	// Each user gets a list built with their own permissions: library access, parental rating, blocked tags,
	// their own favourites. A list is never handed to anyone else.
	private readonly ConcurrentDictionary<Guid, Snapshot> _states = new ConcurrentDictionary<Guid, Snapshot>();

	// Lists of people who used Jellyfin within this time are kept fresh in the background.
	private static readonly TimeSpan KeepFresh = TimeSpan.FromDays(1);

	// Lists of people who stayed away longer are dropped. The same time as in the browser (STORAGE_DAYS).
	private static readonly TimeSpan KeepList = TimeSpan.FromDays(7);

	// How soon a build that could not read all its sources is tried again.
	private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

	// When each user last asked; the pre-warmer keeps the lists of recent users fresh and drops the rest.
	private readonly ConcurrentDictionary<Guid, DateTime> _lastAsked = new ConcurrentDictionary<Guid, DateTime>();

	// The build under way for each user, shared by everyone who waits for it. Also the lock for itself.
	private readonly Dictionary<Guid, Task<Snapshot>> _renewing = new Dictionary<Guid, Task<Snapshot>>();

	// The lists on disk, so that nobody has to wait for a new one after a restart.
	private readonly SavedFile _file;

	// Raised by Invalidate: a build that started before is thrown away instead of stored.
	private int _generation;

	public HeroBuilder(ILibraryManager libraryManager, IUserManager userManager, JellyseerrClient jellyseerr, IApplicationPaths paths, ILogger<HeroBuilder> logger)
	{
		_libraryManager = libraryManager;
		_userManager = userManager;
		_jellyseerr = jellyseerr;
		_logger = logger;
		_file = new SavedFile(Path.Combine(paths.PluginConfigurationsPath, Plugin.DataFolder, "lists.json"), ToSave, logger);
		FromSaved(_file.Load<Dictionary<Guid, SavedList>>());
	}

	public void Dispose()
	{
		// Not the gate: a build may still be holding it while Jellyfin shuts down.
		_file.Dispose();
	}

	public sealed class SavedList
	{
		public DateTime BuiltUtc { get; set; }

		public DateTime AskedUtc { get; set; }

		public bool Complete { get; set; }

		public List<HeroItem> Items { get; set; }
	}

	private object ToSave()
	{
		Dictionary<Guid, SavedList> lists = new Dictionary<Guid, SavedList>();
		foreach (KeyValuePair<Guid, DateTime> entry in _lastAsked)
		{
			if (Current(entry.Key, out Snapshot snapshot))
			{
				lists[entry.Key] = new SavedList
				{
					BuiltUtc = snapshot.BuiltUtc,
					AskedUtc = entry.Value,
					Complete = snapshot.Complete,
					Items = snapshot.Items.ToList()
				};
			}
		}
		return lists;
	}

	private void FromSaved(Dictionary<Guid, SavedList> lists)
	{
		DateTime now = DateTime.UtcNow;
		foreach (KeyValuePair<Guid, SavedList> entry in lists ?? new Dictionary<Guid, SavedList>())
		{
			SavedList list = entry.Value;
			// A time in the future (the clock was wrong) would keep the list from ever being renewed.
			if (list?.Items == null || list.BuiltUtc > now || list.AskedUtc > now || now - list.AskedUtc > KeepList)
			{
				continue;
			}
			_lastAsked[entry.Key] = list.AskedUtc;
			_states[entry.Key] = new Snapshot(list.Items.Where((HeroItem i) => i != null).ToList(), list.BuiltUtc, 0, list.Complete, list.BuiltUtc);
		}
	}

	public sealed class Snapshot
	{
		public Snapshot(IReadOnlyList<HeroItem> items, DateTime builtUtc, int generation, bool complete, DateTime checkedUtc)
		{
			Items = items;
			BuiltUtc = builtUtc;
			Generation = generation;
			Complete = complete;
			CheckedUtc = checkedUtc;
		}

		public IReadOnlyList<HeroItem> Items { get; }

		public DateTime BuiltUtc { get; }

		public int Generation { get; }

		// False when a source failed during the last build, so the next one should come soon.
		public bool Complete { get; }

		// When the last build for this list ended. Later than BuiltUtc when that build brought nothing better.
		public DateTime CheckedUtc { get; }
	}

	public void Invalidate()
	{
		Interlocked.Increment(ref _generation);
		_states.Clear();
		_file.Changed();
	}

	public async Task<Snapshot> GetAsync(User user, CancellationToken ct)
	{
		PluginConfiguration cfg = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
		DateTime now = DateTime.UtcNow;
		if (!_lastAsked.TryGetValue(user.Id, out DateTime asked) || now - asked > TimeSpan.FromHours(1))
		{
			_file.Changed();
		}
		_lastAsked[user.Id] = now;
		while (true)
		{
			if (Current(user.Id, out Snapshot snapshot))
			{
				if (Due(snapshot, cfg, TimeSpan.Zero))
				{
					_ = RenewAsync(user.Id);
				}
				return snapshot;
			}
			// The build does not stop when this request does: someone who reloads the page while waiting must not
			// start it all over again.
			snapshot = await RenewAsync(user.Id).WaitAsync(ct).ConfigureAwait(continueOnCapturedContext: false);
			if (snapshot.Generation == Volatile.Read(ref _generation))
			{
				return snapshot;
			}
			// The settings changed during the build: build once more with the new ones.
		}
	}

	// The items of a list the user may still open right now. Permissions can change after a list was built.
	public IReadOnlyList<HeroItem> Visible(Snapshot snapshot, User user)
	{
		List<HeroItem> list = new List<HeroItem>(snapshot.Items.Count);
		foreach (HeroItem item in snapshot.Items)
		{
			try
			{
				if (Guid.TryParse(item.Id, out var id) && _libraryManager.GetItemById(id) is BaseItem entry && entry.IsVisibleStandalone(user))
				{
					list.Add(item);
				}
			}
			catch (Exception ex)
			{
				LoggerExtensions.LogDebug((ILogger)(object)_logger, ex, "Visibility check failed for {Id}", new object[1] { item.Id });
			}
		}
		return list;
	}

	// Keeps the lists of users who asked within the last day fresh; forgets those who stayed away for long.
	public void Prewarm()
	{
		PluginConfiguration cfg = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
		TimeSpan duration = Duration(cfg);
		TimeSpan leadIn = TimeSpan.FromSeconds(Math.Max(30.0, duration.TotalSeconds * 0.15));
		foreach (KeyValuePair<Guid, DateTime> entry in _lastAsked.ToList())
		{
			TimeSpan away = DateTime.UtcNow - entry.Value;
			if (away > KeepList || _userManager.GetUserById(entry.Key) == null)
			{
				_lastAsked.TryRemove(entry.Key, out _);
				_states.TryRemove(entry.Key, out _);
				_file.Changed();
			}
			else if (away <= KeepFresh && (!Current(entry.Key, out Snapshot snapshot) || Due(snapshot, cfg, leadIn)))
			{
				_ = RenewAsync(entry.Key);
			}
		}
	}

	private static bool Due(Snapshot snapshot, PluginConfiguration cfg, TimeSpan leadIn)
	{
		TimeSpan duration = Duration(cfg);
		if (!snapshot.Complete)
		{
			return DateTime.UtcNow - snapshot.CheckedUtc >= (duration < RetryAfter ? duration : RetryAfter);
		}
		return DateTime.UtcNow - snapshot.BuiltUtc >= duration - leadIn;
	}

	private static TimeSpan Duration(PluginConfiguration cfg)
	{
		return TimeSpan.FromMinutes(Math.Max(1, cfg.CacheMinutes));
	}

	private bool Current(Guid userId, out Snapshot snapshot)
	{
		return _states.TryGetValue(userId, out snapshot) && snapshot.Generation == Volatile.Read(ref _generation);
	}

	// Call only while holding _gate. An empty result is kept too, so filters that match nothing do not
	// cause a full build on every request.
	private async Task<Snapshot> BuildAndCacheAsync(PluginConfiguration cfg, User user)
	{
		int generation = Volatile.Read(ref _generation);
		(IReadOnlyList<HeroItem> items, bool complete) = await BuildAsync(cfg, user, CancellationToken.None).ConfigureAwait(continueOnCapturedContext: false);
		DateTime now = DateTime.UtcNow;
		Snapshot snapshot = new Snapshot(items, now, generation, complete, now);
		if (!complete && _states.TryGetValue(user.Id, out Snapshot previous) && previous.Generation == generation && previous.Items.Count > items.Count)
		{
			// Seerr is often still starting when Jellyfin is: the list from before is better than a short or empty one.
			snapshot = new Snapshot(previous.Items, previous.BuiltUtc, generation, false, now);
		}
		if (generation == Volatile.Read(ref _generation))
		{
			_states[user.Id] = snapshot;
			_file.Changed();
		}
		return snapshot;
	}

	// Builds the user's list, or joins the build that is already under way.
	private Task<Snapshot> RenewAsync(Guid userId)
	{
		lock (_renewing)
		{
			if (!_renewing.TryGetValue(userId, out Task<Snapshot> task))
			{
				task = Task.Run(() => RenewNowAsync(userId));
				_renewing[userId] = task;
			}
			return task;
		}
	}

	private async Task<Snapshot> RenewNowAsync(Guid userId)
	{
		try
		{
			await _gate.WaitAsync().ConfigureAwait(continueOnCapturedContext: false);
			try
			{
				User user = _userManager.GetUserById(userId) ?? throw new InvalidOperationException("The user no longer exists.");
				PluginConfiguration cfg = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
				return await BuildAndCacheAsync(cfg, user).ConfigureAwait(continueOnCapturedContext: false);
			}
			finally
			{
				_gate.Release();
			}
		}
		catch (Exception ex)
		{
			LoggerExtensions.LogWarning((ILogger)(object)_logger, ex, "Building the banner failed", Array.Empty<object>());
			throw;
		}
		finally
		{
			lock (_renewing)
			{
				_renewing.Remove(userId);
			}
		}
	}

	private async Task<(IReadOnlyList<HeroItem> Items, bool Complete)> BuildAsync(PluginConfiguration cfg, User user, CancellationToken ct)
	{
		Stopwatch watch = Stopwatch.StartNew();
		BaseItemKind[] types = ParseTypes(cfg.IncludeItemTypes);
		List<(Guid Id, int Target)> targets = (from b in CompleteLibraries(cfg)
			where b.Enabled && b.Count > 0
			select (Id: GuidFrom(b.Id), Target: Math.Clamp(b.Count, 1, 40)) into b
			where b.Id != Guid.Empty
			select b).ToList();
		if (targets.Count == 0)
		{
			return (Array.Empty<HeroItem>(), true);
		}
		Collector bucket = new Collector();
		foreach (var item in targets)
		{
			bucket.Needed[item.Id] = item.Target;
			bucket.Buckets[item.Id] = new List<(BaseItem, string)>();
		}
		Guid[] roots = targets.Select(((Guid Id, int Target) z) => z.Id).ToArray();
		// Seerr gets one minute per build in total, so a slow or hanging Seerr cannot hold up every other user's list.
		using CancellationTokenSource seerrDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
		seerrDeadline.CancelAfter(TimeSpan.FromMinutes(1));
		foreach (SourceEntry source in from q in CompleteSources(cfg)
			where q.Enabled
			select q)
		{
			if (bucket.Done)
			{
				break;
			}
			ct.ThrowIfCancellationRequested();
			try
			{
				switch (source.Source)
				{
				case HeroSource.JellyseerrTrending:
					await FromJellyseerrAsync(bucket, cfg, source, types, roots, "/api/v1/discover/trending", user, seerrDeadline.Token).ConfigureAwait(continueOnCapturedContext: false);
					break;
				case HeroSource.JellyseerrPopularMovies:
					await FromJellyseerrAsync(bucket, cfg, source, types, roots, "/api/v1/discover/movies", user, seerrDeadline.Token).ConfigureAwait(continueOnCapturedContext: false);
					break;
				case HeroSource.JellyseerrPopularSeries:
					await FromJellyseerrAsync(bucket, cfg, source, types, roots, "/api/v1/discover/tv", user, seerrDeadline.Token).ConfigureAwait(continueOnCapturedContext: false);
					break;
				case HeroSource.Whitelist:
				{
					int num = Math.Max(1, source.Take);
					foreach (BaseItem item2 in FromAllowList(cfg, types))
					{
						if (num > 0 && !bucket.Done)
						{
							if (TryAdd(bucket, item2, source, cfg, user))
							{
								num--;
							}
							continue;
						}
						break;
					}
					break;
				}
				default:
					FromLibraries(bucket, cfg, source, types, user);
					break;
				}
			}
			catch (OperationCanceledException) when (!ct.IsCancellationRequested)
			{
				LoggerExtensions.LogWarning((ILogger)(object)_logger, "Source {Source} skipped: Seerr took too long", new object[1] { source.Source });
				bucket.Incomplete = true;
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex2)
			{
				LoggerExtensions.LogWarning((ILogger)(object)_logger, ex2, "Source {Source} skipped", new object[1] { source.Source });
				bucket.Incomplete = true;
			}
		}
		List<(BaseItem, string)> list = new List<(BaseItem, string)>();
		List<List<(BaseItem, string)>> list2 = targets.Select(((Guid Id, int Target) z) => bucket.Buckets[z.Id]).ToList();
		int num2 = 0;
		while (true)
		{
			bool flag = false;
			foreach (List<(BaseItem, string)> item3 in list2)
			{
				if (num2 < item3.Count)
				{
					list.Add(item3[num2]);
					flag = true;
				}
			}
			if (!flag)
			{
				break;
			}
			num2++;
		}
		if (cfg.ShuffleResult)
		{
			for (int num3 = list.Count - 1; num3 > 0; num3--)
			{
				int num4 = _random.Next(num3 + 1);
				List<(BaseItem, string)> list3 = list;
				int index = num3;
				int index2 = num4;
				(BaseItem, string) value = list[num4];
				(BaseItem, string) value2 = list[num3];
				list3[index] = value;
				list[index2] = value2;
			}
		}
		List<KeyValuePair<Guid, int>> list4 = bucket.Needed.Where((KeyValuePair<Guid, int> b) => b.Value > 0).ToList();
		if (list4.Count > 0)
		{
			LoggerExtensions.LogInformation((ILogger)(object)_logger, "Banner built in {Milliseconds} ms: {Count} items; targets not fully met: {Open}", new object[3]
			{
				watch.ElapsedMilliseconds,
				list.Count,
				string.Join(", ", list4.Select((KeyValuePair<Guid, int> o) => LibraryName(o.Key) + " short by " + o.Value))
			});
		}
		else
		{
			LoggerExtensions.LogInformation((ILogger)(object)_logger, "Banner built in {Milliseconds} ms: {Count} items, all targets met", new object[2] { watch.ElapsedMilliseconds, list.Count });
		}
		return (list.Select<(BaseItem, string), HeroItem>(((BaseItem Item, string Source) e) => ToHeroItem(e.Item, e.Source)).ToList(), !bucket.Incomplete);
	}

	private bool TryAdd(Collector bucket, BaseItem item, SourceEntry source, PluginConfiguration cfg, User? user)
	{
		if (source.MinYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear < source.MinYear))
		{
			return false;
		}
		Guid guid = LibraryOf(item);
		if (guid == Guid.Empty || !bucket.Needed.TryGetValue(guid, out var value) || value <= 0)
		{
			return false;
		}
		if (bucket.Seen.Contains(item.Id) || !Matches(item, cfg, user))
		{
			return false;
		}
		bucket.Seen.Add(item.Id);
		bucket.Buckets[guid].Add((item, source.Source.ToString()));
		bucket.Needed[guid] = value - 1;
		return true;
	}

	private Guid LibraryOf(BaseItem item)
	{
		try
		{
			Folder? obj = _libraryManager.GetCollectionFolders(item).FirstOrDefault();
			return (obj != null) ? ((BaseItem)obj).Id : Guid.Empty;
		}
		catch (Exception)
		{
			return Guid.Empty;
		}
	}

	private string LibraryName(Guid id)
	{
		try
		{
			Guid result;
			VirtualFolderInfo? obj = ((IEnumerable<VirtualFolderInfo>)_libraryManager.GetVirtualFolders()).FirstOrDefault((Func<VirtualFolderInfo, bool>)((VirtualFolderInfo v) => Guid.TryParse(v.ItemId, out result) && result == id));
			return ((obj != null) ? obj.Name : null) ?? id.ToString("N");
		}
		catch (Exception)
		{
			return id.ToString("N");
		}
	}

	private IEnumerable<LibraryEntry> CompleteLibraries(PluginConfiguration cfg)
	{
		List<LibraryEntry> list = (cfg.Libraries ?? Array.Empty<LibraryEntry>()).ToList();
		bool enabled = list.Count == 0;
		HashSet<string> hashSet = new HashSet<string>(list.Select((LibraryEntry v) => (v.Id ?? string.Empty).Replace("-", string.Empty)), StringComparer.OrdinalIgnoreCase);
		try
		{
			foreach (VirtualFolderInfo virtualFolder in _libraryManager.GetVirtualFolders())
			{
				string text = (virtualFolder.ItemId ?? string.Empty).Replace("-", string.Empty);
				if (text.Length != 0 && !hashSet.Contains(text))
				{
					list.Add(new LibraryEntry
					{
						Id = text,
						Name = (virtualFolder.Name ?? text),
						Enabled = enabled,
						Count = 10
					});
				}
			}
		}
		catch (Exception)
		{
		}
		return list;
	}

	private static IReadOnlyList<SourceEntry> CompleteSources(PluginConfiguration cfg)
	{
		Dictionary<HeroSource, SourceEntry> dictionary = (from s in cfg.Sources ?? Array.Empty<SourceEntry>()
			group s by s.Source).ToDictionary((IGrouping<HeroSource, SourceEntry> g) => g.Key, (IGrouping<HeroSource, SourceEntry> g) => g.First());
		List<SourceEntry> list = new List<SourceEntry>();
		HeroSource[] values = Enum.GetValues<HeroSource>();
		foreach (HeroSource heroSource in values)
		{
			list.Add(dictionary.TryGetValue(heroSource, out var value) ? value : new SourceEntry
			{
				Source = heroSource,
				Take = 8,
				Enabled = false
			});
		}
		return list;
	}

	private void FromLibraries(Collector bucket, PluginConfiguration cfg, SourceEntry source, BaseItemKind[] types, User? user)
	{
		int num = Math.Max(1, source.Take);
		foreach (var (guid2, num3) in bucket.Needed.ToList())
		{
			if (num3 <= 0 || num <= 0)
			{
				continue;
			}
			int limit = Math.Clamp(num3 * 4, 4, 200);
			foreach (BaseItem item in FromLibrary(cfg, source, types, user, new Guid[1] { guid2 }, limit))
			{
				if (num <= 0 || bucket.Needed[guid2] <= 0)
				{
					break;
				}
				if (TryAdd(bucket, item, source, cfg, user))
				{
					num--;
				}
			}
		}
	}

	private Guid[] AllLibraries()
	{
		try
		{
			Guid result;
			return (from v in _libraryManager.GetVirtualFolders()
				select (!Guid.TryParse(v.ItemId, out result)) ? Guid.Empty : result into g
				where g != Guid.Empty
				select g).ToArray();
		}
		catch (Exception)
		{
			return Array.Empty<Guid>();
		}
	}

	private IEnumerable<BaseItem> FromLibrary(PluginConfiguration cfg, SourceEntry source, BaseItemKind[] types, User? user, Guid[] roots, int limit)
	{
		//IL_0002: Unknown result type (might be due to invalid IL or missing references)
		//IL_0007: Unknown result type (might be due to invalid IL or missing references)
		//IL_000e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0015: Unknown result type (might be due to invalid IL or missing references)
		//IL_0021: Unknown result type (might be due to invalid IL or missing references)
		//IL_0039: Unknown result type (might be due to invalid IL or missing references)
		//IL_0041: Expected O, but got Unknown
		InternalItemsQuery val = new InternalItemsQuery(user)
		{
			IncludeItemTypes = types,
			Recursive = true,
			IsVirtualItem = false,
			Limit = Math.Clamp(limit, 1, 200),
			EnableTotalRecordCount = false
		};
		if (roots.Length != 0)
		{
			val.AncestorIds = roots;
		}
		switch (source.Source)
		{
		case HeroSource.RecentlyAdded:
			val.OrderBy = new[] { ((ItemSortBy)5, (SortOrder)1) };
			break;
		case HeroSource.RecentlyReleased:
			val.OrderBy = new[] { ((ItemSortBy)8, (SortOrder)1) };
			val.MinPremiereDate = new DateTime(Math.Max(cfg.MinProductionYear, DateTime.UtcNow.Year - 3), 1, 1, 0, 0, 0, DateTimeKind.Utc);
			break;
		case HeroSource.TopRated:
			val.OrderBy = new[] { ((ItemSortBy)14, (SortOrder)1) };
			val.MinCommunityRating = Math.Max(cfg.MinCommunityRating, 6.5);
			break;
		case HeroSource.Random:
			val.OrderBy = new[] { ((ItemSortBy)12, (SortOrder)0) };
			break;
		case HeroSource.Favorites:
			val.IsFavorite = true;
			val.OrderBy = new[] { ((ItemSortBy)12, (SortOrder)0) };
			break;
		case HeroSource.NextUp:
			val.IsPlayed = false;
			val.OrderBy = new[] { ((ItemSortBy)7, (SortOrder)1) };
			break;
		default:
			val.OrderBy = new[] { ((ItemSortBy)5, (SortOrder)1) };
			break;
		}
		return _libraryManager.GetItemList(val);
	}

	private IEnumerable<BaseItem> FromAllowList(PluginConfiguration cfg, BaseItemKind[] types)
	{
		string[] titleWhitelist = cfg.TitleWhitelist;
		foreach (string text in titleWhitelist)
		{
			if (Guid.TryParse(text, out var result))
			{
				BaseItem itemById = _libraryManager.GetItemById(result);
				if (itemById != null && !itemById.IsVirtualItem && ((ReadOnlySpan<BaseItemKind>)types).Contains(itemById.GetBaseItemKind()))
				{
					yield return itemById;
				}
				continue;
			}
			IReadOnlyList<BaseItem> itemList = _libraryManager.GetItemList(new InternalItemsQuery
			{
				IncludeItemTypes = types,
				Recursive = true,
				IsVirtualItem = false,
				Name = text,
				Limit = 1
			});
			foreach (BaseItem item in itemList)
			{
				yield return item;
			}
		}
	}

	private async Task FromJellyseerrAsync(Collector bucket, PluginConfiguration cfg, SourceEntry source, BaseItemKind[] types, Guid[] roots, string route, User? user, CancellationToken ct)
	{
		if (!cfg.JellyseerrOnlyInLibrary)
		{
			return;
		}
		int remaining = Math.Max(1, source.Take);
		int checkedCount = 0;
		int taken = 0;
		int pages = 0;
		for (int page = 1; page <= 25; page++)
		{
			if (remaining <= 0)
			{
				break;
			}
			if (bucket.Done)
			{
				break;
			}
			ct.ThrowIfCancellationRequested();
			IReadOnlyList<TrendEntry> readOnlyList = await _jellyseerr.PageAsync(cfg.JellyseerrUrl, cfg.JellyseerrApiKey, route, page, ct).ConfigureAwait(continueOnCapturedContext: false);
			if (readOnlyList == null)
			{
				bucket.Incomplete = true;
				break;
			}
			if (readOnlyList.Count == 0)
			{
				break;
			}
			pages++;
			ILookup<(int, string), BaseItem> owned = FindByTmdbIds(readOnlyList, types, roots);
			foreach (TrendEntry item in readOnlyList)
			{
				if (remaining <= 0 || bucket.Done)
				{
					break;
				}
				if (!(item.Popularity < (double)cfg.JellyseerrMinPopularity))
				{
					checkedCount++;
					// The same title can be in the library more than once, and this user may not be allowed to open every copy.
					List<BaseItem> copies = owned[(item.TmdbId, item.MediaType)].ToList();
					if (!copies.Any((BaseItem c) => bucket.Seen.Contains(c.Id)) && copies.Any((BaseItem c) => TryAdd(bucket, c, source, cfg, user)))
					{
						remaining--;
						taken++;
					}
				}
			}
		}
		LoggerExtensions.LogInformation((ILogger)(object)_logger, "Seerr {Route}: {Pages} pages, {Checked} titles checked, {Taken} taken", new object[4] { route, pages, checkedCount, taken });
	}

	// Everything from one Seerr page that is in the library, in one query. TMDB numbers movies and series separately, so
	// the same number can mean two different titles.
	private ILookup<(int TmdbId, string MediaType), BaseItem> FindByTmdbIds(IReadOnlyList<TrendEntry> entries, BaseItemKind[] types, Guid[] roots)
	{
		string tmdb = MetadataProvider.Tmdb.ToString();
		InternalItemsQuery query = new InternalItemsQuery
		{
			IncludeItemTypes = types,
			Recursive = true,
			IsVirtualItem = false,
			EnableTotalRecordCount = false,
			HasAnyProviderIds = new Dictionary<string, string[]>
			{
				[tmdb] = entries.Select((TrendEntry e) => e.TmdbId.ToString(CultureInfo.InvariantCulture)).Distinct().ToArray()
			}
		};
		if (roots.Length != 0)
		{
			query.AncestorIds = roots;
		}
		return _libraryManager.GetItemList(query).ToLookup((BaseItem i) => (
			int.TryParse(i.GetProviderId(tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ? id : 0,
			i.GetBaseItemKind() switch { BaseItemKind.Movie => "movie", BaseItemKind.Series => "tv", _ => string.Empty }));
	}

	private bool Matches(BaseItem item, PluginConfiguration cfg, User? user)
	{
		// Library access, parental rating and blocked tags of the user, for every source: a library query limited to
		// one library, a whitelist entry or a Seerr match would otherwise skip some of them.
		if (user == null || !Visible(item, user))
		{
			return false;
		}
		string text = item.Name ?? string.Empty;
		string text2 = item.Id.ToString("N");
		string[] titleBlacklist = cfg.TitleBlacklist;
		foreach (string text3 in titleBlacklist)
		{
			if (!string.IsNullOrWhiteSpace(text3) && (text.Contains(text3, StringComparison.OrdinalIgnoreCase) || text2.Equals(text3.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)))
			{
				return false;
			}
		}
		string[] genres = item.Genres ?? Array.Empty<string>();
		if (cfg.GenreBlacklist.Any((string g) => ((ReadOnlySpan<string>)genres).Contains(g, (IEqualityComparer<string>?)StringComparer.OrdinalIgnoreCase)))
		{
			return false;
		}
		if (cfg.GenreWhitelist.Length != 0 && !cfg.GenreWhitelist.Any((string g) => ((ReadOnlySpan<string>)genres).Contains(g, (IEqualityComparer<string>?)StringComparer.OrdinalIgnoreCase)))
		{
			return false;
		}
		string[] tags = item.Tags ?? Array.Empty<string>();
		if (cfg.TagBlacklist.Any((string t) => ((ReadOnlySpan<string>)tags).Contains(t, (IEqualityComparer<string>?)StringComparer.OrdinalIgnoreCase)))
		{
			return false;
		}
		if (cfg.TagWhitelist.Length != 0 && !cfg.TagWhitelist.Any((string t) => ((ReadOnlySpan<string>)tags).Contains(t, (IEqualityComparer<string>?)StringComparer.OrdinalIgnoreCase)))
		{
			return false;
		}
		if (!string.IsNullOrEmpty(item.OfficialRating) && ((ReadOnlySpan<string>)cfg.OfficialRatingBlacklist).Contains(item.OfficialRating, (IEqualityComparer<string>?)StringComparer.OrdinalIgnoreCase))
		{
			return false;
		}
		if (cfg.MinCommunityRating > 0.0 && (!item.CommunityRating.HasValue || (double?)item.CommunityRating < cfg.MinCommunityRating))
		{
			return false;
		}
		if (cfg.MinProductionYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear < cfg.MinProductionYear))
		{
			return false;
		}
		if (cfg.RequireBackdrop && item.GetImageInfo((ImageType)2, 0) == null)
		{
			return false;
		}
		if (cfg.RequireLogo && item.GetImageInfo((ImageType)4, 0) == null)
		{
			return false;
		}
		if (cfg.MinBackdropWidth > 0)
		{
			ItemImageInfo imageInfo = item.GetImageInfo((ImageType)2, 0);
			if (imageInfo == null || (imageInfo.Width > 0 && imageInfo.Width < cfg.MinBackdropWidth))
			{
				return false;
			}
		}
		return true;
	}

	private bool Visible(BaseItem item, User user)
	{
		try
		{
			return item.IsVisibleStandalone(user);
		}
		catch (Exception ex)
		{
			LoggerExtensions.LogDebug((ILogger)(object)_logger, ex, "Visibility check failed for {Id}", new object[1] { item.Id });
			return false;
		}
	}

	private static bool TextEquals(string a, string b)
	{
		return a.Replace("-", string.Empty, StringComparison.Ordinal).Equals(b.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
	}

	private HeroItem ToHeroItem(BaseItem item, string source)
	{
		//IL_0041: Unknown result type (might be due to invalid IL or missing references)
		//IL_0046: Unknown result type (might be due to invalid IL or missing references)
		HeroItem obj = new HeroItem
		{
			Id = item.Id.ToString("N"),
			Name = (item.Name ?? string.Empty),
			Overview = item.Overview,
			Type = ((object)item.GetBaseItemKind()/*cast due to .constrained prefix*/).ToString(),
			Year = item.ProductionYear,
			Rating = item.CommunityRating,
			OfficialRating = item.OfficialRating
		};
		long? runTimeTicks = item.RunTimeTicks;
		obj.RuntimeMinutes = ((runTimeTicks.HasValue && runTimeTicks.GetValueOrDefault() > 0) ? new int?((int)TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalMinutes) : ((int?)null));
		obj.Genres = item.Genres?.ToList() ?? new List<string>();
		obj.BackdropTag = ImageTag(item, (ImageType)2);
		obj.LogoTag = ImageTag(item, (ImageType)4);
		obj.PosterTag = ImageTag(item, (ImageType)0);
		obj.ThumbTag = ImageTag(item, (ImageType)5);
		obj.Source = source;
		obj.PlayId = item.Id.ToString("N");
		return obj;
	}

	private static string? ImageTag(BaseItem item, ImageType imageType)
	{
		//IL_0001: Unknown result type (might be due to invalid IL or missing references)
		ItemImageInfo imageInfo = item.GetImageInfo(imageType, 0);
		if (imageInfo != null)
		{
			return imageInfo.DateModified.Ticks.ToString(CultureInfo.InvariantCulture);
		}
		return null;
	}

	private static Guid GuidFrom(string? value)
	{
		if (!Guid.TryParse((value ?? string.Empty).Trim(), out var result))
		{
			return Guid.Empty;
		}
		return result;
	}

	private static Guid[] GuidsFrom(string[] values)
	{
		List<Guid> list = new List<Guid>();
		for (int i = 0; i < values.Length; i++)
		{
			if (Guid.TryParse(values[i], out var result))
			{
				list.Add(result);
			}
		}
		return list.ToArray();
	}

	private static BaseItemKind[] ParseTypes(string[] names)
	{
		//IL_001a: Unknown result type (might be due to invalid IL or missing references)
		List<BaseItemKind> list = new List<BaseItemKind>();
		for (int i = 0; i < names.Length; i++)
		{
			if (Enum.TryParse<BaseItemKind>(names[i], ignoreCase: true, out BaseItemKind result))
			{
				list.Add(result);
			}
		}
		if (list.Count <= 0)
		{
			return (BaseItemKind[])(object)new BaseItemKind[2]
			{
				(BaseItemKind)13,
				(BaseItemKind)28
			};
		}
		return list.ToArray();
	}
}
