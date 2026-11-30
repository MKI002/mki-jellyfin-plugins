using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.MkiPasswordPolicy.Services;

// Limits failed attempts on the anonymous change endpoints per client address, on top of Jellyfin's own lockout.
public class Throttle
{
	public const int MaxFailures = 10;

	public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

	private readonly ConcurrentDictionary<string, Queue<DateTime>> _failures = new();

	public bool Blocked(string ip)
	{
		if (!_failures.TryGetValue(ip, out var list))
		{
			return false;
		}
		lock (list)
		{
			Prune(list);
			return list.Count >= MaxFailures;
		}
	}

	public void Fail(string ip)
	{
		var list = _failures.GetOrAdd(ip, _ => new Queue<DateTime>());
		lock (list)
		{
			Prune(list);
			list.Enqueue(DateTime.UtcNow);
		}
		if (_failures.Count > 10000)
		{
			foreach (var stale in _failures.Where(e => e.Value.Count == 0 || e.Value.Peek() < DateTime.UtcNow - Window).Select(e => e.Key).ToList())
			{
				_failures.TryRemove(stale, out _);
			}
		}
	}

	private static void Prune(Queue<DateTime> list)
	{
		while (list.Count > 0 && list.Peek() < DateTime.UtcNow - Window)
		{
			list.Dequeue();
		}
	}
}
