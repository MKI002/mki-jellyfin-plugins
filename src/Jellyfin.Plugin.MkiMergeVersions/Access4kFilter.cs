using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.MkiMergeVersions;

// Keeps 4K files from users who may not play them: the files are missing from the versions Jellyfin offers, a player
// that asks for one gets the other version, and a direct request for the file is refused. Links, tags and user policies
// stay as they are, so a change counts at once and the movies stay merged for everyone.
//
// There is no try/catch on purpose: for a user who may not play 4K, an error must not hand out the file.
//
// Jellyfin answers /Videos/{id}/stream without any sign-in, and some apps send none when they play a file directly.
// Such a request has no user and passes, or those apps could not play 4K for the users who may. It needs the file's
// id, which is no longer offered to the others.
public class Access4kFilter : IAsyncActionFilter
{
	private const string JellyfinControllers = "Jellyfin.Api.Controllers";

	private readonly ILibraryManager _library;

	private readonly IUserManager _users;

	public Access4kFilter(ILibraryManager library, IUserManager users)
	{
		_library = library;
		_users = users;
	}

	public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
	{
		if (context.ActionDescriptor is not ControllerActionDescriptor action
			|| !string.Equals(action.ControllerTypeInfo.Namespace, JellyfinControllers, StringComparison.Ordinal)
			|| MayPlay4k(Caller(context)))
		{
			await next().ConfigureAwait(false);
			return;
		}
		if (ServesFile(action) && Is4k(RequestedFile(context.ActionArguments)))
		{
			context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
			return;
		}
		if (action.ActionName is "GetPlaybackInfo" or "GetPostedPlaybackInfo")
		{
			DropChosen4k(context.ActionArguments);
		}
		var executed = await next().ConfigureAwait(false);
		if (executed.Result is ObjectResult result)
		{
			Remove4k(result);
		}
	}

	private User Caller(ActionExecutingContext context) =>
		Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty ? _users.GetUserById(id) : null;

	// No user means an API key, or a request without a sign-in (see above).
	private static bool MayPlay4k(User user)
	{
		if (user == null)
		{
			return true;
		}
		var chosen = Plugin.Instance?.Configuration.Access4k?.FirstOrDefault(a => a != null && a.UserId == user.Id);
		return chosen?.Allowed ?? user.HasPermission(PermissionKind.IsAdministrator);
	}

	// Wider than 2600 px covers 4K cropped to 4:3 (2880 x 2160) and leaves out 1440p. Not measured yet counts as not 4K.
	private static bool Is4k(int? width, int? height) => Math.Max(width ?? 0, height ?? 0) > 2600;

	private static bool Is4k(MediaSourceInfo source) => source?.VideoStream is { } video && Is4k(video.Width, video.Height);

	private bool Is4k(Guid id) => id != Guid.Empty && _library.GetItemById(id) is Video video && Is4k(video.Width, video.Height);

	private static bool ServesFile(ControllerActionDescriptor action) => action.ControllerName switch
	{
		"DynamicHls" or "Audio" or "UniversalAudio" => true,
		"Videos" => action.ActionName.StartsWith("GetVideoStream", StringComparison.Ordinal),
		"Library" => action.ActionName is "GetFile" or "GetDownload",
		_ => false
	};

	// The version a stream request names, or else the item itself. The third value of the old "params" list overrides
	// mediaSourceId in Jellyfin, so it does here too.
	private static Guid RequestedFile(IDictionary<string, object> args)
	{
		string[] packed = (args.TryGetValue("params", out var p) ? p as string : null)?.Split(';') ?? Array.Empty<string>();
		string chosen = packed.Length > 2 && !string.IsNullOrWhiteSpace(packed[2])
			? packed[2]
			: args.TryGetValue("mediaSourceId", out var m) ? m as string : null;
		if (Guid.TryParse(chosen, out var id))
		{
			return id;
		}
		return args.TryGetValue("itemId", out var i) && i is Guid itemId ? itemId : Guid.Empty;
	}

	// A player that remembered the 4K version asks for it by id. Without the id Jellyfin offers every version, and
	// Remove4k leaves the ones this user may play. The body's class lives in an assembly plugins do not reference.
	private void DropChosen4k(IDictionary<string, object> args)
	{
		if (args.TryGetValue("mediaSourceId", out var query) && Guid.TryParse(query as string, out var id) && Is4k(id))
		{
			args["mediaSourceId"] = null;
		}
		if (args.TryGetValue("playbackInfoDto", out var body) && body != null)
		{
			var property = body.GetType().GetProperty("MediaSourceId", BindingFlags.Public | BindingFlags.Instance);
			if (Guid.TryParse(property?.GetValue(body) as string, out id) && Is4k(id))
			{
				property.SetValue(body, null);
			}
		}
	}

	private void Remove4k(ObjectResult result)
	{
		switch (result.Value)
		{
			case BaseItemDto item:
				Remove4k(item);
				break;
			case PlaybackInfoResponse playback when playback.MediaSources != null:
				bool any = playback.MediaSources.Count > 0;
				playback.MediaSources = playback.MediaSources.Where(s => !Is4k(s)).ToArray();
				if (any && playback.MediaSources.Count == 0)
				{
					playback.ErrorCode = PlaybackErrorCode.NotAllowed;
				}
				break;
			case QueryResult<BaseItemDto> page:
				Remove4k(page.Items);
				break;
			// Written back as a list: a lazy sequence would be worked out again, with its 4K versions, when it is sent.
			case IEnumerable<BaseItemDto> items:
				result.Value = Remove4k(items.ToList());
				break;
			case IEnumerable<RecommendationDto> groups:
				var list = groups.ToList();
				list.ForEach(g => Remove4k(g?.Items));
				result.Value = list;
				break;
		}
	}

	private IReadOnlyCollection<BaseItemDto> Remove4k(IReadOnlyCollection<BaseItemDto> items)
	{
		foreach (var item in items ?? Array.Empty<BaseItemDto>())
		{
			Remove4k(item);
		}
		return items;
	}

	private void Remove4k(BaseItemDto item)
	{
		if (item == null)
		{
			return;
		}
		if (item.MediaSourceCount > 1)
		{
			int left = Versions(item.Id).Count(id => !Is4k(id));
			item.MediaSourceCount = left > 1 ? left : null;
		}
		if (item.MediaSources == null || !item.MediaSources.Any(Is4k))
		{
			return;
		}
		item.MediaSources = item.MediaSources.Where(s => !Is4k(s)).ToArray();
		// The entry itself is the 4K file: describe the version that plays instead.
		if (Is4k(item.Width, item.Height) || Is4k(item.Id))
		{
			var source = item.MediaSources.FirstOrDefault();
			item.MediaStreams = item.MediaStreams == null ? null : source?.MediaStreams?.ToArray() ?? Array.Empty<MediaBrowser.Model.Entities.MediaStream>();
			item.Width = source?.VideoStream?.Width;
			item.Height = source?.VideoStream?.Height;
		}
	}

	private IEnumerable<Guid> Versions(Guid id) => _library.GetItemById(id) is Video video
		? video.LinkedAlternateVersions.Where(l => l.ItemId.HasValue).Select(l => l.ItemId.Value)
			.Concat(_library.GetLocalAlternateVersionIds(video)).Append(id).Distinct()
		: Enumerable.Empty<Guid>();
}
