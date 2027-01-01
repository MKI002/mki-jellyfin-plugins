using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.MkiUhdAccess.Services;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ids = MediaBrowser.Model.Entities.MetadataProvider;

namespace Jellyfin.Plugin.MkiUhdAccess.Api;

// What the settings page shows. Administrators only.
[ApiController]
[Route("MkiUhdAccess")]
[Authorize(Policy = "RequiresElevation")]
public class UhdAccessController : ControllerBase
{
	private const int MaxTitles = 200;

	private static readonly Guid MergeVersions = Guid.Parse("b8e2f3a1-6c47-4d59-9f0e-7a1c2d3e4b5f");

	// The first version that keeps a movie merged when its 4K file is hidden from some people.
	private static readonly Version MergeVersionsNeeded = new(1, 6, 0, 0);

	private readonly AccessService _access;

	private readonly IUserManager _users;

	private readonly ILibraryManager _library;

	private readonly IPluginManager _plugins;

	public UhdAccessController(AccessService access, IUserManager users, ILibraryManager library, IPluginManager plugins)
	{
		_access = access;
		_users = users;
		_library = library;
		_plugins = plugins;
	}

	[HttpGet("Overview")]
	public ActionResult Overview()
	{
		Response.Headers.CacheControl = "private, no-store";
		Response.Headers.Vary = "Authorization";
		var people = _users.GetUsers().Select(u => _users.GetUserDto(u)).OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).Select(u => new
		{
			Id = u.Id.ToString("N"),
			u.Name,
			Admin = u.Policy.IsAdministrator,
			Disabled = u.Policy.IsDisabled,
			Image = u.PrimaryImageTag,
			// What Jellyfin enforces right now, not what the settings say.
			Blocked = AccessService.IsBlocked(u.Policy.BlockedTags)
		}).ToList();
		var files = _access.Files();
		var only = files.Where(f => !HasSmaller(f)).ToList();
		var merge = _plugins.GetPlugin(MergeVersions);
		return new JsonResult(new
		{
			People = people,
			Files = files.Count,
			Marked = files.Count(Uhd.HasTag),
			OnlyCount = only.Count,
			Only = only.Select(Title).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).Take(MaxTitles).ToList(),
			_access.Busy,
			_access.LastPass,
			_access.Problem,
			MergeVersions = merge == null ? null : new { Version = merge.Version.ToString(), Ready = merge.Version >= MergeVersionsNeeded, Needed = MergeVersionsNeeded.ToString(3) }
		});
	}

	[HttpPost("Check")]
	public async Task<ActionResult> Check()
	{
		await _access.ApplyAsync(HttpContext.RequestAborted).ConfigureAwait(false);
		return Overview();
	}

	// Is there a version of this title that everyone still sees? Linked versions first, then an entry of its own.
	private bool HasSmaller(Video file)
	{
		if (file.GetAllVersions().Any(Shows))
		{
			return true;
		}
		var query = new InternalItemsQuery { IncludeItemTypes = new[] { file.GetBaseItemKind() }, IsVirtualItem = false, Recursive = true, IncludeOwnedItems = true };
		if (file is Episode episode)
		{
			if (episode.SeriesId == Guid.Empty || episode.IndexNumber == null)
			{
				return false;
			}
			query.AncestorIds = new[] { episode.SeriesId };
			query.ParentIndexNumber = episode.ParentIndexNumber;
			query.IndexNumber = episode.IndexNumber;
		}
		else
		{
			var ids = new[] { Ids.Tmdb, Ids.Imdb }
				.Select(p => (Key: p.ToString(), Value: file.GetProviderId(p))).Where(p => !string.IsNullOrEmpty(p.Value)).Take(1).ToDictionary(p => p.Key, p => p.Value!);
			if (ids.Count == 0)
			{
				return false;
			}
			query.HasAnyProviderId = ids;
		}
		return _library.GetItemList(query).Any(i => i is Video v && Shows(v));
	}

	// A smaller file in the same folder as the 4K one is not an entry of its own: Jellyfin only lists the 4K file it
	// belongs to, and when that is hidden the smaller one is gone as well.
	private bool Shows(Video version) =>
		!Uhd.Is4K(version) && (version.OwnerId == Guid.Empty || _library.GetItemById(version.OwnerId) is not Video owner || !Uhd.Is4K(owner));

	private static string Title(Video file) => file is Episode episode
		? $"{episode.SeriesName} S{episode.ParentIndexNumber:00}E{episode.IndexNumber:00}"
		: file.Name + (file.ProductionYear is { } year ? $" ({year})" : string.Empty);
}
