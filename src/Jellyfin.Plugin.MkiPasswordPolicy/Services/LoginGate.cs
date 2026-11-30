using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiPasswordPolicy.Services;

// Sits in front of Jellyfin's own endpoints. With nothing configured and no open change request it only passes requests on.
// - Sign-ins of users who must change their password are undone and answered with 401 plus a marker header.
// - Any other request from such a user is refused once the grace time is over, so no token stays usable.
// - New passwords that break the user's rules are refused before Jellyfin stores them.
// Passwords are never stored, logged or kept beyond the request; only the rule check sees them.
public class LoginGate : IStartupFilter
{
	public const string MarkerHeader = "X-Mki-Password-Change";

	public const string ReasonHeader = "X-Mki-Password-Reason";

	// Deadline of a notice period, on every response to a user who is in one.
	public const string NoticeHeader = "X-Mki-Password-Notice";

	// Bodies of password requests are tiny; anything bigger is not a real client.
	private const int MaxBody = 64 * 1024;

	// Real clients send one token, two at most. More is refused while anyone is blocked, so a pile of junk cannot hide one.
	internal const int MaxTokens = 8;

	// Every place a token can come from. Jellyfin reads some of them only with legacy sign-in switched on, and another
	// plugin may copy one into another after this check has run (Seerr Bridge does), so all of them count.
	private static readonly string[] SchemeHeaders = { "Authorization", "X-Emby-Authorization" };

	private static readonly string[] TokenHeaders = { "X-Emby-Token", "X-MediaBrowser-Token" };

	private static readonly string[] TokenParameter = { "ApiKey", "api_key" };

