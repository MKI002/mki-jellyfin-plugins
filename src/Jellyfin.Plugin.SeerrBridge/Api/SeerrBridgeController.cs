using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using Jellyfin.Plugin.SeerrBridge.Services;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.SeerrBridge.Api;

[ApiController]
[Route("SeerrBridge")]
public class SeerrBridgeController : ControllerBase
{
	private readonly SeerrClient _seerr;

	private readonly SeerrSessions _sessions;

	private readonly IUserManager _userManager;

	private readonly ILogger<SeerrBridgeController> _logger;

	private readonly MkiRepository _repo;

	private readonly INetworkManager _network;

	// TMDB poster paths look like "/abc123.jpg"; anything else is not put into a page.
	private static readonly Regex PosterPath = new Regex("^/[A-Za-z0-9._-]{1,200}$", RegexOptions.Compiled);

	// Per user: the requests of the last hour.
	private static readonly ConcurrentDictionary<Guid, Queue<DateTime>> RecentRequests = new ConcurrentDictionary<Guid, Queue<DateTime>>();

	private const int RequestsPerHour = 30;

	public SeerrBridgeController(SeerrClient seerr, SeerrSessions sessions, IUserManager userManager, ILogger<SeerrBridgeController> logger, MkiRepository repo, INetworkManager network)
	{
		_seerr = seerr;
		_sessions = sessions;
		_userManager = userManager;
		_logger = logger;
		_repo = repo;
		_network = network;
	}

	// Signed-in users only: before sign-in nobody learns where Seerr lives or what is switched on.
	[HttpGet("config")]
	[Authorize]
	public ActionResult GetConfig()
	{
		//IL_002b: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c3: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c9: Expected O, but got Unknown
		PluginConfiguration pluginConfiguration = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
		((ControllerBase)this).Response.Headers.CacheControl = ("private, max-age=30");
		((ControllerBase)this).Response.Headers.Vary = ("Authorization");
		string url = SeerrClient.WebAddress(pluginConfiguration.PublicUrl);
		return (ActionResult)new JsonResult((object)new
		{
			enabled = (pluginConfiguration.Enabled && !string.IsNullOrEmpty(url)),
			url = url,
			label = (pluginConfiguration.Label ?? string.Empty).Trim(),
			showInHeader = pluginConfiguration.ShowInHeader,
			showInDrawer = pluginConfiguration.ShowInDrawer,
			search = (pluginConfiguration.EnableSearch && SeerrClient.Configured),
			allowRequests = (pluginConfiguration.AllowRequests && SeerrClient.Configured),
			hideAvailable = pluginConfiguration.HideAvailable,
			sso = pluginConfiguration.EnableSso,
			limit = Math.Clamp(pluginConfiguration.SearchLimit, 1, 40)
		});
	}

	[HttpGet("search")]
	[Authorize]
	public async Task<ActionResult> Search([FromQuery] string? q, [FromQuery] bool all, CancellationToken ct)
	{
		PluginConfiguration c = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
		if (!c.Enabled || !c.EnableSearch || string.IsNullOrWhiteSpace(q))
		{
			return (ActionResult)new JsonResult((object)new
			{
				items = Array.Empty<object>()
			});
		}
		IEnumerable<SeerrResult> source = await _seerr.SearchAsync(q, ct).ConfigureAwait(continueOnCapturedContext: false);
		// "all" is for tiles already on screen: they need to hear that their title has arrived, which is exactly when
		// it would be left out here.
		if (!all)
		{
			source = source.Where((SeerrResult t) => !c.HideAvailable || t.Status != "available").Take(Math.Clamp(c.SearchLimit, 1, 40));
		}
		return (ActionResult)new JsonResult((object)new
		{
			items = (from t in source
				select new
				{
					tmdbId = t.TmdbId,
					mediaType = t.MediaType,
					title = t.Title,
					year = t.Year,
					poster = ((t.PosterPath == null || !PosterPath.IsMatch(t.PosterPath)) ? null : ("https://image.tmdb.org/t/p/w300" + t.PosterPath)),
					overview = t.Overview,
					rating = Math.Round(t.Rating, 1),
					status = t.Status,
					requestable = (c.AllowRequests && t.Status == "new")
				}).ToList()
		});
	}

