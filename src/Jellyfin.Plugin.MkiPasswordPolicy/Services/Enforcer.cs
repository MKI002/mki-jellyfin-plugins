using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiPasswordPolicy.Services;

public class Enforcer
{
	public const string DefaultNotifyText = "Your administrator requires a new password. You will be signed out shortly. Set your new password the next time you sign in from a browser, or here: {url}";

	public const string DefaultNoticeText = "Your administrator requires a new password by {date}. Until then everything works as usual. Set it on your phone or computer here: {url}";

	// Reminders during notice periods: session id -> (user, device name, sent at, web). "Web" sessions run the
	// plugin's own script, which shows its popup itself, so they get no server message on top.
	private readonly ConcurrentDictionary<string, (Guid User, string Device, DateTime Sent, bool Web)> _reminded = new();

	private readonly PolicyStore _store;

	private readonly IUserManager _users;

	private readonly ISessionManager _sessions;

	private readonly WebPatcher _patcher;

	private readonly IDeviceManager _devices;

	private readonly ILogger<Enforcer> _logger;

	public Enforcer(PolicyStore store, IUserManager users, ISessionManager sessions, WebPatcher patcher, IDeviceManager devices, ILogger<Enforcer> logger)
	{
		_store = store;
		_users = users;
		_sessions = sessions;
		_patcher = patcher;
		_devices = devices;
		_logger = logger;
	}

	public static bool IsAdmin(User user) => user.HasPermission(PermissionKind.IsAdministrator);

	public static bool IsExempt(User user) => Plugin.Config.ExemptAdministrators && IsAdmin(user);

