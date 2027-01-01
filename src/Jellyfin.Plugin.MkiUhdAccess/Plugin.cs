using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.MkiUhdAccess.Configuration;
using Jellyfin.Plugin.MkiUhdAccess.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiUhdAccess;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
	public static Plugin? Instance { get; private set; }

	// Set while the plugin is being uninstalled: from then on nothing is restricted any more.
	public static bool Uninstalled { get; private set; }

	public override string Name => "MKI 4K Access";

	public override Guid Id => Guid.Parse("5d0c7e52-8f0b-4b7e-9a63-2c1f4e7ab946");

	public override string Description => "Only the people you choose see and play 4K. Everyone else gets the smaller version.";

	public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
		: base(applicationPaths, xmlSerializer)
	{
		Instance = this;
		if (!DuplicateGuard.IsSuperseded)
		{
			DuplicateGuard.RetireOlderCopies(Id, logger);
		}
	}

	public static bool Active => !Uninstalled && Instance?.Configuration.Enabled == true;

	// The choice made for this user, otherwise the default: administrators have 4K, everyone else has not.
	public static bool IsAllowed(Guid userId, bool administrator) =>
		(Instance?.Configuration.Choices ?? new List<UserChoice>()).LastOrDefault(c => c != null && Guid.TryParse(c.UserId, out var id) && id == userId)?.Allowed
		?? administrator;

	public static event Action? ConfigSaved;

	public override void UpdateConfiguration(BasePluginConfiguration configuration)
	{
		if (configuration is PluginConfiguration incoming)
		{
			// One entry per user, the last one wins.
			incoming.Choices = (incoming.Choices ?? new List<UserChoice>())
				.Where(c => c != null && Guid.TryParse(c.UserId, out var id) && id != Guid.Empty)
				.GroupBy(c => Guid.Parse(c.UserId))
				.Select(g => new UserChoice { UserId = g.Key.ToString("N"), Allowed = g.Last().Allowed }).ToList();
		}
		base.UpdateConfiguration(configuration);
		ConfigSaved?.Invoke();
	}

	public override void OnUninstalling()
	{
		Uninstalled = true;
		// Without the plugin nothing would lift the restriction again, so it is lifted here.
		AccessService.Current?.LiftForUninstall();
		base.OnUninstalling();
	}

	public IEnumerable<PluginPageInfo> GetPages()
	{
		yield return new PluginPageInfo
		{
			Name = Name,
			EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
		};
	}
}
