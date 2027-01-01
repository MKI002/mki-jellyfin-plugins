using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.MkiUhdAccess.Services;

// The same again right after Jellyfin has read the picture size (its probe has order 100) and before it asks the online
// providers, which can take seconds. Saved at once: Jellyfin itself only saves the entry when those are done, and until
// then a new 4K file would be open to everyone.
public class EarlyTagProvider : TagProvider, IPreRefreshProvider, IHasOrder
{
	public int Order => 1000;

	protected override async Task<ItemUpdateType> MarkAsync(Video item, CancellationToken cancellationToken)
	{
		var type = await base.MarkAsync(item, cancellationToken).ConfigureAwait(false);
		if (type != ItemUpdateType.None)
		{
			await item.UpdateToRepositoryAsync(type, cancellationToken).ConfigureAwait(false);
		}
		return type;
	}
}

// Runs inside Jellyfin's own metadata refresh, after the online providers and before the entry is saved, so that a
// refresh that replaces all tags cannot lose the mark. Forced: also on entries whose metadata is locked.
public class TagProvider : IForcedProvider, ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>, ICustomMetadataProvider<MusicVideo>, ICustomMetadataProvider<Video>
{
	public string Name => "MKI 4K Access";

	public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken) => MarkAsync(item, cancellationToken);

	public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken) => MarkAsync(item, cancellationToken);

	public Task<ItemUpdateType> FetchAsync(MusicVideo item, MetadataRefreshOptions options, CancellationToken cancellationToken) => MarkAsync(item, cancellationToken);

	public Task<ItemUpdateType> FetchAsync(Video item, MetadataRefreshOptions options, CancellationToken cancellationToken) => MarkAsync(item, cancellationToken);

	protected virtual Task<ItemUpdateType> MarkAsync(Video item, CancellationToken cancellationToken) =>
		Task.FromResult(!DuplicateGuard.IsSuperseded && Uhd.Mark(item, Plugin.Active && Uhd.Is4K(item)) ? ItemUpdateType.MetadataImport : ItemUpdateType.None);
}
