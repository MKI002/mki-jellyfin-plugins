using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MkiAppHint.Configuration;

// Off after installing: nobody sees anything, and the web client stays as it is, until an administrator chooses who
// gets the hint.
public class PluginConfiguration : BasePluginConfiguration
{
	public HintAudience Audience { get; set; } = HintAudience.Off;

	public HintRepeat Repeat { get; set; } = HintRepeat.Days;

	// With Repeat on Days: one person sees the hint at most once in this many days, on whatever browser they use.
	public int DaysBetween { get; set; } = 7;

	// The administrator's own sentence, for example in another language. Empty: the built-in one. "{app}" stands for
	// the name of the app.
	public string Message { get; set; } = string.Empty;
}

public enum HintRepeat
{
	Days,

	// Once per person for each film or episode.
	Video,

	// At every playback the app would have spared the server.
	Always
}

public enum HintAudience
{
	Off,

	// For trying it out: only administrators see it.
	Admins,

	Everyone
}
