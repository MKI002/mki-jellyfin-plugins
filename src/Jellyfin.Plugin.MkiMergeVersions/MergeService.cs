using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiMergeVersions;

public class MergeService
{
	public sealed record Result(int Groups, int Merged, int Rebuilt, int Errors);

	// More versions than this under one id is a metadata mistake (or someone planting ids), not a real movie.
	private const int MaxVersions = 8;

	// The scheduled task, its triggers and the quiet watcher all write the same links: one run at a time.
	private static readonly SemaphoreSlim RunLock = new SemaphoreSlim(1, 1);

	private readonly ILibraryManager _library;

	private readonly IUserManager _users;

	private readonly IUserDataManager _userData;

	private readonly ILogger _log;

	// What this run did, for the history on the settings page. The log gets the same in more detail.
	private RunRecord _run = new RunRecord();

	public MergeService(ILibraryManager library, IUserManager users, IUserDataManager userData, ILogger log)
	{
		_library = library;
		_users = users;
		_userData = userData;
		_log = log;
	}

	private List<Video> AllMovies()
	{
		//IL_0006: Unknown result type (might be due to invalid IL or missing references)
		//IL_000c: Expected O, but got Unknown
		ILibraryManager library = _library;
		InternalItemsQuery val = new InternalItemsQuery();
		val.IncludeItemTypes = (BaseItemKind[])(object)new BaseItemKind[1] { (BaseItemKind)13 };
		val.IsVirtualItem = false;
		val.Recursive = true;
		// Without this Jellyfin leaves out every version that points to a primary entry in the same library, and a
		// stale link there could never be found. Local versions stay out: they have an owner.
		val.IncludeAlternateVersions = true;
		return library.GetItemList(val).OfType<Video>().ToList();
	}

	private static string? Key(BaseItem item)
	{
		string providerId = ProviderIdsExtensions.GetProviderId((IHasProviderIds)(object)item, (MetadataProvider)3);
		if (!string.IsNullOrWhiteSpace(providerId))
		{
			return "tmdb:" + providerId;
		}
		string providerId2 = ProviderIdsExtensions.GetProviderId((IHasProviderIds)(object)item, (MetadataProvider)2);
		if (!string.IsNullOrWhiteSpace(providerId2))
		{
			return "imdb:" + providerId2;
		}
		return null;
	}

	private static string Year(Video v)
	{
		return ((BaseItem)v).ProductionYear?.ToString(CultureInfo.InvariantCulture) ?? "?";
	}

	private static int Width(BaseItem v)
	{
		return v.Width;
	}

	private static string Title(Video v)
	{
		return ((BaseItem)v).ProductionYear.HasValue ? ((BaseItem)v).Name + " (" + Year(v) + ")" : ((BaseItem)v).Name;
	}

	private static string Size(Video v)
	{
		return Width(v) > 0 ? Width(v).ToString(CultureInfo.InvariantCulture) + " px" : "unknown size";
	}

	private static string Sizes(IEnumerable<Video> versions)
	{
		return string.Join(" + ", versions.OrderByDescending((Video v) => Width(v)).Select(Size));
	}

	private const int FullHdWidth = 1920;

	// The versions in the order they should lead, the chosen one first. A file Jellyfin has not measured yet (width 0)
	// never leads while a measured one exists. The sort is stable: on a tie the current primary entry (passed first)
	// stays, so two runs never swap equal versions back and forth.
	private static List<Video> OrderByChoice(IEnumerable<Video> versions, PrimaryChoice choice)
	{
		IOrderedEnumerable<Video> sorted = versions.OrderBy((Video v) => Width((BaseItem)(object)v) > 0 ? 0 : 1);
		if (choice == PrimaryChoice.FullHd)
		{
			// Closest to 1920 px across, measured as a ratio: 720p (1.5x smaller) beats 4K (2x larger), but 4K beats a
			// DVD (2.7x smaller). At the same distance the higher resolution wins.
			sorted = sorted.ThenBy((Video v) => Width((BaseItem)(object)v) > 0 ? Math.Abs(Math.Log((double)Width((BaseItem)(object)v) / FullHdWidth)) : double.MaxValue);
		}
		return sorted.ThenByDescending((Video v) => Width((BaseItem)(object)v)).ToList();
	}

