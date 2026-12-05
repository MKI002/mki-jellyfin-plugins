using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.MkiPasswordPolicy.Services;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiPasswordPolicy.Api;

[ApiController]
[Route("MkiPasswordPolicy")]
public class PasswordPolicyController : ControllerBase
{
	// One answer for every failure, so the anonymous endpoints reveal neither usernames nor who has an open request.
	private const string GeneralError = "Wrong username or password, or no password change is pending for this account.";

	private readonly PolicyStore _store;

	private readonly Enforcer _enforcer;

	private readonly Throttle _throttle;

	private readonly WebPatcher _patcher;

	private readonly IUserManager _users;

	private readonly ISessionManager _sessions;

	private readonly IDeviceManager _devices;

	private readonly ILogger<PasswordPolicyController> _logger;

	public PasswordPolicyController(PolicyStore store, Enforcer enforcer, Throttle throttle, WebPatcher patcher, IUserManager users, ISessionManager sessions, IDeviceManager devices, ILogger<PasswordPolicyController> logger)
	{
		_store = store;
		_enforcer = enforcer;
		_throttle = throttle;
		_patcher = patcher;
		_users = users;
		_sessions = sessions;
		_devices = devices;
		_logger = logger;
	}

	// Rules for the change dialog. Needs the current password, so nobody learns anything about an account they cannot open.
	[HttpPost("ChangeRules")]
	[AllowAnonymous]
	public async Task<ActionResult> ChangeRules([FromBody] ChangeRequest request)
	{
		var (user, error) = await Check(request).ConfigureAwait(false);
		return user == null ? error! : new JsonResult(RulesDto(Policy.RulesFor(user)));
	}

	// Used by the web dialog and the change page; works without a session because the user cannot sign in yet.
	[HttpPost("Change")]
	[AllowAnonymous]
	public async Task<ActionResult> Change([FromBody] ChangeRequest request)
	{
		var (user, error) = await Check(request).ConfigureAwait(false);
		if (user == null)
		{
			return error!;
		}
		string newPassword = request.NewPassword ?? string.Empty;
		if (newPassword.Length == 0 || newPassword == (request.CurrentPassword ?? string.Empty))
		{
			return ErrorResult(StatusCodes.Status400BadRequest, "The new password must not be empty and must differ from the current one.");
		}
		var rules = Policy.RulesFor(user);
		if (rules != null)
		{
			var violations = PasswordRules.Check(newPassword, user.Username, rules);
			if (violations.Count > 0)
			{
				return ErrorResult(StatusCodes.Status400BadRequest, PasswordRules.Describe(violations));
			}
		}
		// Jellyfin hashes and stores the password; the plugin keeps only the fact that it passed the check.
		await _users.ChangePassword(user.Id, newPassword).ConfigureAwait(false);
		_store.Release(user.Id);
		if (rules != null)
		{
			_store.MarkVerified(user.Id, rules);
		}
		_patcher.Sync();
		// Like Jellyfin's own password change: every other device is signed out, so whoever knew the old password
		// loses access too. The app the change was made in stays signed in.
		string? keep = LoginGate.Tokens(Request, LoginGate.MaxTokens).FirstOrDefault(t => _devices.GetDevices(new DeviceQuery { AccessToken = t, Limit = 1 }).Items.FirstOrDefault()?.UserId == user.Id);
		try
		{
			await _sessions.RevokeUserTokens(user.Id, keep!).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Signing out the other devices of {User} failed", user.Username);
		}
		_logger.LogInformation("{User} set a new password", user.Username);
		return NoContent();
	}

	// Rules for the signed-in user's own password, or for another user's when an admin asks. newUser: the rules a new account gets.
	[HttpGet("MyRules")]
	[Authorize]
	public ActionResult MyRules([FromQuery] Guid? userId, [FromQuery] bool newUser = false)
	{
		var caller = _users.GetUserById(UserId());
		if (caller == null)
		{
			return Forbid();
		}
		bool admin = Enforcer.IsAdmin(caller);
		if (newUser)
		{
			return admin ? new JsonResult(RulesDto(Plugin.Config.ApplyToAdminChanges ? Policy.RulesForNewUser() : null)) : Forbid();
		}
		var target = _users.GetUserById(userId ?? caller.Id);
		if (target == null || (target.Id != caller.Id && !admin))
		{
			return Forbid();
		}
		bool adminForOthers = target.Id != caller.Id;
		return new JsonResult(RulesDto(adminForOthers && !Plugin.Config.ApplyToAdminChanges ? null : Policy.RulesFor(target)));
	}

