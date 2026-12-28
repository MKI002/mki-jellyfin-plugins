using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiMergeVersions;

// Tidies the version names in Jellyfin's own answers. Jellyfin works them out from the file names on every request
// and stores them nowhere, so this is the one place every client gets them from. It only changes the display name of
// versions the answer already holds; ids, paths and files stay as they are. Any error leaves the answer untouched.
//
// Episodes keep Jellyfin's names: the web client finds the same version of the next episode by its name.
public class VersionNameFilter : IAsyncActionFilter
{
	private const string JellyfinControllers = "Jellyfin.Api.Controllers";

	private readonly ILibraryManager _library;

	private readonly ILogger<VersionNameFilter> _log;

	public VersionNameFilter(ILibraryManager library, ILogger<VersionNameFilter> log)
	{
		_library = library;
		_log = log;
	}

	public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
	{
		var executed = await next().ConfigureAwait(false);
		if (executed.Exception != null || executed.Result is not ObjectResult { Value: { } value }
			|| context.ActionDescriptor is not ControllerActionDescriptor action
			|| !string.Equals(action.ControllerTypeInfo.Namespace, JellyfinControllers, StringComparison.Ordinal))
		{
			return;
		}
		try
		{
			switch (value)
			{
				case BaseItemDto item:
					TidyItem(item);
					break;
				// Holds a single version when the player asked for that one. Its name stays as it is, like that of every
				// single version: what sets it apart only shows next to the others.
				case PlaybackInfoResponse playback when !IsEpisode(context):
					Tidy(playback.MediaSources);
					break;
				case QueryResult<BaseItemDto> result:
					TidyAll(result.Items);
					break;
				// Only finished lists: a lazy sequence would be worked out twice.
				case IReadOnlyCollection<BaseItemDto> items:
					TidyAll(items);
					break;
			}
		}
		catch (Exception ex)
		{
			_log.LogError(ex, "MKI Merge: could not tidy the version names; Jellyfin's own names are used");
		}
	}

	private static void TidyAll(IReadOnlyCollection<BaseItemDto> items)
	{
		if (items == null)
		{
			return;
		}
		foreach (var item in items)
		{
			TidyItem(item);
		}
	}

	private static void TidyItem(BaseItemDto item)
	{
		if (item != null && item.Type != BaseItemKind.Episode)
		{
			Tidy(item.MediaSources);
		}
	}

	private bool IsEpisode(ActionExecutingContext context) =>
		!context.ActionArguments.TryGetValue("itemId", out var id) || id is not Guid itemId || _library.GetItemById(itemId) is null or Episode;

	private static void Tidy(IReadOnlyList<MediaSourceInfo> sources)
	{
		if (sources == null || sources.Count < 2 || sources.Any(s => s == null))
		{
			return;
		}
		var names = VersionNames.Tidy(sources.Select(s => s.Name).ToList());
		for (int i = 0; i < sources.Count; i++)
		{
			sources[i].Name = names[i];
		}
	}
}