	private static string ChoiceText(PrimaryChoice choice)
	{
		return choice == PrimaryChoice.FullHd ? "closest to 1080p" : "highest resolution";
	}

	// Who may open this entry: one mark per user, from Jellyfin's own check (libraries, parental rating, tags).
	// Versions are only linked behind an entry that everyone who may open any of them may open too. Jellyfin offers
	// each user only the versions they may open (MediaSourceManager.GetStaticMediaSources), so a hidden 4K copy stays
	// hidden from them, and nobody loses the movie because the entry it hides behind is closed to them.
	private string Visibility(BaseItem item, IReadOnlyList<User> users)
	{
		StringBuilder sb = new StringBuilder(users.Count);
		foreach (User user in users)
		{
			bool visible;
			try
			{
				visible = item.IsVisibleStandalone(user);
			}
			catch (Exception)
			{
				// Unknown counts as different from everything, so nothing is linked on a guess.
				return "?" + item.Id.ToString("N");
			}
			sb.Append(visible ? '1' : '0');
		}
		return sb.ToString();
	}

	// Everyone who may open "other" may open "lead" too. An unknown answer covers nothing and is covered by nothing.
	private static bool Covers(string lead, string other)
	{
		if (lead.StartsWith('?') || other.StartsWith('?') || lead.Length != other.Length)
		{
			return false;
		}
		for (int i = 0; i < lead.Length; i++)
		{
			if (other[i] == '1' && lead[i] != '1')
			{
				return false;
			}
		}
		return true;
	}

	// The version that should lead: the best one by choice among those that everyone who may open any version may open.
	// Null when there is none, for example two libraries that share no user.
	private static Video? Lead(IReadOnlyCollection<Video> versions, IReadOnlyDictionary<Guid, string> audience, PrimaryChoice choice)
	{
		return OrderByChoice(versions, choice).FirstOrDefault((Video v) => versions.All((Video o) => Covers(audience[((BaseItem)v).Id], audience[((BaseItem)o).Id])));
	}

	public async Task<Result?> RunAsync(bool dryRun, bool fixPrimaryOrder, PrimaryChoice choice, IProgress<double>? progress, bool wait, bool afterQuiet, CancellationToken ct)
	{
		if (wait)
		{
			await RunLock.WaitAsync(ct).ConfigureAwait(continueOnCapturedContext: false);
		}
		else if (!(await RunLock.WaitAsync(0, ct).ConfigureAwait(continueOnCapturedContext: false)))
		{
			return null;
		}
		_run = new RunRecord { DryRun = dryRun, AfterQuiet = afterQuiet };
		try
		{
			Result result = await RunAsync(dryRun, fixPrimaryOrder, choice, progress, ct).ConfigureAwait(continueOnCapturedContext: false);
			_run.Outcome = RunRecord.Done;
			return result;
		}
		catch (OperationCanceledException)
		{
			_run.Outcome = RunRecord.Stopped;
			throw;
		}
		finally
		{
			// Also after a stop or an error: what was merged until then stays merged.
			Plugin.Instance?.History.Add(_run);
			RunLock.Release();
		}
	}

