using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.MkiAppHint.Services;

// The app to recommend per kind of device, and what that app can play. The profiles follow what each app sends to
// Jellyfin itself with its default settings, and leave out what is uncertain: an app that is listed here with less
// than it can do only means one hint less.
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
		["windows"] = Desktop.At("https://github.com/jellyfin/jellyfin-desktop/releases/latest", "On that page, pick the file that ends in windows-x64.exe."),
		["mac"] = Desktop.At("https://github.com/jellyfin/jellyfin-desktop/releases/latest", "On that page, pick the .dmg file for your Mac."),
		["linux"] = Desktop.At("https://flathub.org/apps/details/org.jellyfin.JellyfinDesktop", string.Empty),

		// Jellyfin for Android plays with ExoPlayer, which uses the phone's own decoders (DeviceProfileBuilder.kt).
		// Whether the phone has one for this very file is asked in the browser (NeedsDecoder). Styled subtitles (ASS)
		// are still burned in by default, so they are not listed. Dolby Vision without an HDR10 or SDR base has wrong
		// colours on phones without Dolby Vision.
		["android"] = new App
		{
			Name = "Jellyfin",
			Link = "https://play.google.com/store/apps/details?id=org.jellyfin.mobile",
			ChecksDecoder = _ => true,
			Profile = new DeviceProfile
			{
				Name = "Jellyfin for Android",
				DirectPlayProfiles = new[]
				{
					Video("mp4,m4v,mov", "h264,hevc,av1,vp9,mpeg4", "mp1,mp2,mp3,aac,alac,ac3,opus"),
					Video("mkv", "h264,hevc,av1,vp8,vp9,mpeg4", "mp1,mp2,mp3,aac,vorbis,opus,flac,alac,ac3,eac3,dts,mlp,truehd,pcm_s16le,pcm_s24le"),
					Video("webm", "vp8,vp9,av1", "vorbis,opus"),
					Video("ts,mpegts", "h264,hevc", "mp1,mp2,mp3,aac,ac3,eac3,dts,truehd")
				},
				TranscodingProfiles = new[] { Hls("ts", "h264", "aac,mp3,ac3,eac3") },
				CodecProfiles = new[] { Ranges("hevc,av1,vp9", "SDR|HDR10|HDR10Plus|HLG|DOVIWithHDR10|DOVIWithHDR10Plus|DOVIWithHLG|DOVIWithSDR") },
				SubtitleProfiles = Subtitles(SubtitleDeliveryMethod.Embed, "dvbsub", "pgssub", "srt", "subrip", "ttml")
					.Concat(Subtitles(SubtitleDeliveryMethod.External, "srt", "subrip", "ttml", "vtt", "webvtt")).ToArray()
			}
		},

		// "Jellyfin Mobile" for iPhone and iPad is the web client in Safari's engine and transcodes just the same.
		// Swiftfin, also from the Jellyfin project, brings its own player (MediaPlayerType+MPV.swift). It plays AV1 only
		// on devices with an AV1 decoder, so that is asked in the browser.
		["ios"] = new App
		{
			Name = "Swiftfin",
			Link = "https://apps.apple.com/app/swiftfin/id1604098728",
			ChecksDecoder = codec => codec == "av1",
			Profile = new DeviceProfile
			{
				Name = "Swiftfin",
				DirectPlayProfiles = new[]
				{
					Video("mkv,mp4,m4v,mov,ts,mpegts,avi,webm", "h264,hevc,av1,vp9,vp8,mpeg4,mpeg2video,vc1", "aac,ac3,alac,dts,eac3,flac,mp2,mp3,opus,truehd,vorbis,pcm_s16le,pcm_s24le")
				},
				TranscodingProfiles = new[] { Hls("mp4", "h264,hevc", "aac,ac3,eac3,flac,mp3,opus") },
				CodecProfiles = new[]
				{
					Ranges("h264", "SDR"),
					Ranges("hevc", "SDR|HDR10|HDR10Plus|HLG|DOVIWithHDR10|DOVIWithHDR10Plus|DOVIWithHLG", Condition(ProfileConditionType.NotEquals, ProfileConditionValue.IsInterlaced, "true")),
					Ranges("av1,vp9", "SDR|HDR10|HDR10Plus|HLG", Condition(ProfileConditionType.NotEquals, ProfileConditionValue.IsInterlaced, "true"))
				},
				SubtitleProfiles = Subtitles(SubtitleDeliveryMethod.Embed, "ass", "ssa", "dvbsub", "dvdsub", "mov_text", "pgssub", "subrip", "srt", "vtt")
					.Concat(Subtitles(SubtitleDeliveryMethod.External, "subrip", "srt", "ass", "ssa", "vtt")).ToArray()
			}
		}
	};

	public static IReadOnlyDictionary<string, App> All => ByPlatform;

	public string Name { get; private init; } = string.Empty;

	public string Link { get; private init; } = string.Empty;

	// What to look for behind the link, where that is not obvious.
	public string Note { get; private init; } = string.Empty;

	public DeviceProfile Profile { get; private init; } = new();

	// Video codecs (as Jellyfin names them) for which the device itself has to confirm that it decodes this file.
	public Func<string, bool> ChecksDecoder { get; private init; } = _ => false;

	// Null for everything without an app that is known to help: TVs, consoles, Chromebooks, unknown devices.
	public static App? For(string? platform) => platform != null && ByPlatform.TryGetValue(platform, out var app) ? app : null;

	private App At(string link, string note) => new() { Name = Name, Link = link, Note = note, Profile = Profile, ChecksDecoder = ChecksDecoder };

	private static DirectPlayProfile Video(string containers, string video, string audio) =>
		new() { Type = DlnaProfileType.Video, Container = containers, VideoCodec = video, AudioCodec = audio };

	private static TranscodingProfile Hls(string container, string video, string audio) =>
		new() { Type = DlnaProfileType.Video, Protocol = MediaStreamProtocol.hls, Context = EncodingContext.Streaming, Container = container, VideoCodec = video, AudioCodec = audio };

	private static IEnumerable<SubtitleProfile> Subtitles(SubtitleDeliveryMethod method, params string[] formats) =>
		formats.Select(f => new SubtitleProfile { Format = f, Method = method });

	private static CodecProfile Ranges(string codecs, string ranges, params ProfileCondition[] more) =>
		new() { Type = CodecType.Video, Codec = codecs, Conditions = more.Prepend(Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoRangeType, ranges)).ToArray() };

	private static ProfileCondition Condition(ProfileConditionType type, ProfileConditionValue property, string value) =>
		new() { Condition = type, Property = property, Value = value, IsRequired = false };
}