	// Lets the web client ask before submitting, so the user sees the real reason instead of Jellyfin's generic error.
	[HttpPost("Validate")]
	[Authorize]
	public ActionResult Validate([FromBody] ValidateRequest request)
	{
		Response.Headers.CacheControl = "no-store";
		var caller = _users.GetUserById(UserId());
		if (caller == null)
		{
			return Forbid();
		}
		bool admin = Enforcer.IsAdmin(caller);
		RuleSnapshot? rules;
		string? name;
		if (!string.IsNullOrEmpty(request.NewUsername))
		{
			if (!admin)
			{
				return Forbid();
			}
			rules = Plugin.Config.ApplyToAdminChanges ? Policy.RulesForNewUser() : null;
			name = request.NewUsername;
		}
		else
		{
			var target = _users.GetUserById(request.UserId ?? caller.Id);
			if (target == null || (target.Id != caller.Id && !admin))
			{
				return Forbid();
			}
			rules = target.Id != caller.Id && !Plugin.Config.ApplyToAdminChanges ? null : Policy.RulesFor(target);
			name = target.Username;
		}
		var violations = rules == null ? new List<string>() : PasswordRules.Check(request.Password, name, rules);
		return new JsonResult(new { Ok = violations.Count == 0, Message = violations.Count == 0 ? null : PasswordRules.Describe(violations) });
	}

	[HttpGet("Change")]
	[AllowAnonymous]
	public ActionResult GetChangePage()
	{
		// The page asks for passwords: no framing, no foreign scripts, no referrer.
		Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
		Response.Headers["X-Frame-Options"] = "DENY";
		Response.Headers["Referrer-Policy"] = "no-referrer";
		Response.Headers["X-Content-Type-Options"] = "nosniff";
		return ServeFile("change.html", "text/html; charset=utf-8");
	}

	[HttpGet("client.js")]
	[AllowAnonymous]
	public ActionResult GetScript()
	{
		Response.Headers["X-Content-Type-Options"] = "nosniff";
		return ServeFile("client.js", "application/javascript; charset=utf-8");
	}

	// Called by the plugin's script in web-based apps when it showed its popup, so these sessions get no server message on top.
	[HttpPost("Seen")]
	[Authorize]
	public ActionResult Seen()
	{
		var id = UserId();
		if (id != Guid.Empty && _store.InNotice(id))
		{
			_enforcer.MarkWeb(id, User.FindFirstValue("Jellyfin-DeviceId"));
		}
		return NoContent();
	}

