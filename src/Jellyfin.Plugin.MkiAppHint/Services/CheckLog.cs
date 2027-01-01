using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.MkiAppHint.Services;

// The last playbacks that were checked and what came out, for the settings page (administrators only). In memory: it
// starts empty when Jellyfin starts.
public class CheckLog
{
	private const int MaxEntries = 50;

	// Device names come from the player's own request headers: kept short.
	private const int MaxName = 100;

	private static readonly TimeSpan Repeat = TimeSpan.FromMinutes(30);

	private readonly object _lock = new();

	private readonly LinkedList<Check> _entries = new();

	// The same result for the same person, device and video within half an hour is one playback.
	public void Add(Check check)
	{
		lock (_lock)
		{
			check = check with { DeviceName = Cut(check.DeviceName), ItemName = Cut(check.ItemName) };
			if (_entries.Any(e => e.Code == check.Code && e.UserName == check.UserName && e.DeviceName == check.DeviceName && e.ItemName == check.ItemName && check.At - e.At < Repeat))
			{
				return;
			}
			_entries.AddFirst(check);
			if (_entries.Count > MaxEntries)
			{
				_entries.RemoveLast();
			}
		}
	}

	public List<Check> All()
	{
		lock (_lock)
		{
			return _entries.ToList();
		}
	}

	private static string Cut(string? text) => text == null ? string.Empty : text.Length > MaxName ? text[..(MaxName - 1)] + "…" : text;
}

public sealed record Check(DateTime At, string UserName, string DeviceName, string Platform, string ItemName, string Code, IReadOnlyList<string> Reasons);
