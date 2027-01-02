using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.MkiAppHint.Configuration;
using Jellyfin.Plugin.MkiAppHint.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.MkiAppHint.Api;

// People only ever ask about their own playback: user and device come from the sign-in, never from the request.
[ApiController]
[Route("MkiAppHint")]
public class AppHintController : ControllerBase
{
	private readonly ISessionManager _sessions;

	private readonly IUserManager _users;

	private readonly Judge _judge;

	private readonly PeopleStore _people;

	private readonly CheckLog _log;

	private readonly WebPatcher _web;

	private readonly Downloads _downloads;

	public AppHintController(ISessionManager sessions, IUserManager users, Judge judge, PeopleStore people, CheckLog log, WebPatcher web, Downloads downloads)
	{
		_sessions = sessions;
		_users = users;
		_judge = judge;
		_people = people;
		_log = log;
		_web = web;
		_downloads = downloads;
	}

	// The web client script. Static, holds no data.
	[HttpGet("client.js")]
	[AllowAnonymous]
	public ActionResult GetScript()
	{
		var assembly = Assembly.GetExecutingAssembly();
		string? name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".client.js", StringComparison.Ordinal));
		Stream? stream = name == null ? null : assembly.GetManifestResourceStream(name);
		if (stream == null)
		{
			return NotFound();
		}
		Response.Headers.CacheControl = "no-cache";
		return File(stream, "application/javascript; charset=utf-8");
	}

	// Should the hint be shown for what the caller is watching now? Answers "wait" (ask again shortly), "ask" (the
	// browser should say whether the device has a decoder, then ask again), "show", or "no".
	[HttpPost("Check")]
	[Authorize]
	public ActionResult Check([FromBody] CheckRequest request)
	{
		Private();
		var user = Caller();
		if (user == null)
		{
			return Unauthorized();
		}
		var app = App.For(request.Platform);
		string? device = User.FindFirstValue("Jellyfin-DeviceId");
		if (app == null || !IsInAudience(user) || !_people.IsDue(user.Id, Plugin.Config.Repeat, Plugin.Days) || string.IsNullOrEmpty(device))
		{
			return new JsonResult(new { Answer = "no" });
		}
		var session = _sessions.Sessions.Where(s => s.UserId == user.Id && string.Equals(s.DeviceId, device, StringComparison.Ordinal) && s.NowPlayingItem != null)
			.OrderByDescending(s => s.LastActivityDate).FirstOrDefault();
		if (session == null)
		{
			return new JsonResult(new { Answer = "wait" });
		}
		var video = session.NowPlayingItem.Id;
		if (!string.Equals(session.Client, Judge.WebClient, StringComparison.Ordinal) || !_people.IsDue(user.Id, Plugin.Config.Repeat, Plugin.Days, video))
		{
			return new JsonResult(new { Answer = "no" });
		}
		var verdict = _judge.Decide(session, user, app, request.Decoder);
		switch (verdict.Code)
		{
			case "wait":
				return new JsonResult(new { Answer = "wait" });
			case "ask":
				return new JsonResult(new { Answer = "ask", verdict.Question });
		}
		Log(session, user, request.Platform!, verdict.Code);
		return verdict.Code == "show"
			? new JsonResult(new { Answer = "show", Video = video, AppName = app.Name, app.Link, app.Store, Downloads = Files(request.Platform!), Message = Message(), UserName = user.Username })
			: new JsonResult(new { Answer = "no" });
	}

	// What the person did with the hint: "shown", "opened" (Get the app) or "never" (Don't show again).
	[HttpPost("Seen")]
	[Authorize]
	public ActionResult Seen([FromBody] SeenRequest request)
	{
		Private();
		var user = Caller();
		if (user == null)
		{
			return Unauthorized();
		}
		switch (request.What)
		{
			case "shown": _people.Shown(user.Id, Plugin.Config.Repeat == HintRepeat.Video ? request.Video : null); break;
			case "opened": _people.Opened(user.Id); break;
			case "never": _people.Never(user.Id); break;
			default: return BadRequest();
		}
		return NoContent();
	}

	// For the settings page: what each person did with the hint, and the last checks.
	[HttpGet("Overview")]
	[Authorize(Policy = "RequiresElevation")]
	public ActionResult Overview()
	{
		Private();
		return new JsonResult(new
		{
			People = _users.GetUsers().Select(u => (u.Username, Person: _people.Get(u.Id))).Where(x => x.Person != Person.New)
				.OrderByDescending(x => x.Person.LastShown).Select(x => new { Name = x.Username, x.Person.LastShown, x.Person.LastOpened, x.Person.Shown, x.Person.Never }),
			Checks = _log.All(),
			Apps = App.All.Select(a => new { Platform = a.Key, a.Value.Name, a.Value.Link, a.Value.Store, Downloads = Files(a.Key) }),
			WebClientProblem = Plugin.Config.Audience != HintAudience.Off && !_web.IsInPlace()
		});
	}

	[HttpPost("Reset")]
	[Authorize(Policy = "RequiresElevation")]
	public ActionResult Reset()
	{
		_people.Clear();
		return NoContent();
	}

	private static bool IsInAudience(User user) => Plugin.Config.Audience switch
	{
		HintAudience.Everyone => true,
		HintAudience.Admins => user.HasPermission(PermissionKind.IsAdministrator),
		_ => false
	};

	// Which of its installers a computer needs, only the browser can tell.
	private object? Files(string platform)
	{
		string start = platform + "-";
		return platform is "windows" or "mac" ? _downloads.Links().Where(l => l.Key.StartsWith(start, StringComparison.Ordinal)).ToDictionary(l => l.Key[start.Length..], l => l.Value) : null;
	}

	private static string Message()
	{
		string text = (Plugin.Config.Message ?? string.Empty).Trim();
		return text.Length > Plugin.MaxMessage ? text[..Plugin.MaxMessage] : text;
	}

	private void Log(SessionInfo session, User user, string platform, string code)
	{
		var item = session.NowPlayingItem;
		var reasons = session.TranscodingInfo?.TranscodeReasons ?? 0;
		_log.Add(new Check(
			DateTime.UtcNow,
			user.Username,
			session.DeviceName,
			platform,
			string.IsNullOrEmpty(item.SeriesName) ? item.Name : item.SeriesName + " · " + item.Name,
			code,
			Enum.GetValues<TranscodeReason>().Where(r => reasons.HasFlag(r)).Select(r => r.ToString()).ToList()));
	}

	private User? Caller()
	{
		var claim = User.FindFirstValue("Jellyfin-UserId") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
		return Guid.TryParse(claim, out var id) && id != Guid.Empty ? _users.GetUserById(id) : null;
	}

	// Answers differ per user: never cached or shared between accounts.
	private void Private()
	{
		Response.Headers.CacheControl = "private, no-store";
		Response.Headers.Vary = "Authorization";
	}
}

public class CheckRequest
{
	// "windows", "mac", "linux", "android" or "ios".
	public string? Platform { get; set; }

	public Decoder? Decoder { get; set; }
}

public class SeenRequest
{
	public string? What { get; set; }

	// With "shown": the video from the answer to Check. Only counts for the caller's own list.
	public Guid? Video { get; set; }
}
