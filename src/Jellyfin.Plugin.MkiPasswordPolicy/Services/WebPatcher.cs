using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiPasswordPolicy.Services;

// The web client script runs in one of two modes. "link" (nothing configured, nothing pending) only adds the
// administrator's shortcut on a user's Password tab and changes nothing else. "full" adds the sign-in dialog and
// the live password hints while the plugin has something to enforce.
public class WebPatcher : IHostedService
{
	private const string Script = "<script src=\"../MkiPasswordPolicy/client.js\" data-mki-password-policy-injected=\"1\" data-mode=\"{0}\" defer></script>";

	private static readonly Regex Entry = new("\\s*<script[^>]*mki-password-policy-injected[^>]*></script>", RegexOptions.IgnoreCase);

	private readonly object _lock = new();

	private readonly IApplicationPaths _paths;

	private readonly PolicyStore _store;

	private readonly ILogger<WebPatcher> _logger;

	public WebPatcher(IApplicationPaths paths, PolicyStore store, ILogger<WebPatcher> logger)
	{
		_paths = paths;
		_store = store;
		_logger = logger;
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Plugin.ConfigSaved += Sync;
		Sync();
		return Task.CompletedTask;
	}

	public Task StopAsync(CancellationToken cancellationToken)
	{
		Plugin.ConfigSaved -= Sync;
		return Task.CompletedTask;
	}

	public void Sync()
	{
		try
		{
			bool active = Policy.Configured(Plugin.Config) || _store.AnyMustChange();
			lock (_lock)
			{
				Write(active ? "full" : "link");
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "MKI Password Policy could not update the web client");
		}
	}

	private void Write(string mode)
	{
		string? root = WebRoot();
		if (root == null)
		{
			_logger.LogWarning("Web client folder not found - the password dialog will be missing in browsers");
			return;
		}
		string file = Path.Combine(root, "index.html");
		string original = File.ReadAllText(file);
		string updated = Entry.Replace(original, string.Empty);
		int end = updated.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
		if (end < 0)
		{
			_logger.LogWarning("No </body> found in index.html");
			return;
		}
		updated = updated.Insert(end, string.Format(CultureInfo.InvariantCulture, Script, mode));
		if (updated != original)
		{
			WriteFile(file, updated);
			_logger.LogInformation("MKI Password Policy web client script set to {Mode} mode ({Path})", mode, file);
		}
	}

	// Called when the plugin is uninstalled, so the web client does not keep loading a script that is gone.
	public static void Remove(IApplicationPaths paths)
	{
		string? root = WebRoot(paths);
		if (root == null)
		{
			return;
		}
		string file = Path.Combine(root, "index.html");
		string original = File.ReadAllText(file);
		string updated = Entry.Replace(original, string.Empty);
		if (updated != original)
		{
			WriteFile(file, updated);
		}
	}

	private string? WebRoot() => WebRoot(_paths);

	private static string? WebRoot(IApplicationPaths paths)
	{
		string?[] candidates =
		{
			TryGet(() => paths.WebPath),
			"/jellyfin/jellyfin-web",
			"/usr/share/jellyfin/web",
			"/usr/lib/jellyfin/bin/jellyfin-web"
		};
		foreach (string? path in candidates)
		{
			if (!string.IsNullOrEmpty(path) && File.Exists(Path.Combine(path, "index.html")))
			{
				return path;
			}
		}
		return null;
	}

	private static string? TryGet(Func<string?> f)
	{
		try
		{
			return f();
		}
		catch (Exception)
		{
			return null;
		}
	}

	// Through a temporary file, so a crash mid-write cannot leave a cut-off index.html behind. Where the folder
	// allows no new files, the file is written in place as before.
	private static void WriteFile(string file, string content)
	{
		string tmp = file + ".mki-passwordpolicy.tmp";
		try
		{
			File.WriteAllText(tmp, content);
			File.Move(tmp, file, overwrite: true);
			return;
		}
		catch (UnauthorizedAccessException)
		{
		}
		catch (IOException)
		{
		}
		try
		{
			File.Delete(tmp);
		}
		catch (Exception)
		{
		}
		File.WriteAllText(file, content);
	}
}
