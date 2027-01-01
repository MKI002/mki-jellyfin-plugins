using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.MkiMergeVersions.Api;

// Administrators only: the history names movies from every library.
[ApiController]
[Route("MkiMergeVersions")]
public class MergeVersionsController : ControllerBase
{
	[HttpGet("History")]
	[Authorize(Policy = "RequiresElevation")]
	public ActionResult History()
	{
		Response.Headers.CacheControl = "private, no-store";
		Response.Headers.Vary = "Authorization";
		RunHistory history = Plugin.Instance?.History;
		return history == null ? NotFound() : new JsonResult(new { Keep = RunHistory.MaxRuns, Runs = history.Runs() });
	}
}
