using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.MkiAppHint.Services;

// Decides whether the app would spare this playback its transcode. The question is not "why does the browser
// transcode" but "what would happen in the app": Jellyfin's own StreamBuilder plans the same file, with the same
// audio and subtitle track, for the app. Everything that is not clearly better there ends in silence.
public class Judge
{
	// The name the web client gives itself. Apps built around it (desktop, Android, iOS, LG, Samsung) use their own.
	public const string WebClient = "Jellyfin Web";

	private const int NoLimit = 1_000_000_000;

	private const TranscodeReason Bitrate = TranscodeReason.ContainerBitrateExceedsLimit | TranscodeReason.VideoBitrateNotSupported | TranscodeReason.AudioBitrateNotSupported;

	// Jellyfin or the player could not tell what is wrong, so nobody can say that the app does better.
	private const TranscodeReason Unclear = TranscodeReason.DirectPlayError | TranscodeReason.UnknownVideoStreamInfo | TranscodeReason.UnknownAudioStreamInfo;

	private const TranscodeReason VideoReasons = TranscodeReason.VideoCodecNotSupported | TranscodeReason.VideoProfileNotSupported | TranscodeReason.VideoRangeTypeNotSupported
		| TranscodeReason.VideoCodecTagNotSupported | TranscodeReason.VideoLevelNotSupported | TranscodeReason.VideoResolutionNotSupported | TranscodeReason.VideoBitDepthNotSupported
		| TranscodeReason.VideoFramerateNotSupported | TranscodeReason.VideoRotationNotSupported | TranscodeReason.RefFramesNotSupported | TranscodeReason.AnamorphicVideoNotSupported
		| TranscodeReason.InterlacedVideoNotSupported;

	private readonly ILibraryManager _library;

	private readonly IMediaSourceManager _mediaSources;

	private readonly IMediaEncoder _encoder;

	public Judge(ILibraryManager library, IMediaSourceManager mediaSources, IMediaEncoder encoder)
	{
		_library = library;
		_mediaSources = mediaSources;
		_encoder = encoder;
	}

	// The parts that need no file: what Jellyfin reports about the running transcode. Null: look at the file.
	public static Verdict? FromTranscode(TranscodingInfo? info, PlayMethod? method)
	{
		if (info == null)
		{
			// Jellyfin learns about a transcode a few seconds after it started.
			return method is null or PlayMethod.Transcode ? Verdict.Wait : Verdict.Quiet("direct");
		}
		if (info.IsVideoDirect)
		{
			return Verdict.Quiet("copied");
		}
		if ((info.TranscodeReasons & Bitrate) != 0)
		{
			return Verdict.Quiet("bitrate");
		}
		return info.TranscodeReasons == 0 || (info.TranscodeReasons & Unclear) != 0 ? Verdict.Quiet("unclear") : null;
	}

	public Verdict Decide(SessionInfo session, User user, App app, Decoder? decoder)
	{
		var playing = session.NowPlayingItem;
		if (playing == null || playing.MediaType != MediaType.Video)
		{
			return Verdict.Wait;
		}
		if (!string.IsNullOrEmpty(session.PlayState?.LiveStreamId) || playing.Type is BaseItemKind.LiveTvChannel or BaseItemKind.TvChannel)
		{
			return Verdict.Quiet("live");
		}
		if (FromTranscode(session.TranscodingInfo, session.PlayState?.PlayMethod) is { } early)
		{
			return early;
		}
		var item = _library.GetItemById<BaseItem>(playing.Id, user);
		var source = item == null ? null : _mediaSources.GetStaticMediaSources(item, false, user)
			.FirstOrDefault(s => string.Equals(s.Id, session.PlayState?.MediaSourceId, StringComparison.OrdinalIgnoreCase));
		if (source?.VideoStream is not { Codec.Length: > 0 } video || source.Protocol != MediaProtocol.File || source.IsInfiniteStream)
		{
			return Verdict.Quiet("unclear");
		}
		if (!PlaysAsIs(Plan(app.Profile, source, session.PlayState?.AudioStreamIndex, session.PlayState?.SubtitleStreamIndex, user, playing.Id), video))
		{
			return Verdict.Quiet("app-too");
		}
		if (!app.ChecksDecoder(video.Codec.ToLowerInvariant()))
		{
			return Verdict.Show;
		}
		if (decoder == null)
		{
			return DecoderQuestion.For(video, source) is { } question ? Verdict.Ask(question) : Verdict.Quiet("device");
		}
		return decoder is { Supported: true, Efficient: true } ? Verdict.Show : Verdict.Quiet("device");
	}