	[HttpPost("request")]
	[Authorize]
	public async Task<ActionResult> SendRequest([FromBody] RequestBody body, CancellationToken ct)
	{
		PluginConfiguration pluginConfiguration = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
		if (!pluginConfiguration.Enabled || !pluginConfiguration.AllowRequests)
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = "Requests are disabled"
			});
		}
		Guid user = UserId();
		if (user == Guid.Empty || body == null)
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = "no signed-in account"
			});
		}
		if (!RequestAllowed(user))
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = "Too many requests in the last hour. Please try again later."
			});
		}
		var (ok, text) = await _seerr.RequestAsync(body.MediaType, body.TmdbId, user, ct).ConfigureAwait(continueOnCapturedContext: false);
		return (ActionResult)new JsonResult((object)new { ok, text });
	}

	private static bool RequestAllowed(Guid user)
	{
		Queue<DateTime> list = RecentRequests.GetOrAdd(user, (Guid _) => new Queue<DateTime>());
		lock (list)
		{
			while (list.Count > 0 && DateTime.UtcNow - list.Peek() > TimeSpan.FromHours(1))
			{
				list.Dequeue();
			}
			if (list.Count >= RequestsPerHour)
			{
				return false;
			}
			list.Enqueue(DateTime.UtcNow);
			return true;
		}
	}

	// Called when somebody else used Seerr in this browser before, or nobody knows: ends what single sign-on had opened
	// and tells the page how to end a sign-in made by hand on Seerr's own form.
	[HttpPost("sso/prepare")]
	[Authorize]
	public async Task<ActionResult> SsoPrepare()
	{
		PluginConfiguration c = Settings();
		if (!FromJellyfinPage())
		{
			return (ActionResult)(object)((ControllerBase)this).StatusCode(403);
		}
		HttpContext context = ((ControllerBase)this).HttpContext;
		IReadOnlyCollection<string> cookies = SeerrCookie.Read(context.Request);
		SeerrCookie.Clear(context, c);
		await _sessions.EndAsync(cookies, null, wait: true).ConfigureAwait(continueOnCapturedContext: false);
		if (!SeerrCookie.SameHost(context.Request, c))
		{
			await _sessions.EndUnknownAsync(cookies).ConfigureAwait(continueOnCapturedContext: false);
		}
		(bool known, string secret, string token) = await _seerr.SignOutPassAsync().ConfigureAwait(continueOnCapturedContext: false);
		// clean: the page's call to sign out of Seerr will be accepted.
		bool clean = known && (secret == null || SeerrCookie.SetSignOutPass(context, c, secret));
		return (ActionResult)new JsonResult((object)new { clean, token = clean ? token : null });
	}

	// Signs the browser in to Seerr as the Jellyfin user. Whatever the outcome, the answer leaves the browser without
	// anybody else's single sign-on cookie: it is replaced, or removed.
	[HttpPost("sso")]
	[Authorize]
	public async Task<ActionResult> Sso()
	{
		PluginConfiguration c = Settings();
		if (!FromJellyfinPage())
		{
			return (ActionResult)(object)((ControllerBase)this).StatusCode(403);
		}
		string text = "disabled";
		if (c.Enabled && c.EnableSso)
		{
			string name = Username();
			string token = Token();
			string domain = SeerrCookie.DomainFor(((ControllerBase)this).Request, c);
			if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(token))
			{
				text = "no signed-in account";
			}
			else if (domain == null)
			{
				text = "Jellyfin and Seerr do not share a common domain";
			}
			else
			{
				string session;
				(session, text) = await _sessions.OpenAsync(UserId(), name, token).ConfigureAwait(continueOnCapturedContext: false);
				if (session != null)
				{
					SeerrCookie.Set(((ControllerBase)this).HttpContext, c, domain, session);
					return (ActionResult)new JsonResult((object)new { ok = true, text });
				}
			}
		}
		SeerrCookie.Clear(((ControllerBase)this).HttpContext, c);
		// away: worth trying again in a moment.
		return (ActionResult)new JsonResult((object)new { ok = false, text, away = text == "Seerr unreachable" || text == "Seerr is too slow" });
	}

	// Asked every half minute while Seerr is on screen: renews the cookie, or says why not.
	[HttpPost("sso/check")]
	[Authorize]
	public async Task<ActionResult> SsoCheck()
	{
		PluginConfiguration c = Settings();
		if (!FromJellyfinPage())
		{
			return (ActionResult)(object)((ControllerBase)this).StatusCode(403);
		}
		string token = Token();
		string domain = SeerrCookie.DomainFor(((ControllerBase)this).Request, c);
		IReadOnlyCollection<string> cookies = SeerrCookie.Read(((ControllerBase)this).Request);
		SeerrSessions.State state = SeerrSessions.State.None;
		string session = null;
		if (c.Enabled && c.EnableSso && domain != null && !string.IsNullOrEmpty(token))
		{
			(state, session) = await _sessions.CheckAsync(UserId(), token, cookies).ConfigureAwait(continueOnCapturedContext: false);
		}
		if (state == SeerrSessions.State.Unreachable)
		{
			SeerrCookie.Set(((ControllerBase)this).HttpContext, c, domain, session);
			return (ActionResult)new JsonResult((object)new { state = "unreachable" });
		}
		if (state == SeerrSessions.State.Ok)
		{
			SeerrCookie.Set(((ControllerBase)this).HttpContext, c, domain, session);
			// The browser had lost the cookie, for example while the computer was asleep.
			return (ActionResult)new JsonResult((object)new { state = cookies.Contains(session) ? "ok" : "restored" });
		}
		if (state != SeerrSessions.State.Other)
		{
			SeerrCookie.Clear(((ControllerBase)this).HttpContext, c);
		}
		return (ActionResult)new JsonResult((object)new { state = state.ToString().ToLowerInvariant() });
	}

	// Signs this browser out of Seerr again. Without a sign-in, because it is called right after signing out of
	// Jellyfin. It only ever ends the session whose cookie the caller sends, and only if it is that user's. It tells nothing.
	[HttpPost("sso/end")]
	[AllowAnonymous]
	public async Task<ActionResult> SsoEnd([FromQuery] Guid? user)
	{
		if (!FromJellyfinPage())
		{
			return (ActionResult)(object)((ControllerBase)this).StatusCode(403);
		}
		// A tab left over from an earlier user must not sign out the one who is here now.
		if (await _sessions.EndAsync(SeerrCookie.Read(((ControllerBase)this).Request), user, wait: false).ConfigureAwait(continueOnCapturedContext: false))
		{
			SeerrCookie.Clear(((ControllerBase)this).HttpContext, Settings());
		}
		return (ActionResult)(object)((ControllerBase)this).NoContent();
	}

	private static PluginConfiguration Settings()
	{
		return ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
	}

	// Only the plugin's own script on a Jellyfin page: a link, a form or a plain request from another site cannot carry
	// this header, so none of them can sign this browser in or out. A token in the address is refused as well.
	private bool FromJellyfinPage()
	{
		((ControllerBase)this).Response.Headers.CacheControl = ("no-store");
		HttpRequest request = ((ControllerBase)this).Request;
		string site = request.Headers["Sec-Fetch-Site"].ToString();
		return request.Headers["X-Seerr-Bridge"].ToString() == "1"
			&& (site.Length == 0 || string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase))
			&& !request.Query.ContainsKey("ApiKey") && !request.Query.ContainsKey("api_key");
	}

	private string? Token()
	{
		return PrincipalExtensions.FindFirstValue(((ControllerBase)this).User, "Jellyfin-Token");
	}

	private Guid UserId()
	{
		if (!Guid.TryParse(PrincipalExtensions.FindFirstValue(((ControllerBase)this).User, "Jellyfin-UserId") ?? PrincipalExtensions.FindFirstValue(((ControllerBase)this).User, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"), out var result))
		{
			return Guid.Empty;
		}
		return result;
	}

	[HttpGet("check")]
	[Authorize(Policy = "RequiresElevation")]
	public async Task<ActionResult> Check(CancellationToken ct)
	{
		var (ok, text) = await _seerr.CheckAsync(ct).ConfigureAwait(continueOnCapturedContext: false);
		return (ActionResult)new JsonResult((object)new { ok, text });
	}

	// The plugin repository answers only inside the home network: from the internet nobody can list or download
	// what is installed here.
	private bool InHomeNetwork()
	{
		try
		{
			IPAddress ip = ((ControllerBase)this).HttpContext.GetNormalizedRemoteIP();
			if (!Local(ip))
			{
				return false;
			}
			// Behind a reverse proxy Jellyfin does not know (no known proxies set), the proxy's own address looks
			// local although the caller is not. Every address the proxy passed on must be local too.
			foreach (string address in Forwarded(((ControllerBase)this).Request))
			{
				if (!IPAddress.TryParse(address, out IPAddress? next) || !Local(next))
				{
					return false;
				}
			}
			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	private bool Local(IPAddress ip)
	{
		return IPAddress.IsLoopback(ip) || _network.IsInLocalNetwork(ip);
	}

	private static IEnumerable<string> Forwarded(HttpRequest request)
	{
		foreach (string header in new[] { "X-Forwarded-For", "X-Real-IP" })
		{
			foreach (string? value in request.Headers[header])
			{
				foreach (string part in (value ?? string.Empty).Split(','))
				{
					if (part.Trim().Length > 0)
					{
						yield return WithoutPort(part.Trim());
					}
				}
			}
		}
		foreach (string? value in request.Headers["Forwarded"])
		{
			foreach (string part in (value ?? string.Empty).Split(',', ';'))
			{
				string t = part.Trim();
				if (t.StartsWith("for=", StringComparison.OrdinalIgnoreCase))
				{
					yield return WithoutPort(t.Substring(4).Trim('"'));
				}
			}
		}
	}

	// "1.2.3.4:5678" and "[2001:db8::1]:443" become the bare address; a bare IPv6 address stays as it is.
	private static string WithoutPort(string address)
	{
		if (address.StartsWith('['))
		{
			int close = address.IndexOf(']');
			return close > 0 ? address.Substring(1, close - 1) : address;
		}
		int colon = address.IndexOf(':');
		return colon > 0 && colon == address.LastIndexOf(':') ? address.Substring(0, colon) : address;
	}

	[HttpGet("repository.json")]
	[AllowAnonymous]
	public ActionResult Repository()
	{
		if (!InHomeNetwork())
		{
			return (ActionResult)(object)((ControllerBase)this).NotFound();
		}
		//IL_001d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0022: Unknown result type (might be due to invalid IL or missing references)
		//IL_006a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0074: Unknown result type (might be due to invalid IL or missing references)
		//IL_007a: Expected O, but got Unknown
		string scheme = ((ControllerBase)this).Request.Scheme;
		HostString host = ((ControllerBase)this).Request.Host;
		string packageBase = scheme + "://" + host.Value + "/SeerrBridge/repository/";
		var list = (from p in _repo.Packages()
			select new
			{
				guid = p.Guid,
				name = p.Name,
				description = p.Description,
				overview = p.Overview,
				owner = p.Owner,
				category = p.Category,
				imageUrl = (string)null,
				versions = new[]
				{
					new
					{
						version = p.Version,
						changelog = p.Changelog,
						targetAbi = p.TargetAbi,
						sourceUrl = packageBase + p.Guid + "/" + p.Version + ".zip",
						checksum = p.Checksum,
						timestamp = p.UpdatedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
					}
				}
			}).ToList();
		((ControllerBase)this).Response.Headers.CacheControl = ("no-cache");
		return (ActionResult)new JsonResult((object)list);
	}

	[HttpGet("repository/{guid}/logo.png")]
	[AllowAnonymous]
	public ActionResult RepositoryImage(string guid)
	{
		if (!InHomeNetwork())
		{
			return (ActionResult)(object)((ControllerBase)this).NotFound();
		}
		//IL_003f: Unknown result type (might be due to invalid IL or missing references)
		MkiPackage mkiPackage = _repo.Find(guid);
		if (mkiPackage?.Image == null || !System.IO.File.Exists(mkiPackage.Image))
		{
			return (ActionResult)(object)((ControllerBase)this).NotFound();
		}
		((ControllerBase)this).Response.Headers.CacheControl = ("public, max-age=3600");
		return (ActionResult)(object)((ControllerBase)this).PhysicalFile(mkiPackage.Image, "image/png");
	}

	[HttpGet("repository/{guid}/{version}.zip")]
	[AllowAnonymous]
	public ActionResult RepositoryPackage(string guid, string version)
	{
		if (!InHomeNetwork())
		{
			return (ActionResult)(object)((ControllerBase)this).NotFound();
		}
		MkiPackage mkiPackage = _repo.Find(guid);
		if (mkiPackage == null || !string.Equals(mkiPackage.Version, version, StringComparison.OrdinalIgnoreCase))
		{
			return (ActionResult)(object)((ControllerBase)this).NotFound();
		}
		return (ActionResult)(object)((ControllerBase)this).File(mkiPackage.Zip, "application/zip", mkiPackage.Name.Replace(' ', '_') + "_" + mkiPackage.Version + ".zip");
	}

	[HttpGet("client.js")]
	[AllowAnonymous]
	public ActionResult GetScript()
	{
		//IL_000b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0010: Unknown result type (might be due to invalid IL or missing references)
		return Resource("seerr.js", "application/javascript");
	}

	[HttpGet("client.css")]
	[AllowAnonymous]
	public ActionResult GetStyle()
	{
		return Resource("seerr.css", "text/css");
	}

	private ActionResult Resource(string name, string contentType)
	{
		//IL_0057: Unknown result type (might be due to invalid IL or missing references)
		Assembly executingAssembly = Assembly.GetExecutingAssembly();
		string text = executingAssembly.GetManifestResourceNames().FirstOrDefault((string n) => n.EndsWith("." + name, StringComparison.Ordinal));
		if (text == null)
		{
			return (ActionResult)(object)((ControllerBase)this).NotFound();
		}
		Stream manifestResourceStream = executingAssembly.GetManifestResourceStream(text);
		if (manifestResourceStream == null)
		{
			return (ActionResult)(object)((ControllerBase)this).NotFound();
		}
		((ControllerBase)this).Response.Headers.CacheControl = ("public, max-age=300");
		return (ActionResult)(object)((ControllerBase)this).File(manifestResourceStream, contentType);
	}

	private string? Username()
	{
		if (!Guid.TryParse(PrincipalExtensions.FindFirstValue(((ControllerBase)this).User, "Jellyfin-UserId") ?? PrincipalExtensions.FindFirstValue(((ControllerBase)this).User, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"), out var result) || result == Guid.Empty)
		{
			return null;
		}
		try
		{
			User userById = _userManager.GetUserById(result);
			return (userById != null) ? userById.Username : null;
		}
		catch (Exception)
		{
			return null;
		}
	}
}