	private async Task<Result> RunAsync(bool dryRun, bool fixPrimaryOrder, PrimaryChoice choice, IProgress<double>? progress, CancellationToken ct)
	{
		List<Video> movies = AllMovies();
		_run.Movies = movies.Count;
		List<User> users = _users.GetUsers().OrderBy((User u) => u.Id).ToList();
		LoggerExtensions.LogInformation(_log, "MKI Merge: read {Count} movie entries, primary version: {Choice}", new object[2] { movies.Count, ChoiceText(choice) });
		int together = 0;
		int rebuilt = 0;
		int errors = 0;

		// Existing links first: a version that someone may open who may not open the leading one is taken out again.
		int split = 0;
		foreach (Video primary in movies.Where((Video x) => !x.PrimaryVersionId.HasValue && x.LinkedAlternateVersions.Length != 0).ToList())
		{
			ct.ThrowIfCancellationRequested();
			try
			{
				if (await SplitAsync(primary, users, dryRun, ct).ConfigureAwait(continueOnCapturedContext: false))
				{
					split++;
				}
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				errors++;
				LoggerExtensions.LogError(_log, ex, "MKI Merge: checking the versions of {Title} failed", new object[1] { ((BaseItem)primary).Name });
				_run.Error(Title(primary), "Its versions could not be checked. The Jellyfin log has the details.");
			}
		}
		errors += await FixOrphansAsync(movies, dryRun, ct).ConfigureAwait(continueOnCapturedContext: false);
		if (split > 0 && !dryRun)
		{
			movies = AllMovies();
		}

		Dictionary<string, List<Video>> dictionary = new Dictionary<string, List<Video>>(StringComparer.Ordinal);
		foreach (Video item in movies.Where((Video x) => !x.PrimaryVersionId.HasValue))
		{
			string text = Key((BaseItem)(object)item);
			if (text != null)
			{
				if (!dictionary.TryGetValue(text, out var value))
				{
					value = (dictionary[text] = new List<Video>());
				}
				value.Add(item);
			}
		}
		List<(List<Video> Versions, Video Lead)> work = new List<(List<Video> Versions, Video Lead)>();
		foreach (KeyValuePair<string, List<Video>> group in dictionary.Where((KeyValuePair<string, List<Video>> g) => g.Value.Count > 1))
		{
			if (group.Value.Count > MaxVersions)
			{
				LoggerExtensions.LogWarning(_log, "MKI Merge: {Count} entries share {Key} ({Title}) - skipped, check their metadata", new object[3]
				{
					group.Value.Count,
					group.Key,
					((BaseItem)group.Value[0]).Name
				});
				_run.Keep(Title(group.Value[0]), group.Value.Count.ToString(CultureInfo.InvariantCulture) + " entries share the ID " + group.Key + ", so none were merged. Check their metadata.");
				continue;
			}
			// The same production year; otherwise the entries stay separate. An entry without a year only joins others
			// without one: a wrong id is likelier than a missing year on a matched movie.
			Dictionary<Guid, string> audience = group.Value.ToDictionary((Video v) => ((BaseItem)v).Id, (Video v) => Visibility(v, users));
			foreach (List<Video> part in group.Value.GroupBy(Year).Select((IGrouping<string, Video> g) => g.ToList()))
			{
				if (part.Count < 2)
				{
					continue;
				}
				Video? lead = Lead(part, audience, choice);
				if (lead != null)
				{
					work.Add((part, lead));
					continue;
				}
				// No version is open to everyone: only those with the same audience go together.
				foreach (List<Video> same in part.GroupBy((Video v) => audience[((BaseItem)v).Id]).Select((IGrouping<string, Video> g) => g.ToList()))
				{
					if (same.Count > 1)
					{
						work.Add((same, OrderByChoice(same, choice)[0]));
					}
				}
				LoggerExtensions.LogInformation(_log, "MKI Merge: {Title} - no version is open to everyone who may see one of them, those versions stay separate", new object[1] { ((BaseItem)part[0]).Name });
				_run.Keep(Title(part[0]), "No version is open to everyone who may see one of them, so those versions stay separate.");
			}
			if (group.Value.Select(Year).Distinct().Count() > 1)
			{
				LoggerExtensions.LogInformation(_log, "MKI Merge: {Title} - the versions have different production years (or none), those versions stay separate", new object[1] { ((BaseItem)group.Value[0]).Name });
				_run.Keep(((BaseItem)group.Value[0]).Name, "The versions have different production years (or none), so those versions stay separate.");
			}
		}
		LoggerExtensions.LogInformation(_log, "MKI Merge: {Count} groups to merge", new object[1] { work.Count });
		for (int i = 0; i < work.Count; i++)
		{
			ct.ThrowIfCancellationRequested();
			progress?.Report(50.0 * (double)i / (double)Math.Max(work.Count, 1));
			try
			{
				if (await RebuildAsync(work[i].Versions, work[i].Lead, dryRun, ct).ConfigureAwait(continueOnCapturedContext: false))
				{
					together++;
					_run.Merge(Title(work[i].Lead), Sizes(work[i].Versions) + ". " + Size(work[i].Lead) + " plays first.");
				}
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				errors++;
				LoggerExtensions.LogError(_log, ex, "MKI Merge: {Title} failed", new object[1] { ((BaseItem)work[i].Lead).Name });
				_run.Error(Title(work[i].Lead), "Could not be merged. The Jellyfin log has the details.");
			}
		}
		if (fixPrimaryOrder)
		{
			if (together > 0 && !dryRun)
			{
				movies = AllMovies();
			}
			int i = 0;
			foreach (Video primary in movies.Where((Video x) => !x.PrimaryVersionId.HasValue))
			{
				ct.ThrowIfCancellationRequested();
				progress?.Report(50.0 + 50.0 * (double)i++ / (double)Math.Max(movies.Count, 1));
				List<Video> list3 = Linked(primary);
				if (list3.Count == 0)
				{
					continue;
				}
				List<Video> list4 = new List<Video> { primary };
				list4.AddRange(list3);
				if (((BaseItem)OrderByChoice(list4, choice)[0]).Id.Equals(((BaseItem)primary).Id))
				{
					continue;
				}
				// A rebuild hands every version to the new primary entry, so the group must still pass the same checks as a
				// new merge: a primary entry open to everyone who may see any version, and the same production year.
				Video? val = list4.Select(Year).Distinct().Count() > 1 ? null : Lead(list4, list4.ToDictionary((Video v) => ((BaseItem)v).Id, (Video v) => Visibility((BaseItem)(object)v, users)), choice);
				if (val == null)
				{
					LoggerExtensions.LogInformation(_log, "MKI Merge: {Title} - no version is open to everyone who may see one of them, or the years differ; primary entry left as it is", new object[1] { ((BaseItem)primary).Name });
					_run.Keep(Title(primary), "No version is open to everyone who may see one of them, or the years differ, so the primary version stays as it is.");
					continue;
				}
				if (((BaseItem)val).Id.Equals(((BaseItem)primary).Id))
				{
					continue;
				}
				LoggerExtensions.LogInformation(_log, "MKI Merge: {Title} - primary entry is {Old}px, the {Choice} is {New}px. Rebuilding.", new object[4]
				{
					((BaseItem)primary).Name,
					Width((BaseItem)(object)primary),
					ChoiceText(choice),
					Width((BaseItem)(object)val)
				});
				try
				{
					if (await RebuildAsync(list4, val, dryRun, ct).ConfigureAwait(continueOnCapturedContext: false))
					{
						rebuilt++;
						_run.Rebuild(Title(val), Sizes(list4) + ". " + Size(val) + " plays first instead of " + Size(primary) + ".");
					}
				}
				catch (Exception ex2) when (ex2 is not OperationCanceledException)
				{
					errors++;
					LoggerExtensions.LogError(_log, ex2, "MKI Merge: rebuilding {Title} failed", new object[1] { ((BaseItem)primary).Name });
					_run.Error(Title(primary), "Its primary version could not be changed. The Jellyfin log has the details.");
				}
			}
		}
		progress?.Report(100.0);
		LoggerExtensions.LogInformation(_log, "MKI Merge done: {Merged} merged, {Rebuilt} rebuilt, {Split} split, {Errors} errors{DryRun}", new object[5]
		{
			together,
			rebuilt,
			split,
			errors,
			dryRun ? " (dry run, nothing written)" : string.Empty
		});
		return new Result(work.Count, together, rebuilt, errors);
	}

