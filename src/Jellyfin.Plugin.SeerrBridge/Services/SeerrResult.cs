namespace Jellyfin.Plugin.SeerrBridge.Services;

public record SeerrResult(int TmdbId, string MediaType, string Title, string? Year, string? PosterPath, string? Overview, double Rating, string Status);