	private StreamInfo? Plan(DeviceProfile profile, MediaSourceInfo source, int? audio, int? subtitle, User user, Guid itemId)
	{
		// No bitrate limit: a browser transcode for bitrate ended above. It has to be said, because a profile without one
		// is held to 8 Mbit/s, and most films are above that.
		return new StreamBuilder(_encoder, NullLogger.Instance).GetOptimalVideoStream(new MediaOptions
		{
			Profile = profile,
			MediaSources = new[] { source },
			MediaSourceId = source.Id,
			Context = EncodingContext.Streaming,
			DeviceId = "mki-app-hint",
			ItemId = itemId,
			AudioStreamIndex = audio,
			SubtitleStreamIndex = subtitle,
			MaxBitrate = NoLimit,
			EnableDirectPlay = true,
			EnableDirectStream = false,
			AllowAudioStreamCopy = true,
			AllowVideoStreamCopy = true
		});
	}

	// Played directly, or with only the container or the audio converted: the picture is not re-encoded.
	public static bool PlaysAsIs(StreamInfo? plan, MediaStream video)
	{
		if (plan == null)
		{
			return false;
		}
		if (plan.PlayMethod == PlayMethod.DirectPlay)
		{
			return true;
		}
		bool burnIn = plan.SubtitleStreamIndex >= 0 && plan.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Encode;
		return !burnIn && plan.PlayMethod == PlayMethod.Transcode && (plan.TranscodeReasons & (VideoReasons | Bitrate | Unclear)) == 0
			&& plan.VideoCodecs.Contains(video.Codec, StringComparer.OrdinalIgnoreCase);
	}
}

// Code: why ("direct", "copied", "bitrate", "unclear", "live", "app-too", "device"), or "show", "ask", "wait".
public sealed record Verdict(string Code, DecoderQuestion? Question = null)
{
	public static readonly Verdict Wait = new("wait");

	public static readonly Verdict Show = new("show");

	public static Verdict Quiet(string why) => new(why);

	public static Verdict Ask(DecoderQuestion question) => new("ask", question);
}

// The browser's answer about this file (navigator.mediaCapabilities). Efficient: with a hardware decoder.
public sealed class Decoder
{
	public bool Supported { get; set; }

	public bool Efficient { get; set; }
}

// The video as navigator.mediaCapabilities.decodingInfo wants it described.
public sealed record DecoderQuestion(string ContentType, int Width, int Height, long Bitrate, double Framerate)
{
	public static DecoderQuestion? For(MediaStream video, MediaSourceInfo source)
	{
		int width = video.Width ?? 0, height = video.Height ?? 0;
		if (width <= 0 || height <= 0)
		{
			return null;
		}
		bool deep = (video.BitDepth ?? 8) > 8, large = width > 2048 || height > 1152;
		string? codec = video.Codec?.ToLowerInvariant() switch
		{
			"h264" => (deep ? "avc1.6E00" : "avc1.6400") + (large ? "33" : "29"),
			"hevc" => (deep ? "hvc1.2.4.L" : "hvc1.1.6.L") + (large ? "153" : "120") + ".B0",
			"av1" => "av01.0." + (large ? "13M." : "09M.") + (deep ? "10" : "08"),
			"vp9" => (deep ? "vp09.02." : "vp09.00.") + (large ? "51." : "41.") + (deep ? "10" : "08"),
			_ => null
		};
		long bitrate = video.BitRate ?? source.Bitrate ?? 0;
		double framerate = video.RealFrameRate ?? video.AverageFrameRate ?? 0;
		return codec == null ? null : new DecoderQuestion("video/mp4; codecs=\"" + codec + "\"", width, height, bitrate > 0 ? bitrate : 8_000_000, framerate > 0 ? framerate : 24);
	}
}