	private List<Video> Linked(Video primary)
	{
		return (from v in primary.LinkedAlternateVersions.Where((LinkedChild l) => l.ItemId.HasValue && !l.ItemId.Value.Equals(((BaseItem)primary).Id)).Select(delegate(LinkedChild l)
			{
				BaseItem itemById = _library.GetItemById(l.ItemId.Value);
				return (Video)(object)((itemById is Video) ? itemById : null);
			})
			where v != null
			select (v)).ToList();
	}

	// Removes linked versions that someone may open who may not open the primary entry. Local versions (several files in
	// one folder, which Jellyfin links itself) are not touched.
	private async Task<bool> SplitAsync(Video primary, IReadOnlyList<User> users, bool dryRun, CancellationToken ct)
	{
		string expected = Visibility((BaseItem)(object)primary, users);
		List<Video> mismatched = Linked(primary).Where((Video v) => !Covers(expected, Visibility((BaseItem)(object)v, users))).ToList();
		if (mismatched.Count == 0)
		{
			return false;
		}
		LoggerExtensions.LogInformation(_log, "MKI Merge: {Title} - {Count} linked version(s) are open to people who may not see the primary one, unlinking them", new object[2]
		{
			((BaseItem)primary).Name,
			mismatched.Count
		});
		string unlinked = (mismatched.Count == 1 ? "1 version" : mismatched.Count.ToString(CultureInfo.InvariantCulture) + " versions") + " out of the entry, because someone who may open it may not open the primary version.";
		if (dryRun)
		{
			_run.Unlink(Title(primary), unlinked);
			return true;
		}
		HashSet<Guid> removedIds = mismatched.Select((Video v) => ((BaseItem)v).Id).ToHashSet();
		primary = Reload(primary);
		primary.LinkedAlternateVersions = primary.LinkedAlternateVersions.Where((LinkedChild l) => !l.ItemId.HasValue || !removedIds.Contains(l.ItemId.Value)).ToArray();
		await ((BaseItem)primary).UpdateToRepositoryAsync((ItemUpdateType)16, ct).ConfigureAwait(continueOnCapturedContext: false);
		foreach (Video v in mismatched)
		{
			Video item = Reload(v);
			if (item.PrimaryVersionId.HasValue && item.PrimaryVersionId.Value.Equals(((BaseItem)primary).Id))
			{
				item.SetPrimaryVersionId((Guid?)null);
				await ((BaseItem)item).UpdateToRepositoryAsync((ItemUpdateType)16, CancellationToken.None).ConfigureAwait(continueOnCapturedContext: false);
			}
		}
		_run.Unlink(Title(primary), unlinked);
		return true;
	}

