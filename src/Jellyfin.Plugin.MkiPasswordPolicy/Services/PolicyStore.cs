using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiPasswordPolicy.Services;

// Per-user state lives in its own file so saving the settings page never overwrites it.
public class PolicyStore
{
	private readonly object _lock = new();

	private readonly ILogger<PolicyStore> _logger;

	private Dictionary<Guid, UserState>? _states;

	// Users with an open change request; checked on every request, so kept as a cheap lookup.
	private volatile HashSet<Guid> _pending = new();

	public PolicyStore(ILogger<PolicyStore> logger)
	{
		_logger = logger;
	}

	private static string FilePath => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "users.json");

	public UserState Get(Guid userId)
	{
		lock (_lock)
		{
			return Copy(Load().GetValueOrDefault(userId) ?? new UserState { UserId = userId });
		}
	}

	public bool MustChange(Guid userId)
	{
		EnsureLoaded();
		return _pending.Contains(userId);
	}

	public bool AnyMustChange()
	{
		EnsureLoaded();
		return _pending.Count > 0;
	}

	// Users with an open change request. The set is replaced on every change, never modified, so it can be handed out.
	public IReadOnlyCollection<Guid> OpenUsers()
	{
		EnsureLoaded();
		return _pending;
	}

	// True when existing sessions of the user must be refused now.
	public bool SessionsBlocked(Guid userId)
	{
		if (!MustChange(userId))
		{
			return false;
		}
		var s = Get(userId);
		return s.MustChange && (s.EnforceAfterUtc == null || s.EnforceAfterUtc <= DateTime.UtcNow);
	}

	public void Require(Guid userId, string reason, TimeSpan grace, bool notice = false, string? changeUrl = null)
	{
		Change(userId, s =>
		{
			var deadline = DateTime.UtcNow + grace;
			if (!s.MustChange)
			{
				s.RequiredSinceUtc = DateTime.UtcNow;
				s.EnforceAfterUtc = deadline;
				s.Notice = notice;
			}
			else if (s.EnforceAfterUtc != null && deadline < s.EnforceAfterUtc)
			{
				// A second request can only bring the deadline forward, never push it back.
				s.EnforceAfterUtc = deadline;
				s.Notice = s.Notice && notice;
			}
			s.MustChange = true;
			s.Reason = reason;
			s.ChangeUrl = changeUrl ?? s.ChangeUrl;
		});
	}

	// Blocks the user right away, ending any notice period or grace time.
	public void RequireNow(Guid userId, string reason)
	{
		Change(userId, s =>
		{
			s.RequiredSinceUtc ??= DateTime.UtcNow;
			s.EnforceAfterUtc = DateTime.UtcNow;
			s.Notice = false;
			s.MustChange = true;
			s.Reason = reason;
		});
	}

	// A locked account without a password got one from someone else (administrator, reset PIN): it is now a temporary one.
	public void PasswordGivenToLocked(Guid userId)
	{
		if (MustChange(userId) && Get(userId).Reason == "nopassword")
		{
			Change(userId, s => s.Reason = "temporary");
		}
	}

	// True when the user is blocked right now, with no notice period or grace time left.
	public bool BlockedNow(Guid userId) => SessionsBlocked(userId);

	// True while the user is in a notice period: still allowed in, but reminded.
	public bool InNotice(Guid userId)
	{
		if (!MustChange(userId))
		{
			return false;
		}
		var s = Get(userId);
		return s.MustChange && s.Notice && s.EnforceAfterUtc > DateTime.UtcNow;
	}

	public void Release(Guid userId)
	{
		Change(userId, s =>
		{
			s.MustChange = false;
			s.Reason = null;
			s.RequiredSinceUtc = null;
			s.EnforceAfterUtc = null;
			s.Notice = false;
			s.ChangeUrl = null;
		});
	}

	// Any password change: the new password is unchecked until a checked path says otherwise.
	public void MarkChanged(Guid userId)
	{
		Change(userId, s =>
		{
			s.LastChangedUtc = DateTime.UtcNow;
			s.VerifiedRules = null;
			s.KnownEmpty = false;
		});
	}

	public void RestartClock(Guid userId)
	{
		Change(userId, s => s.LastChangedUtc = DateTime.UtcNow);
	}

	public void MarkVerified(Guid userId, RuleSnapshot rules)
	{
		Change(userId, s => s.VerifiedRules = rules);
	}

	public void MarkEmpty(Guid userId)
	{
		Change(userId, s =>
		{
			s.VerifiedRules = null;
			s.KnownEmpty = true;
		});
	}



	// Users without a known change date count from the first time the plugin saw them, so expiry never hits everyone at once after install.
	public DateTime LastChangedOrBaseline(Guid userId)
	{
		lock (_lock)
		{
			var s = Load().GetValueOrDefault(userId);
			if (s?.LastChangedUtc is DateTime known)
			{
				return known;
			}
		}
		RestartClock(userId);
		return DateTime.UtcNow;
	}

	public void Remove(Guid userId)
	{
		lock (_lock)
		{
			if (Load().Remove(userId))
			{
				_pending = _states!.Values.Where(x => x.MustChange).Select(x => x.UserId).ToHashSet();
				Save();
			}
		}
	}

	private void Change(Guid userId, Action<UserState> change)
	{
		lock (_lock)
		{
			var states = Load();
			if (!states.TryGetValue(userId, out var s))
			{
				s = new UserState { UserId = userId };
				states[userId] = s;
			}
			change(s);
			_pending = states.Values.Where(x => x.MustChange).Select(x => x.UserId).ToHashSet();
			Save();
		}
	}

	private void EnsureLoaded()
	{
		if (_states == null)
		{
			lock (_lock)
			{
				Load();
			}
		}
	}

	private Dictionary<Guid, UserState> Load()
	{
		if (_states != null)
		{
			return _states;
		}
		try
		{
			if (File.Exists(FilePath))
			{
				var list = JsonSerializer.Deserialize<List<UserState>>(File.ReadAllText(FilePath)) ?? new List<UserState>();
				_states = list.ToDictionary(s => s.UserId);
				_pending = list.Where(s => s.MustChange).Select(s => s.UserId).ToHashSet();
				return _states;
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Could not read user states from {File} - starting empty", FilePath);
		}
		_states = new Dictionary<Guid, UserState>();
		return _states;
	}

	private void Save()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			string tmp = FilePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(_states!.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
			File.Move(tmp, FilePath, overwrite: true);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Could not save user states");
		}
	}

	private static UserState Copy(UserState s) => new()
	{
		UserId = s.UserId,
		MustChange = s.MustChange,
		Reason = s.Reason,
		RequiredSinceUtc = s.RequiredSinceUtc,
		LastChangedUtc = s.LastChangedUtc,
		EnforceAfterUtc = s.EnforceAfterUtc,
		Notice = s.Notice,
		ChangeUrl = s.ChangeUrl,
		VerifiedRules = s.VerifiedRules,
		KnownEmpty = s.KnownEmpty
	};
}
