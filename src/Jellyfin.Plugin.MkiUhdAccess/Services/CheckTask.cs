using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.MkiUhdAccess.Services;

// Changes are applied when they happen. This is the safety net for anything that happened while the plugin was not
// running, for example a user restored from a backup.
public class CheckTask : IScheduledTask
{
	private readonly AccessService _access;

	public CheckTask(AccessService access)
	{
		_access = access;
	}

	public string Name => "Check 4K access (MKI)";

	public string Key => "MkiUhdAccessCheck";

	public string Description => "Makes sure every 4K file is marked and hidden from everyone who is not on the 4K Access list.";

	public string Category => "Library";

	public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
	{
		new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
		new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks }
	};

	public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
	{
		await _access.ApplyAsync(cancellationToken).ConfigureAwait(false);
		progress.Report(100);
	}
}
