using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaHero.Configuration;
using MediaBrowser.Common.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaHero.Services;

public class Prewarmer : IHostedService, IDisposable
{
	private readonly HeroBuilder _builder;

	private readonly ILogger<Prewarmer> _logger;

	private Timer? _timer;

	public Prewarmer(HeroBuilder builder, ILogger<Prewarmer> logger)
	{
		_builder = builder;
		_logger = logger;
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		_timer = new Timer(delegate
		{
			OnTick();
		}, null, TimeSpan.FromSeconds(20L), TimeSpan.FromMinutes(1L));
		return Task.CompletedTask;
	}

	private void OnTick()
	{
		try
		{
			PluginConfiguration pluginConfiguration = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
			if (pluginConfiguration.Enabled)
			{
				_builder.Prewarm();
			}
		}
		catch (Exception ex)
		{
			LoggerExtensions.LogWarning((ILogger)(object)_logger, ex, "Cache pre-warm skipped", Array.Empty<object>());
		}
	}

	public Task StopAsync(CancellationToken cancellationToken)
	{
		_timer?.Change(-1, 0);
		return Task.CompletedTask;
	}

	public void Dispose()
	{
		_timer?.Dispose();
		GC.SuppressFinalize(this);
	}
}
