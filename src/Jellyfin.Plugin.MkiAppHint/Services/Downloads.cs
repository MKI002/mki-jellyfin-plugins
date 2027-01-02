using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiAppHint.Services;

// Direct links to the desktop app's installers, so nobody has to find the right file in a list on GitHub. The file
// names contain the version, so the newest release is looked up, at most once a day and only when someone needs a link.
// Previews are never offered. Until the first answer, and for a kind of computer the newest release has no file for,
// the links below are used; GitHub keeps old releases.
public sealed class Downloads
{
	private const string Latest = "https://api.github.com/repos/jellyfin/jellyfin-desktop/releases/latest";

	// Only files of the Jellyfin project itself are ever handed out, whatever the answer says.
	private const string Trusted = "https://github.com/jellyfin/jellyfin-desktop/releases/download/";

	private const string Known = Trusted + "v1.12.0/JellyfinMediaPlayer-1.12.0-";

	private static readonly TimeSpan Fresh = TimeSpan.FromDays(1);

	private static readonly IReadOnlyDictionary<string, string> Fallback = new Dictionary<string, string>(StringComparer.Ordinal)
	{
		["windows-x64"] = Known + "windows-x64.exe",
		["windows-x86"] = Known + "windows-x86.exe",
		["mac-arm"] = Known + "AppleSilicon.dmg",
		["mac-intel"] = Known + "Intel.dmg"
	};

	private readonly ILogger<Downloads> _logger;

	private volatile IReadOnlyDictionary<string, string> _links = Fallback;

	private long _askedAt;

	// GitHub answers nobody without a name.
	private static readonly HttpClient Http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
	{
		Timeout = TimeSpan.FromSeconds(20),
		MaxResponseContentBufferSize = 2 * 1024 * 1024,
		DefaultRequestHeaders = { { "User-Agent", "MKI-App-Hint" } }
	};

	public Downloads(ILogger<Downloads> logger)
	{
		_logger = logger;
	}

	// Never waits for GitHub: a lookup that is due runs in the background, for the next person.
	public IReadOnlyDictionary<string, string> Links()
	{
		long asked = Interlocked.Read(ref _askedAt), now = DateTime.UtcNow.Ticks;
		if (now - asked >= Fresh.Ticks && Interlocked.CompareExchange(ref _askedAt, now, asked) == asked)
		{
			_ = Task.Run(LookUp);
		}
		return _links;
	}

	public static IReadOnlyDictionary<string, string> Read(string json) =>
		Pick((JsonSerializer.Deserialize<Release>(json)?.Assets ?? Array.Empty<Asset>()).Select(a => a.Url ?? string.Empty));

	// The names changed with the app's name (JellyfinMediaPlayer-1.12.0-AppleSilicon.dmg, jellyfin-desktop-arm64.dmg), so
	// only the parts that say what the file is for count.
	private static IReadOnlyDictionary<string, string> Pick(IEnumerable<string> urls)
	{
		var files = urls.Where(u => u.StartsWith(Trusted, StringComparison.Ordinal)).Select(u => (Url: u, Name: u[(u.LastIndexOf('/') + 1)..])).ToList();
		string Find(string key, string ending, params string[] words) =>
			files.FirstOrDefault(f => f.Name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)
				&& words.Any(w => f.Name.Contains(w, StringComparison.OrdinalIgnoreCase))
				&& !f.Name.Contains("legacy", StringComparison.OrdinalIgnoreCase)
				&& !f.Name.Contains("portable", StringComparison.OrdinalIgnoreCase)).Url ?? Fallback[key];
		return new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["windows-x64"] = Find("windows-x64", ".exe", "x64"),
			["windows-x86"] = Find("windows-x86", ".exe", "windows-x86"),
			["mac-arm"] = Find("mac-arm", ".dmg", "AppleSilicon", "arm64"),
			["mac-intel"] = Find("mac-intel", ".dmg", "Intel", "x86_64", "x64")
		};
	}

	private async Task LookUp()
	{
		try
		{
			_links = Read(await Http.GetStringAsync(Latest).ConfigureAwait(false));
		}
		catch (Exception ex)
		{
			// The links in use still work; tomorrow is soon enough to ask again.
			_logger.LogInformation("MKI App Hint could not look up the newest desktop app and keeps the links it has: {Reason}", ex.Message);
		}
	}

	private sealed record Release([property: JsonPropertyName("assets")] Asset[]? Assets);

	private sealed record Asset([property: JsonPropertyName("browser_download_url")] string? Url);
}