	// An entry that points to a primary entry which does not list it (or no longer exists) is hidden from the
	// library or never merged again. That happens when a run is interrupted halfway, or after Jellyfin replaced a
	// primary file. Such entries are released again; the merge below links them anew where that is allowed.
	private async Task<int> FixOrphansAsync(List<Video> movies, bool dryRun, CancellationToken ct)
	{
		int errors = 0;
		foreach (Video v in movies.Where((Video x) => x.PrimaryVersionId.HasValue).ToList())
		{
			ct.ThrowIfCancellationRequested();
			try
			{
				// The list was read before the links were checked; work with the current state only.
				Video item = Reload(v);
				if (!item.PrimaryVersionId.HasValue)
				{
					continue;
				}
				BaseItem itemById = _library.GetItemById(item.PrimaryVersionId.Value);
				Video? primary = (Video?)(object)((itemById is Video) ? itemById : null);
				Guid id = ((BaseItem)item).Id;
				if (primary != null && (primary.LinkedAlternateVersions.Any((LinkedChild l) => l.ItemId.HasValue && l.ItemId.Value.Equals(id)) || _library.GetLocalAlternateVersionIds(primary).Contains(id)))
				{
					continue;
				}
				LoggerExtensions.LogInformation(_log, "MKI Merge: {Title} pointed to a primary entry that does not list it, showing it again", new object[1] { ((BaseItem)item).Name });
				if (!dryRun)
				{
					item.SetPrimaryVersionId((Guid?)null);
					await ((BaseItem)item).UpdateToRepositoryAsync((ItemUpdateType)16, ct).ConfigureAwait(continueOnCapturedContext: false);
				}
				_run.Release(Title(item), "It was hidden behind an entry that does not list it.");
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				errors++;
				LoggerExtensions.LogError(_log, ex, "MKI Merge: checking {Title} failed", new object[1] { ((BaseItem)v).Name });
				_run.Error(Title(v), "Could not be checked. The Jellyfin log has the details.");
			}
		}
		return errors;
	}

	private Video Reload(Video v)
	{
		BaseItem itemById = _library.GetItemById(((BaseItem)v).Id);
		return (Video)(((object)((itemById is Video) ? itemById : null)) ?? ((object)v));
	}

