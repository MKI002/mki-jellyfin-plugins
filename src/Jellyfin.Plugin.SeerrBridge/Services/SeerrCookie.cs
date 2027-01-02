using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SeerrBridge.Services;

// Seerr's session cookie, as this plugin gives it to the browser.
//
// A page can only set a cookie for its own host or for a parent domain, so the cookie for Seerr has to be a parent
// domain one, and every other site under that domain receives it too. It therefore lives for three minutes at a time
// and is renewed only while Seerr is on screen.
//
// Seerr sets a cookie of the same name for its own host when somebody signs in there by hand. With both present Seerr
// reads the first one, and browsers send longer paths first. The extra paths put this one first wherever it counts:
// on every call Seerr's page makes, and on the pages the search results link to.
public static class SeerrCookie
{
	public const int Seconds = 180;

	private const string Name = "connect.sid";

	private static readonly string[] Paths = { "/", "/api", "/movie", "/tv" };

	private static readonly Regex DomainForm = new Regex("^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

	public static void Set(HttpContext context, PluginConfiguration c, string domain, string session)
	{
		bool secure = SeerrClient.WebAddress(c.PublicUrl).StartsWith("https://", StringComparison.OrdinalIgnoreCase) && PageIsSecure(context.Request);
		foreach (string path in Paths)
		{
			Append(context, Name + "=" + session + "; Max-Age=" + Seconds + "; Path=" + path + "; Domain=" + domain + "; HttpOnly; SameSite=Strict" + (secure ? "; Secure" : string.Empty));
		}
	}

	// Also removes the 30-day cookie that versions before 1.7 set.
	public static void Clear(HttpContext context, PluginConfiguration c)
	{
		string secure = PageIsSecure(context.Request) ? "; Secure" : string.Empty;
		foreach (string domain in new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DomainFor(context.Request, c) ?? string.Empty, Shared(context.Request, c) ?? string.Empty })
		{
			if (domain.Length == 0)
			{
				continue;
			}
			foreach (string path in Paths)
			{
				Append(context, Name + "=; Max-Age=0; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=" + path + "; Domain=" + domain + "; HttpOnly; SameSite=Strict" + secure);
			}
		}
	}

	// Lets the page sign out of Seerr although Seerr's CSRF protection is on. Seerr compares this cookie with the token
	// in the call. It is only sent with that one call and gone after half a minute.
	public static bool SetSignOutPass(HttpContext context, PluginConfiguration c, string secret)
	{
		string? domain = DomainFor(context.Request, c);
		if (domain == null)
		{
			return false;
		}
		Append(context, "_csrf=" + secret + "; Max-Age=30; Path=/api/v1/auth/logout; Domain=" + domain + "; HttpOnly; SameSite=Strict" + (PageIsSecure(context.Request) ? "; Secure" : string.Empty));
		return true;
	}

	// Seerr on the very host this page is on: then Seerr's own cookie is among those the browser sends here.
	public static bool SameHost(HttpRequest request, PluginConfiguration c)
	{
		return string.Equals(PageHost(request), SeerrHost(c), StringComparison.OrdinalIgnoreCase);
	}

	private static void Append(HttpContext context, string cookie)
	{
		HeaderDictionaryExtensions.Append(context.Response.Headers, "Set-Cookie", cookie);
	}

	// The Seerr sessions in a request. There can be several, so the framework's own one-per-name list is not enough.
	public static IReadOnlyCollection<string> Read(HttpRequest request)
	{
		HashSet<string> found = new HashSet<string>(StringComparer.Ordinal);
		foreach (string? header in request.Headers.Cookie)
		{
			foreach (string part in (header ?? string.Empty).Split(';'))
			{
				string t = part.Trim();
				if (found.Count < 8 && t.StartsWith(Name + "=", StringComparison.Ordinal) && SeerrClient.IsSession(t.Substring(Name.Length + 1)))
				{
					found.Add(t.Substring(Name.Length + 1));
				}
			}
		}
		return found;
	}

	// The domain set by the administrator, or the longest one both addresses share. Null when there is none that the
	// browser would accept from this page and send to Seerr.
	public static string? DomainFor(HttpRequest request, PluginConfiguration c)
	{
		string own = (c.CookieDomain ?? string.Empty).Trim().TrimStart('.');
		if (own.Length == 0)
		{
			return Shared(request, c);
		}
		return DomainForm.IsMatch(own) && Covers(own, PageHost(request)) && Covers(own, SeerrHost(c)) ? "." + own : null;
	}

	private static bool Covers(string domain, string host)
	{
		return !IPAddress.TryParse(host, out _) && (host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
	}

	private static string? Shared(HttpRequest request, PluginConfiguration c)
	{
		string page = PageHost(request);
		string seerr = SeerrHost(c);
		if (page.Length == 0 || seerr.Length == 0 || IPAddress.TryParse(page, out _) || IPAddress.TryParse(seerr, out _))
		{
			return null;
		}
		string[] a = page.Split('.');
		string[] b = seerr.Split('.');
		List<string> shared = new List<string>();
		for (int i = 1; i <= Math.Min(a.Length, b.Length) && string.Equals(a[^i], b[^i], StringComparison.OrdinalIgnoreCase); i++)
		{
			shared.Insert(0, a[^i]);
		}
		string domain = string.Join('.', shared);
		return shared.Count >= 2 && DomainForm.IsMatch(domain) ? "." + domain : null;
	}

	private static string SeerrHost(PluginConfiguration c)
	{
		return Uri.TryCreate(SeerrClient.WebAddress(c.PublicUrl), UriKind.Absolute, out Uri? uri) ? uri.Host : string.Empty;
	}

	// The host in the browser's address bar. Origin is right even behind a proxy that passes on a different Host.
	private static string PageHost(HttpRequest request)
	{
		return Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out Uri? origin) && origin.Host.Length > 0 ? origin.Host : request.Host.Host ?? string.Empty;
	}

	// Whether the browser page that asked uses https. Behind a TLS proxy Jellyfin itself may only see http, the
	// browser's Origin header still tells.
	private static bool PageIsSecure(HttpRequest request)
	{
		return request.IsHttps || request.Headers.Origin.ToString().StartsWith("https://", StringComparison.OrdinalIgnoreCase);
	}
}
