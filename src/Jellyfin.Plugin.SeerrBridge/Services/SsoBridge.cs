using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
		string text = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
		Tickets[text] = new Ticket(userId, user, DateTime.UtcNow.AddMinutes(1.0));
		return text;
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
			PathString path = context.Request.Path;
			if (path.StartsWithSegments(("/Users/AuthenticateByName")) && HttpMethods.IsPost(context.Request.Method))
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
				Ticket ticket = Redeem(key, user);
				if ((object)ticket == null)
				{
					return false;
				}
				try
				{
					string text = await ViaQuickConnectAsync(ticket, context).ConfigureAwait(continueOnCapturedContext: false);
					if (text == null)
					{
						return false;
					}
					context.Response.StatusCode = 200;
					context.Response.ContentType = "application/json; charset=utf-8";
					await HttpResponseWritingExtensions.WriteAsync(context.Response, text, default(CancellationToken)).ConfigureAwait(continueOnCapturedContext: false);
					LoggerExtensions.LogInformation((ILogger)(object)_logger, "Passed sign-in for {User} to Seerr via one-time pass", new object[1] { ticket.User });
					return true;
				}
				catch (Exception ex3)
				{
					LoggerExtensions.LogError((ILogger)(object)_logger, ex3, "Passing on the sign-in failed", Array.Empty<object>());
					return false;
				}
			}
		}
		return false;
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
