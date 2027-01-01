#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MkiMergeVersions;

// What the last runs did, for the settings page. Jellyfin starts a new log file every day and deletes old ones, so the
// log alone cannot answer "what did it merge last week". Kept by number, never by age, in a file of its own.
public class RunHistory
{
	public const int MaxRuns = 50;

	// Per run and for the whole file: a first merge of a large library must not grow the file without limit.
	public const int MaxLinesPerRun = 500;

	private const int MaxLines = 2000;

	// Far more than the limits above can ever write.
	private const long MaxFileBytes = 16 * 1024 * 1024;

	private readonly object _lock = new();

	private readonly string _file;

	private readonly ILogger _log;

	private List<RunRecord>? _runs;

	public RunHistory(string pluginConfigurationsPath, ILogger log)
	{
		_file = Path.Combine(pluginConfigurationsPath, "MkiMergeVersions", "history.json");
		_log = log;
	}

	public List<RunRecord> Runs()
	{
		lock (_lock)
		{
			return Load().Select(r => r.Copy()).ToList();
		}
	}

	// Never throws: the history must not be able to make a merge run fail.
	public void Add(RunRecord run)
	{
		try
		{
			lock (_lock)
			{
				List<RunRecord> runs = Load();
				RunRecord? newest = runs.Count > 0 ? runs[0] : null;
				if (newest != null && run.AddsNothingTo(newest))
				{
					// The hourly run usually finds nothing. It is counted on the entry before it, so it never pushes a
					// real merge out of the list.
					newest.Repeats++;
					newest.LastAt = run.At;
				}
				else
				{
					runs.Insert(0, run);
					Trim(runs);
				}
				Save(runs);
			}
		}
		catch (Exception ex)
		{
			_log.LogWarning(ex, "MKI Merge: could not save the run history; the settings page may not list the latest run after a restart");
		}
	}

	private static void Trim(List<RunRecord> runs)
	{
		if (runs.Count > MaxRuns)
		{
			runs.RemoveRange(MaxRuns, runs.Count - MaxRuns);
		}
		// Over the limit the oldest runs get shorter, they never disappear: first what was left alone, then the rest.
		// The newest run stays whole, later runs are compared with it.
		int over = runs.Sum(r => r.Lines.Count) - MaxLines;
		for (int i = runs.Count - 1; i > 0 && over > 0; i--)
		{
			over -= runs[i].Shorten(over, onlyKept: true);
		}
		for (int i = runs.Count - 1; i > 0 && over > 0; i--)
		{
			over -= runs[i].Shorten(over, onlyKept: false);
		}
	}

	private List<RunRecord> Load()
	{
		if (_runs != null)
		{
			return _runs;
		}
		List<RunRecord> runs = new();
		if (!File.Exists(_file))
		{
			return _runs = runs;
		}
		try
		{
			if (new FileInfo(_file).Length > MaxFileBytes)
			{
				throw new JsonException("The file is too large.");
			}
			List<RunRecord?>? saved = JsonSerializer.Deserialize<List<RunRecord?>>(File.ReadAllText(_file));
			foreach (RunRecord? r in saved ?? new List<RunRecord?>())
			{
				if (r != null)
				{
					r.Lines = (r.Lines ?? new List<RunLine>()).Where(l => l != null).ToList();
					r.Shorten(r.Lines.Count - MaxLinesPerRun, onlyKept: false);
					runs.Add(r);
				}
			}
			Trim(runs);
		}
		catch (JsonException ex)
		{
			// Any other error (a file that is locked for a moment) goes to the caller and the next call tries again.
			// Kept aside instead of being overwritten by the next save.
			string aside = _file + ".broken-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
			try
			{
				File.Move(_file, aside);
			}
			catch (Exception)
			{
			}
			runs = new List<RunRecord>();
			_log.LogWarning(ex, "MKI Merge: could not read the run history; it was set aside as {File} and a new one starts", Path.GetFileName(aside));
		}
		return _runs = runs;
	}

	private void Save(List<RunRecord> runs)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
		string tmp = _file + ".tmp";
		File.WriteAllText(tmp, JsonSerializer.Serialize(runs));
		File.Move(tmp, _file, overwrite: true);
	}
}