	// Jellyfin keeps favourite, rating and like per entry and shows the primary entry's (played state and the resume
	// point are already read across all versions). So a new primary entry takes these over from the entries it
	// replaces; otherwise a switch from 4K to 1080p would seem to drop every favourite. Only ever adds: a favourite
	// stays a favourite, and a rating or like the new primary entry already has is kept. Nothing is removed from the
	// former entries, so switching back finds them as they were.
	private void CarryOverUserData(Video primary, List<Video> others)
	{
		foreach (User user in _users.GetUsers())
		{
			try
			{
				UserItemData? target = _userData.GetUserData(user, (BaseItem)(object)primary);
				if (target == null)
				{
					continue;
				}
				bool changed = false;
				foreach (Video v in others)
				{
					UserItemData? source = _userData.GetUserData(user, (BaseItem)(object)v);
					if (source == null)
					{
						continue;
					}
					if (source.IsFavorite && !target.IsFavorite)
					{
						target.IsFavorite = true;
						changed = true;
					}
					if (source.Rating.HasValue && !target.Rating.HasValue)
					{
						target.Rating = source.Rating;
						changed = true;
					}
					if (source.Likes.HasValue && !target.Likes.HasValue)
					{
						target.Likes = source.Likes;
						changed = true;
					}
				}
				if (changed)
				{
					_userData.SaveUserData(user, (BaseItem)(object)primary, target, UserDataSaveReason.UpdateUserRating, CancellationToken.None);
				}
			}
			catch (Exception ex)
			{
				LoggerExtensions.LogWarning(_log, ex, "MKI Merge: {Title} - could not carry over favourites and ratings for one user", new object[1] { ((BaseItem)primary).Name });
			}
		}
	}

	private async Task<bool> RebuildAsync(List<Video> all, Video primary, bool dryRun, CancellationToken ct)
	{
		List<Video> others = all.Where((Video x) => !((BaseItem)x).Id.Equals(((BaseItem)primary).Id)).ToList();
		if (others.Count == 0)
		{
			return false;
		}
		string text = string.Join(" + ", from x in all.OrderByDescending(Width)
			select Width((BaseItem)(object)x).ToString(CultureInfo.InvariantCulture) + "px");
		LoggerExtensions.LogInformation(_log, "MKI Merge: {Title} [{Resolutions}] -> primary entry {Width}px", new object[3]
		{
			((BaseItem)primary).Name,
			text,
			Width((BaseItem)(object)primary)
		});
		if (dryRun)
		{
			return true;
		}
		primary = Reload(primary);
		Guid primaryId = ((BaseItem)primary).Id;
		// The full list of versions is worked out before anything is written. A version never lists itself.
		List<LinkedChild> alternateVersions = primary.LinkedAlternateVersions.Where((LinkedChild l) => !l.ItemId.HasValue || !l.ItemId.Value.Equals(primaryId)).ToList();
		List<Video> reloaded = others.Select(Reload).ToList();
		foreach (Video item in reloaded)
		{
			Add(((BaseItem)item).Id);
			foreach (LinkedChild val in item.LinkedAlternateVersions)
			{
				if (val.ItemId.HasValue)
				{
					Add(val.ItemId.Value);
				}
			}
		}
		// The primary entry is written first: saving it already points every listed version to it in the database.
		// The loop below brings the cached entries in line and clears lists the former primary entries kept.
		if (primary.PrimaryVersionId.HasValue)
		{
			primary.SetPrimaryVersionId((Guid?)null);
		}
		primary.LinkedAlternateVersions = alternateVersions.ToArray();
		await ((BaseItem)primary).UpdateToRepositoryAsync((ItemUpdateType)16, ct).ConfigureAwait(continueOnCapturedContext: false);
		// Every listed version points to the new primary entry, including versions taken over from a former one.
		foreach (LinkedChild l in alternateVersions.Where((LinkedChild x) => x.ItemId.HasValue).ToList())
		{
			BaseItem itemById = _library.GetItemById(l.ItemId!.Value);
			Video? item = (Video?)(object)((itemById is Video) ? itemById : null);
			if (item == null || (item.PrimaryVersionId.HasValue && item.PrimaryVersionId.Value.Equals(primaryId) && item.LinkedAlternateVersions.Length == 0))
			{
				continue;
			}
			item.SetPrimaryVersionId((Guid?)primaryId);
			item.LinkedAlternateVersions = Array.Empty<LinkedChild>();
			await ((BaseItem)item).UpdateToRepositoryAsync((ItemUpdateType)16, CancellationToken.None).ConfigureAwait(continueOnCapturedContext: false);
		}
		CarryOverUserData(primary, reloaded);
		return true;
		void Add(Guid id)
		{
			if (!id.Equals(primaryId) && !alternateVersions.Any((LinkedChild l) => l.ItemId.HasValue && l.ItemId.Value.Equals(id)))
			{
				alternateVersions.Add(new LinkedChild
				{
					ItemId = id
				});
			}
		}
	}
}
