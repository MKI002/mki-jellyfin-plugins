using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.MkiAppHint.Services;

// The app to recommend per kind of device, and for computers what that app can play. The profile follows what the app
// sends to Jellyfin itself with its default settings.
public sealed class App
{
	private static readonly App Desktop = new()
	{
		Name = "Jellyfin",
		// Jellyfin Desktop plays with mpv and tells the server it can play every video file (native/nativeshell.js).
		Profile = new DeviceProfile
		{
			Name = "Jellyfin Desktop",
			DirectPlayProfiles = new[] { new DirectPlayProfile { Type = DlnaProfileType.Video } },
			TranscodingProfiles = new[] { Hls("ts", "h264", "aac,mp3,ac3,opus") },
			SubtitleProfiles = Subtitles(SubtitleDeliveryMethod.Embed, "srt", "subrip", "ass", "ssa", "sub", "smi", "pgssub", "dvdsub", "dvbsub", "pgs")
				.Concat(Subtitles(SubtitleDeliveryMethod.External, "srt", "subrip", "ass", "ssa", "sub", "smi")).ToArray()
		}
	};

	private static readonly Dictionary<string, App> ByPlatform = new(StringComparer.Ordinal)
	{
		// Windows and Mac get the installer itself (Downloads), everyone else a store page.
		["windows"] = Desktop,
		["mac"] = Desktop,
		["linux"] = new App { Name = Desktop.Name, Profile = Desktop.Profile, Link = "https://flathub.org/apps/details/org.jellyfin.JellyfinDesktop", Store = "Flathub" },

		["android"] = new App { Name = "Jellyfin", Link = "https://play.google.com/store/apps/details?id=org.jellyfin.mobile", Store = "Google Play" },

		// "Jellyfin Mobile" for iPhone and iPad is the web client in Safari's engine and transcodes just the same.
		// Swiftfin, also from the Jellyfin project, brings its own player.
		["ios"] = new App { Name = "Swiftfin", Link = "https://apps.apple.com/app/swiftfin/id1604098728", Store = "the App Store" }
	};

	public static IReadOnlyDictionary<string, App> All => ByPlatform;

	public string Name { get; private init; } = string.Empty;

	// The app's page in a store. Empty where the browser downloads the installer.
	public string Link { get; private init; } = string.Empty;

	// The store's name as it reads after "Open".
	public string Store { get; private init; } = string.Empty;

	// What the app can play. Null on phones and tablets, where nothing has to be proven (Judge).
	public DeviceProfile? Profile { get; private init; }

	// Null for everything without an app that is known to help: TVs, consoles, Chromebooks, unknown devices.
	public static App? For(string? platform) => platform != null && ByPlatform.TryGetValue(platform, out var app) ? app : null;

	private static TranscodingProfile Hls(string container, string video, string audio) =>
		new() { Type = DlnaProfileType.Video, Protocol = MediaStreamProtocol.hls, Context = EncodingContext.Streaming, Container = container, VideoCodec = video, AudioCodec = audio };

	private static IEnumerable<SubtitleProfile> Subtitles(SubtitleDeliveryMethod method, params string[] formats) =>
		formats.Select(f => new SubtitleProfile { Format = f, Method = method });
}
