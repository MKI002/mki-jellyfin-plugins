using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MkiUhdAccess.Configuration;

// Off after installing: nobody loses anything until an administrator has chosen who keeps 4K and turns it on.
public class PluginConfiguration : BasePluginConfiguration
{
	public bool Enabled { get; set; }

	// Only what an administrator changed by hand. Without an entry here administrators have 4K and everyone else has
	// not, including users added later.
	public List<UserChoice> Choices { get; set; } = new();
}

public class UserChoice
{
	public string UserId { get; set; } = string.Empty;

	public bool Allowed { get; set; }
}
