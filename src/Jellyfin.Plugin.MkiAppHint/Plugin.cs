using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.MkiAppHint.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiAppHint;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
	public const int MinDays = 1;

	public const int MaxDays = 365;

	public const int MaxMessage = 200;

	public static Plugin? Instance { get; private set; }

	// Set while the plugin is being uninstalled, so nothing writes its files again.
	public static bool Uninstalled { get; private set; }

	public override string Name => "MKI App Hint";

	public override Guid Id => Guid.Parse("07764254-c534-4789-8543-9fca8fc3cc37");

	public override string Description => "Tells people watching in a browser when the Jellyfin app would play their video without transcoding, and only then.";

	public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
		: base(applicationPaths, xmlSerializer)
	{
		Instance = this;
		if (!DuplicateGuard.IsSuperseded)
		{
			DuplicateGuard.RetireOlderCopies(Id, logger);
		}
	}

	public static PluginConfiguration Config => Instance?.Configuration ?? new PluginConfiguration();

	public static int Days => Math.Clamp(Config.DaysBetween, MinDays, MaxDays);

	public static event Action? ConfigSaved;

	public override void UpdateConfiguration(BasePluginConfiguration configuration)
	{
		base.UpdateConfiguration(configuration);
		ConfigSaved?.Invoke();
	}

	public override void OnUninstalling()
	{
		Uninstalled = true;
		try
		{
			Services.WebPatcher.RemoveScript(ApplicationPaths);
		}
		catch (Exception)
		{
			// Uninstalling must not fail because index.html is read-only.
		}
		try
		{
			// Who saw the hint and when goes with the plugin.
			string folder = Path.Combine(ApplicationPaths.PluginConfigurationsPath, "MkiAppHint");
			if (Directory.Exists(folder))
			{
				Directory.Delete(folder, true);
			}
		}
		catch (Exception)
		{
		}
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