	// Any path segment: Jellyfin binds route GUIDs in several spellings, e.g. with braces.
	private static readonly Regex SignInPath = new(@"^(?<base>.*)/Users/(AuthenticateByName|AuthenticateWithQuickConnect|[^/]+/Authenticate)/?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private static readonly Regex Password = new(@"/Users/(?:(?<id>[^/]+)/)?Password/?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private static readonly Regex NewUser = new(@"/Users/New/?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	// Jellyfin's "forgot password": redeeming the PIN sets the password to the PIN itself.
	private static readonly Regex RedeemPin = new(@"/Users/ForgotPassword/Pin/?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	// What a blocked user may still reach: signing in (handled below), the change page and its script, and signing out.
	private static readonly Regex AllowedPaths = new(@"/(Users/(AuthenticateByName|AuthenticateWithQuickConnect|[^/]+/Authenticate)|MkiPasswordPolicy/(Change|ChangeRules|client\.js)|Sessions/Logout|System/Info/Public)/?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private readonly PolicyStore _store;

	private readonly Enforcer _enforcer;

	private readonly IUserManager _users;

	private readonly ISessionManager _sessions;

	private readonly IDeviceManager _devices;

	private readonly ILogger<LoginGate> _logger;

	public LoginGate(PolicyStore store, Enforcer enforcer, IUserManager users, ISessionManager sessions, IDeviceManager devices, ILogger<LoginGate> logger)
	{
		_store = store;
		_enforcer = enforcer;
		_users = users;
		_sessions = sessions;
		_devices = devices;
		_logger = logger;
	}

	public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
	{
		return app =>
		{
			app.Use(async (context, next) =>
			{
				string path = context.Request.Path.Value ?? string.Empty;
				bool pending = _store.AnyMustChange();

				if (pending && !AllowedPaths.IsMatch(path))
				{
					var ids = User(context.Request);
					if (ids == null || ids.Any(_store.SessionsBlocked))
					{
						context.Response.StatusCode = StatusCodes.Status401Unauthorized;
						if (ids != null)
						{
							context.Response.Headers[MarkerHeader] = "required";
						}
						return;
					}
					var hint = ids.FirstOrDefault(_store.InNotice);
					if (hint != Guid.Empty)
					{
						// Lets the plugin's script in web-based apps show its popup on any response.
						context.Response.Headers[NoticeHeader] = _store.Get(hint).EnforceAfterUtc!.Value.ToString("o", CultureInfo.InvariantCulture);
						context.Response.Headers.Append("Access-Control-Expose-Headers", NoticeHeader);
					}
				}

				// Fresh install or everything switched off: nothing to do, not even a look at the request.
				if (!pending && Plugin.Config.ExpiryDays <= 0 && !Policy.Configured(Plugin.Config))
				{
					await next().ConfigureAwait(false);
					return;
				}

				if (!HttpMethods.IsPost(context.Request.Method) || !path.Contains("/Users/", StringComparison.OrdinalIgnoreCase))
				{
					await next().ConfigureAwait(false);
					return;
				}
				Match m;
				if ((m = SignInPath.Match(path)).Success)
				{
					// Also when only profiles are set: an account without a password is blocked at its first sign-in.
					if (pending || Plugin.Config.ExpiryDays > 0 || Policy.Configured(Plugin.Config))
					{
						await SignInAsync(context, next, m.Groups["base"].Value).ConfigureAwait(false);
					}
					else
					{
						await next().ConfigureAwait(false);
					}
				}
				else if ((m = Password.Match(path)).Success)
				{
					await ChangePassword(context, next, m.Groups["id"].Value).ConfigureAwait(false);
				}
				else if (NewUser.IsMatch(path))
				{
					await CreateUser(context, next).ConfigureAwait(false);
				}
				else if (RedeemPin.IsMatch(path))
				{
					await PinRedeemed(context, next).ConfigureAwait(false);
				}
				else
				{
					await next().ConfigureAwait(false);
				}
			});
			next(app);
		};
	}

	private async Task SignInAsync(HttpContext context, Func<Task> next, string basePath)
	{
		// The password in this request is never read here. Only Jellyfin's answer is, to learn who signed in.
		// That answer has to be readable, so response compression must not kick in.
		context.Request.Headers.Remove("Accept-Encoding");

		var original = context.Response.Body;
		using var buffer = new MemoryStream();
		context.Response.Body = buffer;
		try
		{
			await next().ConfigureAwait(false);
		}
		finally
		{
			context.Response.Body = original;
		}

		string? reason = null;
		if (context.Response.StatusCode == StatusCodes.Status200OK)
		{
			try
			{
				reason = await Check(buffer.ToArray()).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				// Fail closed while anyone is waiting for a new password.
				if (_store.AnyMustChange())
				{
					_logger.LogError(ex, "Could not check sign-in - refused because password changes are pending");
					reason = "admin";
				}
				else
				{
					_logger.LogError(ex, "Could not check sign-in - allowed, no password changes pending");
				}
			}
		}

		if (reason == null)
		{
			buffer.Position = 0;
			await buffer.CopyToAsync(original).ConfigureAwait(false);
			return;
		}

		context.Response.Clear();
		context.Response.StatusCode = StatusCodes.Status401Unauthorized;
		context.Response.Headers[MarkerHeader] = "required";
		context.Response.Headers[ReasonHeader] = reason;
		context.Response.Headers["Access-Control-Expose-Headers"] = MarkerHeader + ", " + ReasonHeader;
		context.Response.Headers.CacheControl = "no-store";
		context.Response.ContentType = "text/plain; charset=utf-8";
		await context.Response.WriteAsync(
			"New password required. Please set it in a browser: " + Links.ChangeUrl(context.Request, basePath)).ConfigureAwait(false);
	}

	// Returns the reason the sign-in is refused, or null to let it through.
	private async Task<string?> Check(byte[] response)
	{
		using var doc = JsonDocument.Parse(response);
		var root = doc.RootElement;
		string? token = Text(root, "AccessToken");
		if (!TryProp(root, "User", out var userDto) || !Guid.TryParse(Text(userDto, "Id"), out var id))
		{
			throw new InvalidDataException("Sign-in response without user");
		}
		var user = _users.GetUserById(id) ?? throw new InvalidDataException("Unknown user in sign-in response");
		if (Policy.IsGuest(user))
		{
			// Guest accounts of MKI Guest Pass have no password; their access is that plugin's business.
			_enforcer.ForgetGuest(id);
			return null;
		}

		string? reason = null;
		_enforcer.EnforceNoPassword(user);
		var userState = _store.Get(id);
		// During a notice period sign-ins still work; the new session gets a reminder instead.
		if (userState.MustChange && !_store.InNotice(id))
		{
			// Without a password the user cannot set one themselves; the dialog says to ask for a temporary password.
			reason = Policy.HasNoPassword(user) ? "nopassword" : userState.Reason == "nopassword" ? "temporary" : userState.Reason ?? "admin";
		}
		else if (Plugin.Config.ExpiryDays > 0 && Policy.RulesFor(user) != null
			&& _store.LastChangedOrBaseline(id).AddDays(Plugin.Config.ExpiryDays) < DateTime.UtcNow)
		{
			reason = "expired";
			_store.Require(id, reason, TimeSpan.Zero);
			await _enforcer.SignOutEverywhere(id).ConfigureAwait(false);
		}

		if (reason != null)
		{
			if (!string.IsNullOrEmpty(token))
			{
				await _sessions.Logout(token).ConfigureAwait(false);
			}
			_logger.LogInformation("Sign-in of {User} refused: new password required ({Reason})", user.Username, reason);
		}
		return reason;
	}

	private async Task ChangePassword(HttpContext context, Func<Task> next, string routeId)
	{
		// Tokens of different users in one request: nobody counts as the caller, so the strictest rules apply.
		var ids = User(context.Request);
		User? caller = ids is { Count: 1 } ? _users.GetUserById(ids[0]) : null;
		bool ambiguous = ids == null || ids.Count > 1;
		Guid targetId = Guid.TryParse(routeId, out var r) ? r
			: Guid.TryParse(context.Request.Query["userId"].ToString(), out var q) ? q
			: caller?.Id ?? Guid.Empty;
		var target = targetId == Guid.Empty ? null : _users.GetUserById(targetId);
		if (target == null)
		{
			if (ambiguous && (Policy.Configured(Plugin.Config) || _store.AnyMustChange()))
			{
				// Jellyfin would pick one of the users itself, and that password would go in unchecked.
				context.Response.StatusCode = StatusCodes.Status400BadRequest;
				return;
			}
			await next().ConfigureAwait(false);
			return;
		}

		bool self = caller?.Id == target.Id;
		bool adminForOthers = !self && caller != null && Enforcer.IsAdmin(caller);
		var rules = adminForOthers && !Plugin.Config.ApplyToAdminChanges ? null : Policy.RulesFor(target);
		bool track = rules != null || Policy.Configured(Plugin.Config) || _store.MustChange(target.Id);
		if (!track)
		{
			await next().ConfigureAwait(false);
			return;
		}

		var (read, body) = await ReadBody(context.Request).ConfigureAwait(false);
		if (!read)
		{
			// Unreadable for us means unchecked: refuse rather than let Jellyfin store an unchecked password.
			context.Response.StatusCode = StatusCodes.Status400BadRequest;
			return;
		}
		if (body != null && IsTrue(body.Value, "ResetPassword"))
		{
			await next().ConfigureAwait(false);
			if (context.Response.StatusCode == StatusCodes.Status204NoContent)
			{
				_store.MarkEmpty(target.Id);
			}
			return;
		}

		if (rules != null)
		{
			var error = PasswordRules.Check(Field(body, "NewPw"), target.Username, rules);
			if (error.Count > 0)
			{
				await RejectAsync(context, error).ConfigureAwait(false);
				return;
			}
		}
		await next().ConfigureAwait(false);
		if (context.Response.StatusCode != StatusCodes.Status204NoContent)
		{
			return;
		}
		if (rules != null)
		{
			_store.MarkVerified(target.Id, rules);
		}
		// A user who sets a different password of their own during the grace time has done what was asked.
		if (self && _store.MustChange(target.Id) && Field(body, "NewPw") != Field(body, "CurrentPw"))
		{
			_store.Release(target.Id);
		}
		// A password an administrator set for someone with rules is known to that administrator: the user replaces it
		// at the next sign-in. An open request stays open in any case.
		else if (!self && !string.IsNullOrEmpty(Field(body, "NewPw")) && (Policy.RulesFor(target) != null || _store.MustChange(target.Id)))
		{
			_enforcer.RequireOwnPassword(target, "temporary");
		}
	}

	private async Task CreateUser(HttpContext context, Func<Task> next)
	{
		var rules = Plugin.Config.ApplyToAdminChanges ? Policy.RulesForNewUser() : null;
		if (rules == null && !Policy.Configured(Plugin.Config))
		{
			await next().ConfigureAwait(false);
			return;
		}
		var (read, body) = await ReadBody(context.Request).ConfigureAwait(false);
		if (!read)
		{
			context.Response.StatusCode = StatusCodes.Status400BadRequest;
			return;
		}
		string? password = Field(body, "Password");
		string? name = Field(body, "Name");
		// An empty password is the admin's choice; "new users must change" or the user review catch it later.
		bool check = rules != null && !string.IsNullOrEmpty(password);
		if (check)
		{
			var error = PasswordRules.Check(password, name, rules!);
			if (error.Count > 0)
			{
				await RejectAsync(context, error).ConfigureAwait(false);
				return;
			}
		}
		await next().ConfigureAwait(false);
		if (context.Response.StatusCode == StatusCodes.Status200OK && name != null && _users.GetUserByName(name) is { } created)
		{
			if (string.IsNullOrEmpty(password))
			{
				_store.MarkEmpty(created.Id);
				_enforcer.EnforceNoPassword(created);
			}
			else
			{
				if (check)
				{
					_store.MarkVerified(created.Id, rules!);
				}
				// The administrator chose this password, so a user with rules sets their own at the first sign-in.
				if (Policy.RulesFor(created) != null || _store.MustChange(created.Id))
				{
					_enforcer.RequireOwnPassword(created, "new");
				}
			}
		}
	}

	// After a PIN reset the password is the PIN, which was readable in a file on the server: users with rules replace it at the next sign-in.
	private async Task PinRedeemed(HttpContext context, Func<Task> next)
	{
		context.Request.Headers.Remove("Accept-Encoding");
		var original = context.Response.Body;
		using var buffer = new MemoryStream();
		context.Response.Body = buffer;
		try
		{
			await next().ConfigureAwait(false);
		}
		finally
		{
			context.Response.Body = original;
		}
		try
		{
			if (context.Response.StatusCode == StatusCodes.Status200OK && buffer.Length > 0)
			{
				using var doc = JsonDocument.Parse(buffer.ToArray());
				if (TryProp(doc.RootElement, "UsersReset", out var names) && names.ValueKind == JsonValueKind.Array)
				{
					foreach (var n in names.EnumerateArray())
					{
						var user = n.ValueKind == JsonValueKind.String ? _users.GetUserByName(n.GetString()!) : null;
						if (user != null && (Policy.RulesFor(user) != null || _store.MustChange(user.Id)))
						{
							_enforcer.RequireOwnPassword(user, "temporary");
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Could not read the result of a password reset PIN");
		}
		buffer.Position = 0;
		await buffer.CopyToAsync(original).ConfigureAwait(false);
	}

	private static async Task RejectAsync(HttpContext context, IReadOnlyList<string> error)
	{
		context.Response.StatusCode = StatusCodes.Status400BadRequest;
		context.Response.ContentType = "text/plain; charset=utf-8";
		await context.Response.WriteAsync(PasswordRules.Describe(error)).ConfigureAwait(false);
	}

	// The users behind every token in the request, in Jellyfin's order of preference. API keys belong to no user.
	// Null when the request carries more tokens than any real client sends.
	// Null also when the lookup fails: while anyone is blocked, an unknown caller is refused rather than let through.
	private List<Guid>? User(HttpRequest request)
	{
		try
		{
			var tokens = Tokens(request, MaxTokens);
			if (tokens.Count > MaxTokens)
			{
				return null;
			}
			var ids = new List<Guid>();
			foreach (var token in tokens)
			{
				var device = _devices.GetDevices(new DeviceQuery { AccessToken = token, Limit = 1 }).Items.FirstOrDefault();
				if (device != null && device.UserId != Guid.Empty && !ids.Contains(device.UserId))
				{
					ids.Add(device.UserId);
				}
			}
			return ids;
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Caller could not be determined");
			return null;
		}
	}

	// Stops once more than "limit" tokens are found: the caller refuses such a request anyway, and a header packed
	// with thousands of tokens must not cost more than reading it once.
	internal static List<string> Tokens(HttpRequest request, int limit)
	{
		var tokens = new List<string>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		void Add(string? token)
		{
			if (tokens.Count > limit)
			{
				return;
			}
			if (!string.IsNullOrWhiteSpace(token) && seen.Add(token))
			{
				tokens.Add(token);
			}
			string trimmed = token?.Trim().Trim('"') ?? string.Empty;
			if (trimmed.Length > 0 && seen.Add(trimmed))
			{
				tokens.Add(trimmed);
			}
		}
		foreach (var name in SchemeHeaders)
		{
			var values = request.Headers[name];
			foreach (var value in values.Append(values.ToString()))
			{
				foreach (var token in TokensFromSchema(value))
				{
					Add(token);
				}
			}
		}
		foreach (var name in TokenHeaders)
		{
			var values = request.Headers[name];
			foreach (var value in values.Append(values.ToString()))
			{
				Add(value);
			}
		}
		foreach (var name in TokenParameter)
		{
			var values = request.Query[name];
			foreach (var value in values.Append(values.ToString()))
			{
				Add(value);
			}
		}
		return tokens;
	}

	// Every Token value of a "MediaBrowser Client=..., Token=..." header, split like Jellyfin splits it, whatever the scheme.
	private static IEnumerable<string> TokensFromSchema(string? header)
	{
		int empty = header?.IndexOf(' ') ?? -1;
		if (header == null || empty < 0)
		{
			return Array.Empty<string>();
		}
		var tokens = new List<string>();
		string rest = header[(empty + 1)..];
		bool inQuotes = false;
		int start = 0;
		string key = string.Empty;
		int i;
		void AddPart(int end)
		{
			if (string.Equals(key.Trim(), "Token", StringComparison.OrdinalIgnoreCase))
			{
				tokens.Add(WebUtility.UrlDecode(rest[start..end].Trim('"')));
			}
			key = string.Empty;
		}
		for (i = 0; i < rest.Length; i++)
		{
			char c = rest[i];
			if (c == '"')
			{
				inQuotes = !inQuotes;
			}
			else if (c == ',' && !inQuotes)
			{
				if (start < i)
				{
					AddPart(i);
				}
				start = i + 1;
			}
			else if (c == '=' && !inQuotes)
			{
				key = rest[start..i];
				start = i + 1;
			}
		}
		if (start < i)
		{
			AddPart(i);
		}
		return tokens;
	}

	// (false, _) = body present but not readable as JSON; (true, null) = empty body.
	private static async Task<(bool ReadOk, JsonElement? Body)> ReadBody(HttpRequest request)
	{
		if (request.ContentLength > MaxBody)
		{
			return (false, null);
		}
		request.EnableBuffering();
		try
		{
			var buffer = new char[MaxBody + 1];
			using var reader = new StreamReader(request.Body, Encoding.UTF8, true, 4096, leaveOpen: true);
			int length = await reader.ReadBlockAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
			if (length > MaxBody)
			{
				return (false, null);
			}
			string text = new string(buffer, 0, length);
			if (string.IsNullOrWhiteSpace(text))
			{
				return (true, null);
			}
			using var doc = JsonDocument.Parse(text);
			return doc.RootElement.ValueKind == JsonValueKind.Object ? (true, doc.RootElement.Clone()) : (false, null);
		}
		catch (JsonException)
		{
			return (false, null);
		}
		finally
		{
			request.Body.Position = 0;
		}
	}

	// Case-insensitive and last one wins, like Jellyfin's own JSON reader, so a duplicated key cannot slip past the check.
	private static bool TryProp(JsonElement e, string name, out JsonElement value)
	{
		bool found = false;
		value = default;
		if (e.ValueKind == JsonValueKind.Object)
		{
			foreach (var p in e.EnumerateObject())
			{
				if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
				{
					value = p.Value;
					found = true;
				}
			}
		}
		return found;
	}

	// Jellyfin also accepts numbers and booleans where it expects text.
	private static string? Text(JsonElement e, string name)
	{
		if (!TryProp(e, name, out var w))
		{
			return null;
		}
		return w.ValueKind switch
		{
			JsonValueKind.String => w.GetString(),
			JsonValueKind.Number => w.GetRawText(),
			JsonValueKind.True => "true",
			JsonValueKind.False => "false",
			_ => null
		};
	}

	private static string? Field(JsonElement? e, string name) => e == null ? null : Text(e.Value, name);

	private static bool IsTrue(JsonElement e, string name) => TryProp(e, name, out var w) && w.ValueKind == JsonValueKind.True;
}
