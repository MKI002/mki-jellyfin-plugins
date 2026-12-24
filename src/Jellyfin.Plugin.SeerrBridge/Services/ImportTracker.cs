using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.SeerrBridge.Services;

// Remembers which titles are between "download finished" and "in the library".
//
// Seerr has no status for that stretch: it lists a download only while it is in the Radarr or Sonarr queue, and the
// title then falls back to "requested" until Seerr finds it in Jellyfin. So the end of each download is noted here.
public class ImportTracker
{
	// Past this something is stuck (a blocked import, a title Jellyfin does not recognise), and "importing" would be wrong.
	private static readonly TimeSpan LongestImport = TimeSpan.FromMinutes(30);

	private const int Processing = 3;

	private sealed class Entry
	{
		// When the last download is due, as Radarr or Sonarr estimated it.
		public DateTime Due = DateTime.MaxValue;

		public DateTime? ImportingSince;
	}

	private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

	// Takes one title as Seerr describes it ("mediaInfo") and tells whether it is being imported right now.
	public bool Observe(string mediaType, int tmdbId, JsonElement media)
	{
		return Observe(mediaType, tmdbId, media, DateTime.UtcNow);
	}

	public bool Observe(string mediaType, int tmdbId, JsonElement media, DateTime now)
	{
		string key = Key(mediaType, tmdbId);
		lock (_entries)
		{
			if (Number(media, "status") != Processing)
			{
				_entries.Remove(key);
				return false;
			}
			_entries.TryGetValue(key, out Entry entry);
			List<JsonElement> downloads = Downloads(media);
			if (downloads.Count > 0)
			{
				entry ??= _entries[key] = new Entry();
				entry.Due = downloads.Max(Due);
				if (downloads.All(Finished))
				{
					entry.ImportingSince ??= now;
				}
				else
				{
					entry.ImportingSince = null;
				}
			}
			else if (entry != null && !entry.ImportingSince.HasValue)
			{
				if (entry.Due <= now)
				{
					// Gone from the queue around the time it was due: it finished between two looks.
					entry.ImportingSince = now;
				}
				else
				{
					// Gone well before it was due: removed or failed, not imported.
					_entries.Remove(key);
					return false;
				}
			}
			return entry != null && entry.ImportingSince.HasValue && now - entry.ImportingSince.Value < LongestImport;
		}
	}

	// Forgets every title that Seerr no longer lists as being fetched.
	public void KeepOnly(IEnumerable<(string MediaType, int TmdbId)> titles)
	{
		HashSet<string> keys = titles.Select(t => Key(t.MediaType, t.TmdbId)).ToHashSet(StringComparer.Ordinal);
		lock (_entries)
		{
			foreach (string key in _entries.Keys.Where(k => !keys.Contains(k)).ToList())
			{
				_entries.Remove(key);
			}
		}
	}

	private static string Key(string mediaType, int tmdbId)
	{
		return mediaType + "/" + tmdbId;
	}

	private static List<JsonElement> Downloads(JsonElement media)
	{
		return media.TryGetProperty("downloadStatus", out JsonElement list) && list.ValueKind == JsonValueKind.Array
			? list.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object).ToList()
			: new List<JsonElement>();
	}

	private static bool Finished(JsonElement download)
	{
		return Number(download, "size") > 0 && Number(download, "sizeLeft") == 0;
	}

	private static DateTime Due(JsonElement download)
	{
		return download.TryGetProperty("estimatedCompletionTime", out JsonElement value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out DateTimeOffset due)
			? due.UtcDateTime
			: DateTime.MaxValue;
	}

	private static double? Number(JsonElement e, string name)
	{
		return e.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
	}
}
