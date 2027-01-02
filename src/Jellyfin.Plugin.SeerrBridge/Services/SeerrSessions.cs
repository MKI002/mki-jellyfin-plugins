using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrBridge.Services;

// The Seerr sessions single sign-on has opened.
//
// The rule: a Seerr session belongs to exactly one Jellyfin sign-in and never outlives it. When that sign-in ends, by
// signing out, a password change, a removed device, a disabled or deleted account, the Seerr session is ended in Seerr
// itself, not just forgotten by the browser.
public sealed class SeerrSessions : IHostedService, IDisposable
{
	public enum State
	{
		// Signed in to Seerr as this user.
		Ok,

		// The user has signed out inside Seerr. Not signed in again until Requests is opened anew.
		Ended,

		// Nothing open for this sign-in, for example after a restart of Jellyfin.
		None,

		// The browser holds the session of somebody else.
		Other,

		// Seerr does not answer right now. The session is kept.
		Unreachable
	}

	private sealed class Entry
	{
		public Entry(Guid user, string session)
		{
			User = user;
			Session = session;
		}

		public Guid User { get; }

		public string Session { get; }

		public DateTime OpenedAt { get; } = DateTime.UtcNow;

		public volatile bool Ended;

		// When a page last had Seerr on screen with it.
		public long SeenAt = Environment.TickCount64;
	}

	private const int OpensPerWindow = 60;

	private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

	private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(10);