	[HttpGet("Users")]
	[Authorize(Policy = "RequiresElevation")]
	public ActionResult GetUsers()
	{
		var c = Plugin.Config;
		// Guest accounts of MKI Guest Pass have no password and are not listed.
		var list = _users.GetUsers().Where(u => !Policy.IsGuest(u)).OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).Select(u =>
		{
			var s = _store.Get(u.Id);
			return new
			{
				u.Id,
				Name = u.Username,
				IsAdmin = Enforcer.IsAdmin(u),
				IsDisabled = u.HasPermission(PermissionKind.IsDisabled),
				// Jellyfin's failed sign-in count and its limit ("Failed login tries before user is locked out"; null = no limit).
				FailedSignIns = u.InvalidLoginAttemptCount,
				SignInLimit = u.LoginAttemptsBeforeLockout,
				IsExempt = Enforcer.IsExempt(u),
				Profile = Policy.AssignedProfile(u.Id, c),
				EffectiveProfile = Enforcer.IsExempt(u) ? "none" : Policy.EffectiveProfile(u.Id, c),
				s.MustChange,
				s.Reason,
				Deadline = s.MustChange && s.Notice ? s.EnforceAfterUtc : null,
				RemindedOn = _enforcer.RemindedDevices(u.Id),
				s.LastChangedUtc,
				PasswordStatus = Status(u, s),
				s.VerifiedRules
			};
		}).ToList();
		return new JsonResult(new
		{
			Users = list,
			Presets = PasswordRules.Presets,
			Common = PasswordRules.Common,
			ChangeUrl = Links.ChangeUrl(Request, Request.PathBase.Value ?? string.Empty)
		});
	}

	[HttpPost("Require")]
	[Authorize(Policy = "RequiresElevation")]
	public ActionResult Require([FromBody] RequireRequest request)
	{
		var c = Plugin.Config;
		IEnumerable<Guid> ids = request.All || request.OnlyNotMeetingRules
			// Disabled accounts are included: they have to set a new password once they are enabled again.
			? _users.GetUsers()
				.Where(u => request.IncludeAdministrators || !Enforcer.IsAdmin(u))
				// Never the administrator who clicks: a bulk request must not lock them out mid-way.
				.Where(u => u.Id != UserId())
				.Where(u => !request.OnlyNotMeetingRules || Status(u, _store.Get(u.Id)) is "unknown" or "older" or "none")
				.Select(u => u.Id)
			: request.UserIds ?? new List<Guid>();
		int days = Math.Clamp(request.NoticeDays ?? c.NoticeDays, 0, 30);
		int count = _enforcer.Require(ids, "admin", Links.ChangeUrl(Request, Request.PathBase.Value ?? string.Empty), days);
		return new JsonResult(new { Count = count });
	}

	// Sets a random temporary password and shows it once to the administrator. The user must replace it at the next sign-in.
	[HttpPost("TemporaryPassword")]
	[Authorize(Policy = "RequiresElevation")]
	public async Task<ActionResult> TemporaryPassword([FromBody] RequireRequest request)
	{
		Response.Headers.CacheControl = "no-store";
		var id = request.UserIds?.Count == 1 ? request.UserIds[0] : Guid.Empty;
		var user = _users.GetUserById(id);
		if (user == null || id == UserId() || Policy.IsGuest(user))
		{
			return BadRequest();
		}
		string password = await _enforcer.SetTemporaryPassword(user).ConfigureAwait(false);
		_logger.LogInformation("Temporary password set for {User}", user.Username);
		// Only what the administrator ticked; an older page that sends neither option changes nothing else.
		var unlock = await _enforcer.UnlockAfterTemporaryPassword(id, request.ResetFailedSignIns == true, request.EnableAccount == true).ConfigureAwait(false);
		return new JsonResult(new
		{
			Password = password,
			ChangeUrl = Links.ChangeUrl(Request, Request.PathBase.Value ?? string.Empty),
			unlock.FailedSignInsReset,
			unlock.AccountEnabled,
			unlock.UnlockFailed
		});
	}

	[HttpPost("Release")]
	[Authorize(Policy = "RequiresElevation")]
	public ActionResult Release([FromBody] RequireRequest request)
	{
		var ids = request.All ? _users.GetUsers().Select(u => u.Id) : request.UserIds ?? new List<Guid>();
		foreach (var id in ids.Where(_store.MustChange).ToList())
		{
			_store.Release(id);
			// Lifting an expired password would trip again at the next sign-in, so restart its clock.
			_store.RestartClock(id);
			// An account without a password stays blocked while it has rules.
			var user = _users.GetUserById(id);
			if (user != null)
			{
				_enforcer.EnforceNoPassword(user);
			}
		}
		_patcher.Sync();
		return NoContent();
	}

	// Shared first step of ChangeRules and Change: throttle, open request, then the current password.
	private async Task<(User? User, ActionResult? ErrorResult)> Check(ChangeRequest request)
	{
		Response.Headers.CacheControl = "no-store";
		string ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
		if (_throttle.Blocked(ip))
		{
			return (null, ErrorResult(StatusCodes.Status429TooManyRequests, "Too many failed attempts. Please try again in 15 minutes."));
		}
		var user = string.IsNullOrWhiteSpace(request.Username) ? null : _users.GetUserByName(request.Username.Trim());
		bool ok = false;
		// The password is only checked for accounts with an open request, so this is no general password oracle.
		// An account without any password cannot be claimed here: anyone who knows the name could do that.
		// Its owner gets a temporary password from the administrator instead.
		if (user != null && _store.MustChange(user.Id) && !Policy.HasNoPassword(user))
		{
			try
			{
				ok = await _users.AuthenticateUser(user.Username, request.CurrentPassword ?? string.Empty, ip, false).ConfigureAwait(false) != null;
			}
			catch (Exception ex)
			{
				_logger.LogInformation("Password change for {User} rejected: {Reason}", user.Username, ex.Message);
			}
		}
		// Evens out the time between unknown names, accounts without a request, wrong passwords and success.
		await Task.Delay(Random.Shared.Next(400, 900)).ConfigureAwait(false);
		if (!ok)
		{
			_throttle.Fail(ip);
			return (null, ErrorResult(StatusCodes.Status403Forbidden, GeneralError));
		}
		return (user, null);
	}

	private static object RulesDto(RuleSnapshot? r)
	{
		if (r == null)
		{
			return new { Active = false, Plugin.Config.WebHints };
		}
		return new
		{
			Active = true,
			Plugin.Config.WebHints,
			r.MinLength,
			r.RequireUpper,
			r.RequireLower,
			r.RequireDigit,
			r.RequireSymbol,
			r.ForbidUsername,
			r.BlockCommon,
			r.MaxRepeat,
			Common = r.BlockCommon ? PasswordRules.Common : Array.Empty<string>()
		};
	}

	// none: the plugin saw the password being set to empty. norules: no profile applies to this user.
	// ok: set through a checked path under rules at least as strict as the user's current ones.
	// older: checked, but the rules have become stricter since.
	// unknown: never checked; the plugin cannot judge a stored password and does not try.
	private static string Status(User u, UserState s)
	{
		// Read from Jellyfin itself: no stored hash means no password. The plugin's own record could be out of date.
		if (Policy.HasNoPassword(u))
		{
			return "none";
		}
		var rules = Policy.RulesFor(u);
		if (rules == null)
		{
			return "norules";
		}
		if (s.VerifiedRules == null)
		{
			return "unknown";
		}
		return PasswordRules.Covers(s.VerifiedRules, rules) ? "ok" : "older";
	}

	private Guid UserId()
	{
		return Guid.TryParse(User.FindFirstValue("Jellyfin-UserId") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;
	}

	private ObjectResult ErrorResult(int status, string text) => StatusCode(status, new { Message = text });

	private ActionResult ServeFile(string name, string contentType)
	{
		var assembly = Assembly.GetExecutingAssembly();
		string? resource = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("." + name, StringComparison.Ordinal));
		Stream? stream = resource == null ? null : assembly.GetManifestResourceStream(resource);
		if (stream == null)
		{
			return NotFound();
		}
		Response.Headers.CacheControl = "no-cache";
		return File(stream, contentType);
	}
}

public class ChangeRequest
{
	public string? Username { get; set; }

	public string? CurrentPassword { get; set; }

	public string? NewPassword { get; set; }
}

public class RequireRequest
{
	public bool All { get; set; }

	public bool IncludeAdministrators { get; set; }

	// Everyone whose password is not known to meet their rules (unknown, older rules or none).
	public bool OnlyNotMeetingRules { get; set; }

	public List<Guid>? UserIds { get; set; }

	// Days the users keep access, with reminders, before they are signed out. Null = the saved setting.
	public int? NoticeDays { get; set; }

	// Temporary password only: set Jellyfin's count of failed sign-ins back to 0. Null or false = leave it.
	public bool? ResetFailedSignIns { get; set; }

	// Temporary password only: switch off "Disable this user". Null or false = leave it.
	public bool? EnableAccount { get; set; }
}

public class ValidateRequest
{
	public Guid? UserId { get; set; }

	public string? NewUsername { get; set; }

	public string? Password { get; set; }
}
