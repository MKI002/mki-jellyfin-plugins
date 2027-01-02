using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrBridge.Services;

public class SsoBridge : IStartupFilter
{
	// A sign-in body is a few hundred bytes. Bigger ones are left to Jellyfin unread.
	private const int MaxBody = 16 * 1024;

	// Marks a one-time pass, so it is still recognised once it is used up, expired or forgotten after a restart.
	private const string PassPrefix = "seerrbridge-pass-";

	private const int PassBytes = 24;

	// With or without a base URL in front: this runs before Jellyfin strips it.
	private static readonly Regex SignInPath = new Regex("/Users/AuthenticateByName/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

	private static readonly ConcurrentDictionary<string, Ticket> Tickets = new ConcurrentDictionary<string, Ticket>(StringComparer.Ordinal);

	private readonly IServiceProvider _services;

	private readonly ILogger<SsoBridge> _logger;

	public SsoBridge(IServiceProvider services, ILogger<SsoBridge> logger)
	{
		_services = services;
		_logger = logger;
	}

	public static string Issue(Guid userId, string user)
	{
		Prune();
		string text = PassPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(PassBytes));
		Tickets[text] = new Ticket(userId, user, DateTime.UtcNow.AddMinutes(1.0));
		return text;
	}

	private static bool IsPass(string? key)
	{
		return key != null && key.Length == PassPrefix.Length + PassBytes * 2 && key.StartsWith(PassPrefix, StringComparison.Ordinal);
	}

	private static void Prune()
	{
		foreach (KeyValuePair<string, Ticket> item in Tickets)
		{
			if (item.Value.ValidUntil < DateTime.UtcNow)
			{
				Tickets.TryRemove(item.Key, out Ticket _);
			}
		}
	}

	private static Ticket? Redeem(string? key, string? user)
	{
		if (string.IsNullOrEmpty(key) || !Tickets.TryRemove(key, out Ticket value))
		{
			return null;
		}
		if (value.ValidUntil < DateTime.UtcNow)
		{
			return null;
		}
		if (!string.Equals(value.User, user, StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		return value;
	}

	public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
	{
		return delegate(IApplicationBuilder app)
		{
			UseExtensions.Use(app, (Func<HttpContext, Func<Task>, Task>)async delegate(HttpContext context, Func<Task> next)
			{
				bool handled;
				try
				{
					handled = await TryHandleAsync(context).ConfigureAwait(continueOnCapturedContext: false);
				}
				catch (Exception ex) when (!context.Response.HasStarted)
				{
					// Never let single sign-on break normal sign-in.
					LoggerExtensions.LogWarning((ILogger)(object)_logger, ex, "Single sign-on skipped", Array.Empty<object>());
					handled = false;
				}
				if (!handled)
				{
					await next().ConfigureAwait(continueOnCapturedContext: false);
				}
			});
			next(app);
		};
	}

	private async Task<bool> TryHandleAsync(HttpContext context)
	{
		// Also while single sign-on is off: a pass still on its way then must not reach Jellyfin as a wrong password.
		{
			if (HttpMethods.IsPost(context.Request.Method) && SignInPath.IsMatch(context.Request.Path.Value ?? string.Empty))
			{
				if (context.Request.ContentLength > MaxBody)
				{
					return false;
				}
				string json;
				try
				{
					HttpRequestRewindExtensions.EnableBuffering(context.Request);
					using StreamReader reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1024, leaveOpen: true);
					char[] buffer = new char[MaxBody + 1];
					int length = await reader.ReadBlockAsync(buffer, 0, buffer.Length).ConfigureAwait(continueOnCapturedContext: false);
					context.Request.Body.Position = 0L;
					if (length > MaxBody)
					{
						return false;
					}
					json = new string(buffer, 0, length);
				}
				catch (Exception)
				{
					return false;
				}
				string user = null;
				string key = null;
				try
				{
					using JsonDocument jsonDocument = JsonDocument.Parse(json);
					string[] array = new string[2] { "Username", "username" };
					foreach (string propertyName in array)
					{
						if (jsonDocument.RootElement.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
						{
							user = value.GetString();
							break;
						}
					}
					array = new string[4] { "Pw", "pw", "Password", "password" };
					foreach (string propertyName2 in array)
					{
						if (jsonDocument.RootElement.TryGetProperty(propertyName2, out var value2) && value2.ValueKind == JsonValueKind.String)
						{
							key = value2.GetString();
							break;
						}
					}
				}
				catch (JsonException)
				{
					return false;
				}
				if (!IsPass(key))
				{
					return false;
				}
				// From here on the request is answered here, whatever happens. Passed on, Jellyfin would check the one-time
				// pass as a password and count a failed sign-in, and a few of those disable the account.
				await AnswerPassAsync(context, key, user).ConfigureAwait(continueOnCapturedContext: false);
				return true;
			}
		}
		return false;
	}

	private async Task AnswerPassAsync(HttpContext context, string key, string? user)
	{
		try
		{
			string text = null;
			Ticket ticket = Redeem(key, user);
			if ((object)ticket == null)
			{
				LoggerExtensions.LogWarning((ILogger)(object)_logger, "Refused a one-time pass for Seerr: expired, already used or issued for another account", Array.Empty<object>());
			}
			else
			{
				text = Identity(ticket);
			}
			if (text == null)
			{
				// 401 and nothing else: on any other error Seerr sends the same sign-in a second time.
				context.Response.StatusCode = StatusCodes.Status401Unauthorized;
				return;
			}
			context.Response.StatusCode = 200;
			context.Response.ContentType = "application/json; charset=utf-8";
			context.Response.Headers.CacheControl = "no-store";
			await HttpResponseWritingExtensions.WriteAsync(context.Response, text, default(CancellationToken)).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception ex)
		{
			LoggerExtensions.LogError((ILogger)(object)_logger, ex, "Answering Seerr's sign-in failed", Array.Empty<object>());
			if (!context.Response.HasStarted)
			{
				context.Response.StatusCode = StatusCodes.Status401Unauthorized;
			}
		}
	}

	// Tells Seerr who the pass belongs to, and nothing more. Seerr only reads the user from a sign-in answer once it is
	// set up, so it gets no Jellyfin access token: a pass that leaks can never be turned into access to Jellyfin.
	private string? Identity(Ticket ticket)
	{
		IUserManager users = ServiceProviderServiceExtensions.GetRequiredService<IUserManager>(_services);
		User user = users.GetUserById(ticket.UserId);
		PluginConfiguration c = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
		if (!c.Enabled || !c.EnableSso || user == null || user.HasPermission(PermissionKind.IsDisabled))
		{
			return null;
		}
		// Jellyfin's own API options, so ids go out without dashes like a real sign-in. Seerr matches users by that string,
		// and the default serializer's dashed ids made it create a second account for every SSO user.
		return JsonSerializer.Serialize(new { User = users.GetUserDto(user), AccessToken = "none" }, JsonDefaults.Options);
	}
}