	// Longer than the cookie lives. After that no browser can still be using it.
	private static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);

	// Seerr itself forgets a session after 30 days.
	private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(30);

	private static readonly TimeSpan GateTime = TimeSpan.FromSeconds(20);

	private readonly SeerrClient _seerr;

	private readonly IDeviceManager _devices;

	private readonly IUserManager _users;

	private readonly ISessionManager _jellyfinSessions;

	private readonly IApplicationPaths _paths;

	private readonly ILogger<SeerrSessions> _logger;

	// Fingerprint of the Jellyfin token -> its Seerr session. The token itself is never kept here.
	private readonly ConcurrentDictionary<string, Entry> _open = new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);

	// One sign-on at a time per Jellyfin sign-in. A few unrelated ones share a gate, which only makes them wait.
	private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

	private readonly object _fileLock = new object();

	// Sessions Seerr has not confirmed the end of yet, and since when.
	private readonly ConcurrentDictionary<string, DateTime> _toEnd = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

	private readonly Dictionary<Guid, Queue<DateTime>> _recent = new Dictionary<Guid, Queue<DateTime>>();

	private readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 1);

	private readonly CancellationTokenSource _stop = new CancellationTokenSource();

	private Task _loop = Task.CompletedTask;

	public SeerrSessions(SeerrClient seerr, IDeviceManager devices, IUserManager users, ISessionManager jellyfinSessions, IApplicationPaths paths, ILogger<SeerrSessions> logger)
	{
		_seerr = seerr;
		_devices = devices;
		_users = users;
		_jellyfinSessions = jellyfinSessions;
		_paths = paths;
		_logger = logger;
	}

	private static bool SwitchedOn
	{
		get
		{
			PluginConfiguration c = Plugin.Instance?.Configuration ?? new PluginConfiguration();
			return c.Enabled && c.EnableSso;
		}
	}

	private static string Fingerprint(string token)
	{
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
	}

	// Signs the user in to Seerr, or hands back the session this sign-in already has there.
	public async Task<(string? Session, string Text)> OpenAsync(Guid user, string name, string token)
	{
		string key = Fingerprint(token);
		SemaphoreSlim gate = _gates[Convert.ToInt32(key.Substring(0, 2), 16) % _gates.Length];
		if (!await gate.WaitAsync(GateTime).ConfigureAwait(false))
		{
			return (null, "Seerr is too slow");
		}
		try
		{
			if (_open.TryGetValue(key, out Entry? entry) && !entry.Ended && entry.User == user)
			{
				(bool known, Guid owner) = await _seerr.SessionUserAsync(entry.Session).ConfigureAwait(false);
				// Not when the Jellyfin sign-in, or this session, ended while Seerr was answering.
				if ((!known || owner == user) && Alive(user, key) && IsCurrent(key, entry))
				{
					entry.SeenAt = Environment.TickCount64;
					return (entry.Session, "signed in");
				}
			}
			Drop(key);
			if (!Allowed(user))
			{
				return (null, "Too many sign-ins in a short time");
			}
			(bool ready, string why) = await _seerr.EnsureAccountAsync(user).ConfigureAwait(false);
			if (!ready)
			{
				_logger.LogInformation("No single sign-on to Seerr for {User}: {Reason}", name, why);
				return (null, why);
			}
			(string? session, string text) = await _seerr.SignInAsync(name, SsoBridge.Issue(user, name)).ConfigureAwait(false);
			if (session == null)
			{
				return (null, text);
			}
			// Seerr has the last word on who it signed in.
			(bool sure, Guid signedIn) = await _seerr.SessionUserAsync(session).ConfigureAwait(false);
			if (!sure || signedIn != user)
			{
				_logger.LogWarning("Seerr signed in a different account than {User}; the session was thrown away", name);
				EndInSeerr(session);
				return (null, "Seerr signed in a different account");
			}
			_open[key] = new Entry(user, session);
			Save();
			// The Jellyfin sign-in may have ended while Seerr was answering.
			if (!Alive(user, key) || !SwitchedOn || _stop.IsCancellationRequested)
			{
				Drop(key);
				return (null, "The Jellyfin sign-in has ended");
			}
			return (session, "signed in");
		}
		finally
		{
			gate.Release();
		}
	}

	// How things stand for a page that shows Seerr. The cookies are the Seerr sessions the browser sent along.
	public async Task<(State State, string? Session)> CheckAsync(Guid user, string token, IReadOnlyCollection<string> cookies)
	{
		string key = Fingerprint(token);
		if (_open.Values.Any(e => e.User != user && !e.Ended && cookies.Contains(e.Session)))
		{
			return (State.Other, null);
		}
		if (!_open.TryGetValue(key, out Entry? entry) || entry.User != user)
		{
			return (State.None, null);
		}
		if (entry.Ended)
		{
			return (State.Ended, null);
		}
		(bool known, Guid owner) = await _seerr.SessionUserAsync(entry.Session).ConfigureAwait(false);
		entry.SeenAt = Environment.TickCount64;
		if (known && owner != user)
		{
			entry.Ended = true;
			EndInSeerr(entry.Session);
			return (State.Ended, null);
		}
		// It can have been ended while Seerr was answering.
		if (!Alive(user, key) || !IsCurrent(key, entry))
		{
			return (State.None, null);
		}
		return (known ? State.Ok : State.Unreachable, entry.Session);
	}

	// Ends the sessions this browser holds, all of them or only those of one user. Holding the cookie is the proof: it
	// could be used to sign out anyway. Returns false when a session of somebody else was left alone.
	public async Task<bool> EndAsync(IReadOnlyCollection<string> cookies, Guid? only, bool wait)
	{
		bool all = true;
		foreach (KeyValuePair<string, Entry> e in _open.ToArray())
		{
			if (!cookies.Contains(e.Value.Session) || e.Value.Ended)
			{
				continue;
			}
			if (only.HasValue && only.Value != e.Value.User)
			{
				all = false;
			}
			else if (_open.TryRemove(e))
			{
				KeyValuePair<string, DateTime> end = new KeyValuePair<string, DateTime>(e.Value.Session, DateTime.UtcNow);
				_toEnd[end.Key] = end.Value;
				if (wait)
				{
					await EndOneAsync(end).ConfigureAwait(false);
				}
				Wake();
			}
		}
		return all;
	}

	// Ends whatever Seerr sessions a browser still has in parent-domain cookies but that are not known here: those from
	// before 1.7, which were good for 30 days.
	public async Task EndUnknownAsync(IReadOnlyCollection<string> cookies)
	{
		foreach (string session in cookies.Where(c => _open.Values.All(e => e.Session != c)))
		{
			if (await _seerr.SignOutAsync(session).ConfigureAwait(false) == null)
			{
				return;
			}
		}
	}

	private bool IsCurrent(string key, Entry entry)
	{
		return _open.TryGetValue(key, out Entry? now) && ReferenceEquals(now, entry) && !entry.Ended;
	}

	private void Drop(string key)
	{
		if (_open.TryRemove(key, out Entry? entry) && !entry.Ended)
		{
			EndInSeerr(entry.Session);
		}
	}

	private void EndInSeerr(string session)
	{
		_toEnd[session] = DateTime.UtcNow;
		Wake();
	}

	private bool Allowed(Guid user)
	{
		lock (_recent)
		{
			DateTime now = DateTime.UtcNow;
			if (!_recent.TryGetValue(user, out Queue<DateTime>? list))
			{
				_recent[user] = list = new Queue<DateTime>();
			}
			while (list.Count > 0 && now - list.Peek() > Window)
			{
				list.Dequeue();
			}
			if (list.Count >= OpensPerWindow)
			{
				return false;
			}
			list.Enqueue(now);
			return true;
		}
	}

	// Whether the Jellyfin sign-in behind a session still stands.
	private bool Alive(Guid userId, string key)
	{
		User? user = _users.GetUserById(userId);
		return user != null && !user.HasPermission(PermissionKind.IsDisabled)
			&& _devices.GetDevices(new DeviceQuery { UserId = userId }).Items.Any(d => d.AccessToken != null && Fingerprint(d.AccessToken) == key);
	}

	private void Wake()
	{
		try
		{
			if (_wake.CurrentCount == 0)
			{
				_wake.Release();
			}
		}
		catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
		{
			// Already awake, or shutting down.
		}
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		_jellyfinSessions.SessionEnded += OnSessionEnded;
		_users.OnUserUpdated += OnUserUpdated;
		Restore();
		_loop = Task.Run(LoopAsync, CancellationToken.None);
		return Task.CompletedTask;
	}

	private void OnSessionEnded(object? sender, SessionEventArgs e)
	{
		Wake();
	}

	private void OnUserUpdated(object? sender, Jellyfin.Data.Events.GenericEventArgs<User> e)
	{
		Wake();
	}

	private async Task LoopAsync()
	{
		await RemoveOldTokensAsync().ConfigureAwait(false);
		while (!_stop.IsCancellationRequested)
		{
			try
			{
				Sweep();
				await EndPendingAsync().ConfigureAwait(false);
				Save();
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "Checking the Seerr sessions failed");
			}
			try
			{
				await _wake.WaitAsync(SweepEvery, _stop.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return;
			}
		}
	}

	private void Sweep()
	{
		bool on = SwitchedOn;
		foreach (KeyValuePair<string, Entry> e in _open.ToArray())
		{
			bool idle = !e.Value.Ended && Environment.TickCount64 - e.Value.SeenAt > Idle.TotalMilliseconds;
			if ((!on || idle || !Alive(e.Value.User, e.Key)) && _open.TryRemove(e) && !e.Value.Ended)
			{
				_toEnd[e.Value.Session] = DateTime.UtcNow;
			}
		}
	}

	private async Task EndPendingAsync()
	{
		foreach (KeyValuePair<string, DateTime> e in _toEnd.ToArray())
		{
			if (await EndOneAsync(e).ConfigureAwait(false) == null)
			{
				// Seerr is not answering: no point in asking for each of them. The next round tries again.
				return;
			}
		}
	}

	private async Task<bool?> EndOneAsync(KeyValuePair<string, DateTime> e)
	{
		bool? ended = await _seerr.SignOutAsync(e.Key).ConfigureAwait(false);
		if (ended == true || DateTime.UtcNow - e.Value > GiveUpAfter)
		{
			_toEnd.TryRemove(e);
		}
		return ended;
	}

	// The sessions open right now are also kept in a file that only Jellyfin can read. The folder stays the same when
	// the plugin is updated. It serves one purpose: after a crash they are ended at the next start.
	private string StorePath => Path.Combine(_paths.PluginConfigurationsPath, "Jellyfin.Plugin.SeerrBridge.sessions.json");

	private string? _saved;

	private void Save()
	{
		lock (_fileLock)
		{
			try
			{
				string path = StorePath;
				Dictionary<string, DateTime> all = new Dictionary<string, DateTime>(StringComparer.Ordinal);
				foreach (KeyValuePair<string, DateTime> e in _toEnd)
				{
					all[e.Key] = e.Value;
				}
				foreach (Entry e in _open.Values.Where(e => !e.Ended))
				{
					all.TryAdd(e.Session, e.OpenedAt);
				}
				string json = JsonSerializer.Serialize(all.OrderBy(e => e.Key, StringComparer.Ordinal).ToDictionary(e => e.Key, e => e.Value));
				if (json == _saved || (_saved == null && json == "{}" && !File.Exists(path)))
				{
					return;
				}
				Directory.CreateDirectory(Path.GetDirectoryName(path)!);
				string temp = path + ".tmp";
				FileStreamOptions options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
				if (!OperatingSystem.IsWindows())
				{
					options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
				}
				using (StreamWriter writer = new StreamWriter(temp, options))
				{
					writer.Write(json);
				}
				File.Move(temp, path, overwrite: true);
				_saved = json;
			}
			catch (Exception ex)
			{
				_logger.LogWarning("Could not store the open Seerr sessions: {Reason}", ex.Message);
			}
		}
	}

	private void Restore()
	{
		try
		{
			string path = StorePath;
			if (!File.Exists(path))
			{
				return;
			}
			string json = File.ReadAllText(path);
			foreach (KeyValuePair<string, DateTime> e in JsonSerializer.Deserialize<Dictionary<string, DateTime>>(json) ?? new Dictionary<string, DateTime>())
			{
				if (SeerrClient.IsSession(e.Key))
				{
					_toEnd.TryAdd(e.Key, e.Value);
				}
			}
		}
		catch (Exception ex)
		{
			_logger.LogWarning("Could not read the Seerr sessions of the last run: {Reason}", ex.Message);
		}
	}

	// Earlier versions handed Seerr a Jellyfin token of its own for every sign-on. Nothing uses them any more.
	private async Task RemoveOldTokensAsync()
	{
		try
		{
			List<Device> old = _devices.GetDevices(new DeviceQuery()).Items
				.Where(d => d.DeviceId != null && d.DeviceId == "seerrbridge-" + d.UserId.ToString("N"))
				.ToList();
			foreach (Device device in old)
			{
				await _jellyfinSessions.Logout(device).ConfigureAwait(false);
			}
			if (old.Count > 0)
			{
				_logger.LogInformation("Removed {Count} Jellyfin sign-ins that earlier versions had opened for Seerr", old.Count);
			}
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Removing old sign-ins for Seerr failed");
		}
	}

	public async Task StopAsync(CancellationToken cancellationToken)
	{
		_jellyfinSessions.SessionEnded -= OnSessionEnded;
		_users.OnUserUpdated -= OnUserUpdated;
		await _stop.CancelAsync().ConfigureAwait(false);
		// What is open now is not known after a restart, so it ends here.
		foreach (KeyValuePair<string, Entry> e in _open.ToArray())
		{
			if (_open.TryRemove(e) && !e.Value.Ended)
			{
				_toEnd[e.Value.Session] = DateTime.UtcNow;
			}
		}
		await Task.WhenAny(Task.WhenAll(_toEnd.ToArray().Select(EndOneAsync)), Task.Delay(TimeSpan.FromSeconds(4), CancellationToken.None)).ConfigureAwait(false);
		// Whatever Seerr did not confirm is ended after the next start.
		Save();
	}

	public void Dispose()
	{
		_stop.Dispose();
		_wake.Dispose();
	}
}
