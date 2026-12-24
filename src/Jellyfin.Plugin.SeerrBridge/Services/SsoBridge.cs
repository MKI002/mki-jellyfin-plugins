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
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Model.QuickConnect;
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
		if ((((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration()).EnableSso)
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
				try
				{
					text = await ViaQuickConnectAsync(ticket, context).ConfigureAwait(continueOnCapturedContext: false);
				}
				catch (Exception ex)
				{
					// For example the user is at their session limit.
					LoggerExtensions.LogWarning((ILogger)(object)_logger, ex, "Could not pass on the sign-in for {User} to Seerr: {Reason}", new object[2] { ticket.User, ex.Message });
				}
			}
			if (text == null)
			{
				// 401 and nothing else: on any other error Seerr sends the same sign-in a second time.
				context.Response.StatusCode = StatusCodes.Status401Unauthorized;
				return;
			}
			context.Response.StatusCode = 200;
			context.Response.ContentType = "application/json; charset=utf-8";
			await HttpResponseWritingExtensions.WriteAsync(context.Response, text, default(CancellationToken)).ConfigureAwait(continueOnCapturedContext: false);
			LoggerExtensions.LogInformation((ILogger)(object)_logger, "Passed sign-in for {User} to Seerr via one-time pass", new object[1] { ticket.User });
		}
		catch (Exception ex2)
		{
			LoggerExtensions.LogError((ILogger)(object)_logger, ex2, "Answering Seerr's sign-in failed", Array.Empty<object>());
		}
	}

	private async Task<string?> ViaQuickConnectAsync(Ticket ticket, HttpContext context)
	{
		IQuickConnect qc = ServiceProviderServiceExtensions.GetService<IQuickConnect>(_services);
		if (qc == null)
		{
			LoggerExtensions.LogWarning((ILogger)(object)_logger, "Quick Connect not available", Array.Empty<object>());
			return null;
		}
		if (!qc.IsEnabled)
		{
			LoggerExtensions.LogWarning((ILogger)(object)_logger, "Quick Connect is disabled on the server - without it the sign-in cannot be passed on", Array.Empty<object>());
			return null;
		}
		AuthorizationInfo val = new AuthorizationInfo
		{
			Client = "Seerr",
			Version = "1.0",
			Device = "Seerr Bridge",
			DeviceId = "seerrbridge-" + ticket.UserId.ToString("N")
		};
		QuickConnectResult start = qc.TryConnect(val);
		if (start == null || string.IsNullOrEmpty(start.Code) || string.IsNullOrEmpty(start.Secret))
		{
			return null;
		}
		if (!(await qc.AuthorizeRequest(ticket.UserId, start.Code).ConfigureAwait(continueOnCapturedContext: false)))
		{
			return null;
		}
		AuthenticationResult authorizedRequest = qc.GetAuthorizedRequest(start.Secret);
		if (authorizedRequest == null)
		{
			return null;
		}
		// Jellyfin's own API options, so ids go out without dashes like a real sign-in. Seerr matches users by that string,
		// and the default serializer's dashed ids made it create a second account for every SSO user.
		return JsonSerializer.Serialize<AuthenticationResult>(authorizedRequest, JsonDefaults.Options);
	}
}
