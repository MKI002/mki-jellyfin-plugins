using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiMergeVersions;

public class QuietWatcher : IHostedService, IDisposable
{
	private static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(5L);

	private static readonly TimeSpan OnTick = TimeSpan.FromMinutes(1L);

	private readonly ILibraryManager _library;

	private readonly IUserManager _users;

	private readonly IUserDataManager _userData;

	private readonly ILogger<QuietWatcher> _log;

	private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

	private DateTime _lastChange = DateTime.MinValue;

	private bool _dirty;

	private Timer? _timer;

	public QuietWatcher(ILibraryManager library, IUserManager users, IUserDataManager userData, ILogger<QuietWatcher> log)
	{
		_library = library;
		_users = users;
		_userData = userData;
		_log = log;
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		_library.ItemAdded += OnTouched;
		_library.ItemUpdated += OnTouched;
		_library.ItemRemoved += OnTouched;
		_timer = new Timer(delegate(object? _)
		{
			_ = CheckAsync();
		}, null, OnTick, OnTick);
		LoggerExtensions.LogInformation((ILogger)(object)_log, "MKI Merge: quiet watcher active - merges once the library has been unchanged for {Minutes} minutes", new object[1] { QuietPeriod.TotalMinutes });
		return Task.CompletedTask;
	}

	public Task StopAsync(CancellationToken cancellationToken)
	{
		_library.ItemAdded -= OnTouched;
		_library.ItemUpdated -= OnTouched;
		_library.ItemRemoved -= OnTouched;
		_timer?.Change(-1, -1);
		return Task.CompletedTask;
	}

	private void OnTouched(object? sender, ItemChangeEventArgs e)
	{
		if (e.Item is Movie)
		{
			_lastChange = DateTime.UtcNow;
			_dirty = true;
		}
	}

	private async Task CheckAsync()
	{
		if (!_dirty || DateTime.UtcNow - _lastChange < QuietPeriod || !(await _lock.WaitAsync(0).ConfigureAwait(continueOnCapturedContext: false)))
		{
			return;
		}
		try
		{
			_dirty = false;
			PluginConfiguration pluginConfiguration = ((BasePlugin<PluginConfiguration>)(object)Plugin.Instance)?.Configuration ?? new PluginConfiguration();
			LoggerExtensions.LogInformation((ILogger)(object)_log, "MKI Merge: library is quiet, merging", Array.Empty<object>());
			// Skipped while the scheduled task is running; the watcher then tries again on its next tick.
			if (await new MergeService(_library, _users, _userData, (ILogger)(object)_log).RunAsync(pluginConfiguration.DryRun, pluginConfiguration.FixPrimaryOrder, pluginConfiguration.PrimaryResolution, null, wait: false, afterQuiet: true, CancellationToken.None).ConfigureAwait(continueOnCapturedContext: false) == null)
			{
				_dirty = true;
			}
		}
		catch (Exception ex)
		{
			LoggerExtensions.LogError((ILogger)(object)_log, ex, "MKI Merge: run after quiet period failed", Array.Empty<object>());
		}
		finally
		{
			_lock.Release();
		}
	}

	public void Dispose()
	{
		_timer?.Dispose();
		_lock.Dispose();
		GC.SuppressFinalize(this);
	}
}
