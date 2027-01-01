using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MkiMergeVersions;

public class PluginConfiguration : BasePluginConfiguration
{
	public bool DryRun { get; set; }

	public bool FixPrimaryOrder { get; set; } = true;

	public PrimaryChoice PrimaryResolution { get; set; } = PrimaryChoice.Highest;

	// Who may play 4K, only for users whose setting differs from the default. Everyone else, new users included,
	// follows the default: administrators may, all others may not.
	public UserAccess[] Access4k { get; set; } = Array.Empty<UserAccess>();
}

public class UserAccess
{
	public Guid UserId { get; set; }

	public bool Allowed { get; set; }
}
