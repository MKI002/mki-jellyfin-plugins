namespace Jellyfin.Plugin.SeerrBridge.Api;

public class RequestBody
{
	public string MediaType { get; set; } = string.Empty;

	public int TmdbId { get; set; }
}
