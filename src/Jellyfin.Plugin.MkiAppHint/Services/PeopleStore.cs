using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiAppHint.Services;

// Who saw the hint when, and who does not want it again. By user and not by browser, so "don't show again" holds
// everywhere.
public sealed class PeopleStore : IDisposable
{
	private readonly ConcurrentDictionary<Guid, Person> _people;

	private readonly SavedFile _file;

	public PeopleStore(IApplicationPaths paths, ILogger<PeopleStore> logger)
	{
		_file = new SavedFile(Path.Combine(paths.PluginConfigurationsPath, "MkiAppHint", "people.json"), () => _people!.ToDictionary(p => p.Key, p => p.Value), logger);
		_people = new ConcurrentDictionary<Guid, Person>((_file.Load<Dictionary<Guid, Person>>() ?? new Dictionary<Guid, Person>()).Where(p => p.Value != null));
	}

	// Whether this person may see the hint now.
	public bool IsDue(Guid userId, int days)
	{
		var p = Get(userId);
		return !p.Never && (p.LastShown == null || DateTime.UtcNow - p.LastShown.Value >= TimeSpan.FromDays(days));
	}

	public Person Get(Guid userId) => _people.TryGetValue(userId, out var p) ? p : Person.New;

	public void Shown(Guid userId) => Change(userId, p => p with { LastShown = DateTime.UtcNow, Shown = p.Shown + 1 });

	public void Opened(Guid userId) => Change(userId, p => p with { LastOpened = DateTime.UtcNow });

	public void Never(Guid userId) => Change(userId, p => p with { Never = true });

	// Everyone can see it again, also those who said no.
	public void Clear()
	{
		_people.Clear();
		_file.Changed();
	}

	public void Dispose() => _file.Dispose();

	private void Change(Guid userId, Func<Person, Person> change)
	{
		_people.AddOrUpdate(userId, _ => change(Person.New), (_, p) => change(p));
		_file.Changed();
	}
}

public sealed record Person(DateTime? LastShown, DateTime? LastOpened, int Shown, bool Never)
{
	public static readonly Person New = new(null, null, 0, false);
}
