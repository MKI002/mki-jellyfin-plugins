using System;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.MkiUhdAccess.Services;

// What counts as 4K, and the tag that marks it.
public static class Uhd
{
	// Jellyfin hides everything with a blocked tag from a user, in every list and every app. The name is this plugin's
	// own on purpose: a plain "4k" tag often comes from Radarr and sits on other files too.
	public const string Tag = "MKI 4K Access";

	// Larger than 2560x1440 on either side: every 4K master, also cropped (3840x1600) or 4:3 (2880x2160), but no 1440p.
	public const int MaxLongSide = 2560;

	public const int MaxShortSide = 1440;

	public static readonly BaseItemKind[] Kinds = { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.MusicVideo, BaseItemKind.Video };

	public static bool Is4K(BaseItem item)
	{
		if (item is not Video)
		{
			return false;
		}
		int width = item.Width, height = item.Height;
		if (width > 0 && height > 0)
		{
			return Math.Max(width, height) > MaxLongSide || Math.Min(width, height) > MaxShortSide;
		}
		// Not measured yet (a file that was just added): its name decides until Jellyfin has read the picture size.
		return (item.Path ?? string.Empty).Contains("2160p", StringComparison.OrdinalIgnoreCase);
	}

	public static bool HasTag(BaseItem item) => (item.Tags ?? Array.Empty<string>()).Contains(Tag, StringComparer.OrdinalIgnoreCase);

	// Sets or removes the tag on the entry in memory. False when it was right already.
	public static bool Mark(BaseItem item, bool on)
	{
		if (HasTag(item) == on)
		{
			return false;
		}
		var others = (item.Tags ?? Array.Empty<string>()).Where(t => !string.Equals(t, Tag, StringComparison.OrdinalIgnoreCase));
		item.Tags = (on ? others.Append(Tag) : others).ToArray();
		return true;
	}
}