public class RunRecord
{
	public const string Done = "done";

	public const string Stopped = "stopped";

	public const string Failed = "failed";

	public DateTime At { get; set; } = DateTime.UtcNow;

	public bool DryRun { get; set; }

	// Started by the quiet watcher instead of the scheduled task.
	public bool AfterQuiet { get; set; }

	public string Outcome { get; set; } = Failed;

	public int Movies { get; set; }

	public int Merged { get; set; }

	public int Rebuilt { get; set; }

	public int Split { get; set; }

	public int Released { get; set; }

	public int Errors { get; set; }

	public List<RunLine> Lines { get; set; } = new();

	// Lines left out because the run had more than RunHistory.MaxLinesPerRun.
	public int Omitted { get; set; }

	// Later runs that had nothing to add to this one, and when the newest of them started.
	public int Repeats { get; set; }

	public DateTime? LastAt { get; set; }

	public void Merge(string title, string text) { Merged++; Add(RunLine.Merged, title, text); }

	public void Rebuild(string title, string text) { Rebuilt++; Add(RunLine.Rebuilt, title, text); }

	public void Unlink(string title, string text) { Split++; Add(RunLine.Split, title, text); }

	public void Release(string title, string text) { Released++; Add(RunLine.Released, title, text); }

	public void Error(string title, string text) { Errors++; Add(RunLine.Failed, title, text); }

	public void Keep(string title, string text) { Add(RunLine.Kept, title, text); }

	private void Add(string kind, string? title, string text)
	{
		if (Lines.Count >= RunHistory.MaxLinesPerRun)
		{
			Omitted++;
			// What was left alone makes room for changes and errors.
			int spare = kind == RunLine.Kept ? -1 : Lines.FindLastIndex(l => l.Kind == RunLine.Kept);
			if (spare < 0)
			{
				return;
			}
			Lines.RemoveAt(spare);
		}
		Lines.Add(new RunLine { Kind = kind, Title = title ?? string.Empty, Text = text });
	}

	// True when this run changed nothing and says nothing the earlier one did not already say.
	public bool AddsNothingTo(RunRecord earlier)
	{
		if (DryRun != earlier.DryRun || Outcome != earlier.Outcome || (Omitted != 0 && Omitted != earlier.Omitted))
		{
			return false;
		}
		if (!DryRun && Merged + Rebuilt + Split + Released > 0)
		{
			return false;
		}
		HashSet<(string, string, string)> known = earlier.Lines.Select(l => (l.Kind, l.Title, l.Text)).ToHashSet();
		HashSet<(string, string, string)> mine = Lines.Select(l => (l.Kind, l.Title, l.Text)).ToHashSet();
		// A dry run is a preview of the next live run, so a shorter list is news too.
		if (DryRun)
		{
			return known.SetEquals(mine) && (Merged, Rebuilt, Split, Released, Errors, Omitted) == (earlier.Merged, earlier.Rebuilt, earlier.Split, earlier.Released, earlier.Errors, earlier.Omitted);
		}
		// An error that is gone is news as well.
		return Errors == earlier.Errors && mine.IsSubsetOf(known);
	}

	// Takes up to this many lines off the end and returns how many went.
	public int Shorten(int count, bool onlyKept)
	{
		int gone = 0;
		for (int i = Lines.Count - 1; i >= 0 && gone < count; i--)
		{
			if (!onlyKept || Lines[i].Kind == RunLine.Kept)
			{
				Lines.RemoveAt(i);
				gone++;
			}
		}
		Omitted += gone;
		return gone;
	}

	public RunRecord Copy()
	{
		RunRecord r = (RunRecord)MemberwiseClone();
		r.Lines = Lines.ToList();
		return r;
	}
}

public class RunLine
{
	public const string Merged = "merged";

	public const string Rebuilt = "rebuilt";

	public const string Split = "split";

	public const string Released = "released";

	public const string Kept = "kept";

	public const string Failed = "failed";

	public string Kind { get; set; } = Kept;

	public string Title { get; set; } = string.Empty;

	public string Text { get; set; } = string.Empty;
}
