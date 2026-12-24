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

	private readonly IUserManager _userManager;

	private readonly ILogger<SeerrBridgeController> _logger;

	private readonly MkiRepository _repo;

	private readonly INetworkManager _network;

	// TMDB poster paths look like "/abc123.jpg"; anything else is not put into a page.
	private static readonly Regex PosterPath = new Regex("^/[A-Za-z0-9._-]{1,200}$", RegexOptions.Compiled);

	// Per user: the last single sign-on, and the requests of the last hour.
	private static readonly ConcurrentDictionary<Guid, DateTime> LastSignIn = new ConcurrentDictionary<Guid, DateTime>();

	private static readonly ConcurrentDictionary<Guid, Queue<DateTime>> RecentRequests = new ConcurrentDictionary<Guid, Queue<DateTime>>();

	private const int RequestsPerHour = 30;

	public SeerrBridgeController(SeerrClient seerr, IUserManager userManager, ILogger<SeerrBridgeController> logger, MkiRepository repo, INetworkManager network)
	{
		_seerr = seerr;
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

	// POST, and only with the token in a header: a link or a form on another site must not be able to sign this
	// browser in to Seerr with somebody else's account.
	[HttpPost("sso")]
	[Authorize]
	public async Task<ActionResult> Sso(CancellationToken ct)
	{
		PluginConfiguration pluginConfiguration = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
		((ControllerBase)this).Response.Headers.CacheControl = ("no-store");
		HttpRequest request = ((ControllerBase)this).Request;
		if (request.Query.ContainsKey("ApiKey") || request.Query.ContainsKey("api_key")
			|| string.Equals(request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase))
		{
			return (ActionResult)(object)((ControllerBase)this).StatusCode(403);
		}
		if (!pluginConfiguration.Enabled || !pluginConfiguration.EnableSso)
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = "disabled"
			});
		}
		string text = Username();
		Guid guid = UserId();
		if (string.IsNullOrEmpty(text) || guid == Guid.Empty)
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = "no signed-in account"
			});
		}
		// Each sign-on issues a new Jellyfin token for Seerr, so one every few seconds per user is plenty.
		DateTime now = DateTime.UtcNow;
		if (LastSignIn.TryGetValue(guid, out DateTime last) && now - last < TimeSpan.FromSeconds(10))
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = "too soon"
			});
		}
		LastSignIn[guid] = now;
		string domain = CookieDomainFor(pluginConfiguration);
		if (string.IsNullOrEmpty(domain))
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = "Jellyfin and Seerr do not share a common domain"
			});
		}
		string ticket = SsoBridge.Issue(guid, text);
		var (flag, text2, text3) = await _seerr.SignInAsync(text, ticket, ct).ConfigureAwait(continueOnCapturedContext: false);
		if (!flag || text2 == null)
		{
			return (ActionResult)new JsonResult((object)new
			{
				ok = false,
				text = text3
			});
		}
		// Rebuilt from Seerr's cookie, keeping only its value, lifetime and path. It is always HttpOnly, Secure whenever
		// both Seerr and this Jellyfin page use https (a browser drops a Secure cookie sent to an http page), and
		// SameSite=Lax unless Seerr asked for something stricter.
		string[] array = text2.Split(';');
		List<string> list = new List<string> { array[0].Trim() };
		string sameSite = "Lax";
		for (int i = 1; i < array.Length; i++)
		{
			string text4 = array[i].Trim();
			string name = text4.Split('=')[0].Trim();
			if (name.Equals("Expires", StringComparison.OrdinalIgnoreCase) || name.Equals("Max-Age", StringComparison.OrdinalIgnoreCase) || name.Equals("Path", StringComparison.OrdinalIgnoreCase))
			{
				list.Add(text4);
			}
			else if (name.Equals("SameSite", StringComparison.OrdinalIgnoreCase) && text4.EndsWith("Strict", StringComparison.OrdinalIgnoreCase))
			{
				sameSite = "Strict";
			}
		}
		list.Add("Domain=" + domain);
		list.Add("HttpOnly");
		list.Add("SameSite=" + sameSite);
		if (SeerrClient.WebAddress(pluginConfiguration.PublicUrl).StartsWith("https://", StringComparison.OrdinalIgnoreCase) && PageIsSecure())
		{
			list.Add("Secure");
		}
		HeaderDictionaryExtensions.Append(((ControllerBase)this).Response.Headers, "Set-Cookie", (string.Join("; ", list)));
		return (ActionResult)new JsonResult((object)new
		{
			ok = true,
			text = "signed in",
			domain = domain
		});
	}

	private string? CookieDomainFor(PluginConfiguration c)
	{
		//IL_001f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0024: Unknown result type (might be due to invalid IL or missing references)
		if (!string.IsNullOrWhiteSpace(c.CookieDomain))
		{
			return c.CookieDomain.Trim();
		}
		HostString host = ((ControllerBase)this).Request.Host;
		string host2 = host.Host;
		string host3;
		try
		{
			host3 = new Uri(SeerrClient.WebAddress(c.PublicUrl)).Host;
		}
		catch (UriFormatException)
		{
			return null;
		}
		if (string.IsNullOrEmpty(host2) || string.IsNullOrEmpty(host3))
		{
			return null;
		}
		if (IPAddress.TryParse(host2, out IPAddress address) || IPAddress.TryParse(host3, out address))
		{
			return null;
		}
		string[] array = host2.Split('.');
		string[] array2 = host3.Split('.');
		List<string> list = new List<string>();
		for (int i = 1; i <= Math.Min(array.Length, array2.Length) && string.Equals(array[^i], array2[^i], StringComparison.OrdinalIgnoreCase); i++)
		{
			list.Insert(0, array[^i]);
		}
		if (list.Count < 2)
		{
			return null;
		}
		return "." + string.Join('.', list);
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

	// Whether the browser page that asked uses https. Behind a TLS proxy Jellyfin itself may only see http, the
	// browser's Origin header still tells.
	private bool PageIsSecure()
	{
		HttpRequest request = ((ControllerBase)this).Request;
		return request.IsHttps || request.Headers.Origin.ToString().StartsWith("https://", StringComparison.OrdinalIgnoreCase);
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