	// Flags the users and tells their open apps. Without a notice period every device is signed out after the
	// grace time; with one the users keep access until the deadline and every app they open is reminded.
	public int Require(IEnumerable<Guid> userIds, string reason, string changeUrl, int noticeDays = 0)
	{
		// Guest accounts of MKI Guest Pass have no password to change.
		var ids = userIds.Distinct().Where(id => _users.GetUserById(id) is { } u && !Policy.IsGuest(u)).ToList();
		if (ids.Count == 0)
		{
			return 0;
		}
		var c = Plugin.Config;
		bool deadline = noticeDays > 0;
		int grace = c.NotifySessions ? Math.Clamp(c.GraceSeconds, 0, 300) : 0;
		foreach (var id in ids)
		{
			_store.Require(id, reason, deadline ? TimeSpan.FromDays(noticeDays) : TimeSpan.FromSeconds(grace), deadline, changeUrl);
		}
		_patcher.Sync();
		_logger.LogInformation("New password required from {Count} user(s), reason {Reason}, notice {Days} day(s)", ids.Count, reason, noticeDays);
		// Accounts without any password get no notice period and no grace time.
		var without = ids.Select(id => _users.GetUserById(id)).Where(u => u != null && EnforceNoPassword(u)).Select(u => u!.Id).ToList();
		ids = ids.Except(without).ToList();

		if (deadline)
		{
			// A short head start lets the plugin's own popup in web-based apps report itself first.
			_ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => Remind(), TaskScheduler.Default);
			return ids.Count + without.Count;
		}
		if (c.NotifySessions)
		{
			string text = (string.IsNullOrWhiteSpace(c.NotifyText) ? DefaultNotifyText : c.NotifyText).Replace("{url}", changeUrl, StringComparison.OrdinalIgnoreCase);
			foreach (var session in _sessions.Sessions.Where(s => ids.Contains(s.UserId)).ToList())
			{
				_ = Notify(session.Id, text);
			}
		}
		_ = SignOut(ids, grace);
		return ids.Count + without.Count;
	}

	// An account without any password that has rules or an open request is blocked right away, on every sign-in path,
	// until a password is set. Returns true when this call blocked it.
	public bool EnforceNoPassword(User user)
	{
		if (!Policy.HasNoPassword(user) || _store.BlockedNow(user.Id))
		{
			return false;
		}
		if (!_store.MustChange(user.Id) && Policy.RulesFor(user) == null)
		{
			return false;
		}
		_store.RequireNow(user.Id, "nopassword");
		_patcher.Sync();
		_logger.LogInformation("{User} has no password: blocked until one is set", user.Username);
		_ = SignOutEverywhere(user.Id);
		return true;
	}

	// A password someone else knows (set by an administrator, a temporary password, a reset PIN) has to be replaced
	// by the user at the next sign-in. Their devices are signed out right away.
	public void RequireOwnPassword(User user, string reason)
	{
		if (Policy.IsGuest(user))
		{
			return;
		}
		_store.RequireNow(user.Id, reason);
		_patcher.Sync();
		_logger.LogInformation("{User} must replace a password set by someone else ({Reason})", user.Username, reason);
		_ = SignOutEverywhere(user.Id);
	}

	// Sets a random temporary password that meets the user's rules and returns it once. Only Jellyfin keeps it, as a hash.
	public async Task<string> SetTemporaryPassword(User user)
	{
		if (Policy.IsGuest(user))
		{
			throw new InvalidOperationException("Guest accounts of MKI Guest Pass have no password");
		}
		var rules = Policy.RulesFor(user);
		string password;
		int attempt = 0;
		do
		{
			password = TemporaryPasswords.Create(rules?.MinLength ?? 0);
		}
		while (rules != null && PasswordRules.Check(password, user.Username, rules).Count > 0 && ++attempt < 50);
		if (rules != null && PasswordRules.Check(password, user.Username, rules).Count > 0)
		{
			throw new InvalidOperationException("Could not create a temporary password that meets the user's rules");
		}
		await _users.ChangePassword(user.Id, password).ConfigureAwait(false);
		RequireOwnPassword(user, "temporary");
		return password;
	}

	// After a temporary password: undo Jellyfin's lockout, but only the parts the administrator ticked. Runs after the
	// password is set and the user must replace it, so a re-enabled account can do nothing but set its own password.
	// Reads the user fresh after the password change, so the new password hash is never overwritten with an old copy.
	// A failure is reported, never thrown: the password is already set and must still reach the administrator.
	public async Task<UnlockResult> UnlockAfterTemporaryPassword(Guid userId, bool resetFailedSignIns, bool enableAccount)
	{
		var result = new UnlockResult();
		if (!resetFailedSignIns && !enableAccount)
		{
			return result;
		}
		try
		{
			var user = _users.GetUserById(userId);
			if (user == null)
			{
				result.UnlockFailed = true;
				return result;
			}
			// Never enable an account whose forced password change is not in force (for example when it could not be saved).
			if (enableAccount && !_store.SessionsBlocked(userId))
			{
				_logger.LogWarning("Not enabling {User}: the required password change is not in force", user.Username);
				result.UnlockFailed = true;
				return result;
			}
			bool reset = resetFailedSignIns && user.InvalidLoginAttemptCount != 0;
			bool enable = enableAccount && user.HasPermission(PermissionKind.IsDisabled);
			if (reset)
			{
				user.InvalidLoginAttemptCount = 0;
			}
			if (enable)
			{
				user.SetPermission(PermissionKind.IsDisabled, false);
			}
			if (reset || enable)
			{
				// Not UpdatePolicyAsync: Jellyfin's policy copy leaves out some permissions (lyric management) and would reset them.
				await _users.UpdateUserAsync(user).ConfigureAwait(false);
				_logger.LogInformation("{User}: {Changes} with the temporary password", user.Username, reset && enable ? "failed sign-ins reset and account enabled" : reset ? "failed sign-ins reset" : "account enabled");
			}
			result.FailedSignInsReset = resetFailedSignIns;
			result.AccountEnabled = enableAccount;
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Could not unlock the account after a temporary password");
			result.UnlockFailed = true;
		}
		return result;
	}

	// Applies EnforceNoPassword to everyone. Does nothing while the plugin is switched off.
	public void SweepNoPassword()
	{
		if (!Policy.Configured(Plugin.Config) && !_store.AnyMustChange())
		{
			return;
		}
		foreach (var user in _users.GetUsers().ToList())
		{
			EnforceNoPassword(user);
		}
	}

	// The plugin's popup was shown in this web-based app: no server message for these sessions.
	public void MarkWeb(Guid userId, string? deviceId)
	{
		foreach (var session in _sessions.Sessions.Where(s => s.UserId == userId && (deviceId == null || s.DeviceId == deviceId)).ToList())
		{
			_reminded[session.Id] = (userId, string.IsNullOrEmpty(session.DeviceName) ? session.Client : session.DeviceName, DateTime.UtcNow, true);
		}
	}

	// Sends the notice to every connected app of a user in a notice period: once right away, then again at most
	// once a day per device and only after the app was used since. Runs on a timer, so an app opened days later still gets it.
	public void Remind()
	{
		foreach (var stale in _reminded.Where(e => !_store.InNotice(e.Value.User)).ToList())
		{
			_reminded.TryRemove(stale.Key, out _);
		}
		if (!_store.AnyMustChange())
		{
			return;
		}
		foreach (var session in _sessions.Sessions.ToList())
		{
			if (session.UserId == Guid.Empty || session.SessionControllers.Count == 0 || !_store.InNotice(session.UserId))
			{
				continue;
			}
			if (_reminded.TryGetValue(session.Id, out var last)
				&& (last.Web || DateTime.UtcNow - last.Sent < TimeSpan.FromHours(20) || session.LastActivityDate <= last.Sent.AddMinutes(1)))
			{
				continue;
			}
			var s = _store.Get(session.UserId);
			string date = s.EnforceAfterUtc!.Value.ToLocalTime().ToString("dddd, d MMMM yyyy, HH:mm", CultureInfo.InvariantCulture);
			var c = Plugin.Config;
			string text = (string.IsNullOrWhiteSpace(c.NotifyText) ? DefaultNoticeText : c.NotifyText)
				.Replace("{url}", s.ChangeUrl ?? "/MkiPasswordPolicy/Change", StringComparison.OrdinalIgnoreCase)
				.Replace("{date}", date, StringComparison.OrdinalIgnoreCase);
			_reminded[session.Id] = (session.UserId, string.IsNullOrEmpty(session.DeviceName) ? session.Client : session.DeviceName, DateTime.UtcNow, false);
			_ = Notify(session.Id, text);
		}
	}

	// Tokens of blocked users are refused on every request anyway; this also deletes them, so no other way in
	// (another plugin, a header the gate does not know) can still use one. Catches notice periods that just ended
	// and grace times cut short by a restart.
	public async Task SignOutBlocked()
	{
		foreach (var id in _store.OpenUsers())
		{
			if (_users.GetUserById(id) is { } guestUser && Policy.IsGuest(guestUser))
			{
				ForgetGuest(id);
				continue;
			}
			if (_store.SessionsBlocked(id) && _devices.GetDevices(new DeviceQuery { UserId = id }).TotalRecordCount > 0)
			{
				_logger.LogInformation("Signing out {User}: their deadline for a new password has passed", _users.GetUserById(id)?.Username ?? id.ToString());
				await SignOutEverywhere(id).ConfigureAwait(false);
			}
		}
	}

	// A sign-in of a user who must change their password, on a path the gate does not see (another plugin's single
	// sign-on, a client that signs in some other way): its token is deleted before the client gets to use it.
	// Other devices keep a grace time that is still running.
	public async Task UndoSignIn(Guid userId, string? deviceId)
	{
		var user = _users.GetUserById(userId);
		if (user == null || Policy.IsGuest(user))
		{
			return;
		}
		EnforceNoPassword(user);
		if (!_store.MustChange(userId) || _store.InNotice(userId))
		{
			return;
		}
		if (string.IsNullOrEmpty(deviceId) || _store.SessionsBlocked(userId))
		{
			await SignOutEverywhere(userId).ConfigureAwait(false);
			return;
		}
		foreach (var device in _devices.GetDevices(new DeviceQuery { UserId = userId, DeviceId = deviceId }).Items.ToList())
		{
			try
			{
				await _sessions.Logout(device).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "Signing out a device of {User} failed", user.Username);
			}
		}
	}

	// A guest account with a state from before (it was a normal account, or an older version of this plugin acted on it
	// while MKI Guest Pass was creating it): the state goes, so the gate never blocks a guest.
	public void ForgetGuest(Guid userId)
	{
		if (_store.MustChange(userId))
		{
			_store.Remove(userId);
			_patcher.Sync();
			_logger.LogInformation("{User} is a guest account of MKI Guest Pass: open password request dropped", _users.GetUserById(userId)?.Username ?? userId.ToString());
		}
	}

	public IReadOnlyList<string> RemindedDevices(Guid userId)
	{
		return _reminded.Values.Where(e => e.User == userId).Select(e => e.Device).Distinct().OrderBy(d => d).ToList();
	}

	public async Task SignOutEverywhere(Guid userId)
	{
		try
		{
			await _sessions.RevokeUserTokens(userId, null!).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Signing out {User} failed", userId);
		}
	}

	private async Task Notify(string session, string text)
	{
		try
		{
			// No timeout: Jellyfin's apps then show a dialog that has to be closed instead of a toast that fades away.
			await _sessions.SendMessageCommand(null!, session, new MessageCommand
			{
				Header = "New password required",
				Text = text
			}, CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.LogDebug(ex, "Could not deliver message to session {Session}", session);
		}
	}

	private async Task SignOut(List<Guid> ids, int grace)
	{
		if (grace > 0)
		{
			await Task.Delay(TimeSpan.FromSeconds(grace)).ConfigureAwait(false);
		}
		foreach (var id in ids)
		{
			// The user may already have set a new password during the grace time.
			if (_store.MustChange(id))
			{
				await SignOutEverywhere(id).ConfigureAwait(false);
			}
		}
	}
}

public class UnlockResult
{
	// True when the option was ticked and the account is now in that state (already was, or changed now).
	public bool FailedSignInsReset { get; set; }

	public bool AccountEnabled { get; set; }

	public bool UnlockFailed { get; set; }
}
