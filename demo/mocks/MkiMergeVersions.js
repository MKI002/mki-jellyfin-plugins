/* Example data for the MKI Merge Versions demo: the plugin's three settings and its scheduled task. */
(function () {
  'use strict';
  var ID = 'b8e2f3a1-6c47-4d59-9f0e-7a1c2d3e4b5f', HOUR = 36e5, RUN_MS = 7000;
  MkiDemo.plugin(ID, { DryRun: false, FixPrimaryOrder: true, PrimaryResolution: 'Highest' });

  var started = Date.now() - 22 * 60000;
  var task = {
    Name: 'Merge movie versions (MKI)', Key: 'MkiMergeVersionsMovies', Id: '3f1c9a7e-5b2d-4c8e-9a6f-1b3d5c7e9a2b',
    Category: 'Library', Description: 'Merges movies that exist in several resolutions into one entry.',
    State: 'Idle', CurrentProgressPercentage: null, IsHidden: false,
    LastExecutionResult: { StartTimeUtc: new Date(started).toISOString(), EndTimeUtc: new Date(started + 2400).toISOString(), Status: 'Completed', Name: 'Merge movie versions (MKI)', Key: 'MkiMergeVersionsMovies', Id: '3f1c9a7e-5b2d-4c8e-9a6f-1b3d5c7e9a2b' },
    Triggers: [{ Type: 'StartupTrigger' }, { Type: 'IntervalTrigger', IntervalTicks: HOUR * 1e4 }]
  };
  var run = null, runs = [];

  var MOVIES = [['The Last Lighthouse (2021)', 3840, 1920], ['Paper Moon Harbor (2018)', 3840, 1280], ['A Quiet Orbit (2023)', 1920, 1280], ['Northbound Express (2019)', 3840, 1920]];
  /* the primary version follows the saved choice: the widest file, or the one closest to 1920 px */
  function lead(m, hd) { return !hd ? m[1] : Math.abs(m[2] - 1920) < Math.abs(m[1] - 1920) ? m[2] : m[1]; }
  function px(n) { return n + ' px'; }
  function add(at, o) {
    runs.unshift({ At: new Date(at).toISOString(), DryRun: !!o.dry, AfterQuiet: !!o.quiet, Outcome: 'done', Movies: 1284, Merged: o.merged || 0, Rebuilt: o.rebuilt || 0, Split: 0, Released: 0, Errors: 0, Lines: o.lines, Omitted: 0, Repeats: o.repeats || 0, LastAt: o.last ? new Date(o.last).toISOString() : null });
  }
  function mergeLines(list, hd) {
    return list.map(function (m) { return { Kind: 'merged', Title: m[0], Text: px(m[1]) + ' + ' + px(m[2]) + '. ' + px(lead(m, hd)) + ' plays first.' }; });
  }
  var KEPT = { Kind: 'kept', Title: 'Harbor Lights', Text: 'The versions have different production years (or none), so those versions stay separate.' };
  /* like the plugin: a run with nothing new only counts on the entry before it; a dry run lists what it would do */
  function logRun(at, dry, hd) {
    if (dry && !(runs[0].DryRun && runs[0].Lines[0].Text === mergeLines(MOVIES, hd)[0].Text)) { add(at, { dry: true, merged: MOVIES.length, lines: mergeLines(MOVIES, hd) }); return; }
    if (!dry && runs[0].DryRun) { add(at, { merged: MOVIES.length, lines: mergeLines(MOVIES, hd) }); return; }
    runs[0].Repeats++; runs[0].LastAt = new Date(at).toISOString();
  }
  add(started - 52 * 24 * HOUR, { merged: 9, repeats: 640, last: started - 20 * 24 * HOUR, lines: mergeLines([['Glass Mountains (2016)', 3840, 1920], ['The Cartographer (2020)', 3840, 1920], ['Winter Arcade (2022)', 3840, 1280], ['Salt and Cedar (2017)', 1920, 1280], ['Evening Ferry (2015)', 3840, 1920], ['Little Comet (2024)', 3840, 1920], ['Copper Valley (2019)', 1920, 720], ['Second Spring (2021)', 3840, 1920]], false).concat([KEPT]) });
  runs[0].Merged = 8;
  add(started - 20 * 24 * HOUR, { rebuilt: 1, repeats: 431, last: started - 50 * HOUR, lines: [{ Kind: 'rebuilt', Title: 'Copper Valley (2019)', Text: '3840 px + 1920 px. 3840 px plays first instead of 1920 px.' }, KEPT] });
  add(started - 50 * HOUR, { quiet: true, merged: 4, repeats: 50, last: started, lines: mergeLines(MOVIES, false) });

  function tick() {
    if (!run) return;
    var done = Math.min(1, (Date.now() - run.at) / RUN_MS);
    if (task.State === 'Cancelling' || done >= 1) {
      var stopped = task.State === 'Cancelling';
      if (!stopped) logRun(Date.now(), MkiDemo.config(ID).DryRun === true, MkiDemo.config(ID).PrimaryResolution === 'FullHd');
      task.LastExecutionResult = { StartTimeUtc: new Date(run.at).toISOString(), EndTimeUtc: new Date().toISOString(), Status: stopped ? 'Cancelled' : 'Completed', Name: task.Name, Key: task.Key, Id: task.Id };
      task.State = 'Idle'; task.CurrentProgressPercentage = null; run = null;
    } else task.CurrentProgressPercentage = Math.round(done * 1000) / 10;
  }

  MkiDemo.route('GET', /^ScheduledTasks$/, function () { tick(); return [task]; });
  MkiDemo.route('GET', /^ScheduledTasks\/([\w-]+)$/, function (r) { tick(); if (r.match[1] !== task.Id) throw MkiDemo.fail(404); return task; });
  MkiDemo.route('POST', /^ScheduledTasks\/Running\/([\w-]+)$/, function () {
    if (!run) { run = { at: Date.now() }; task.State = 'Running'; task.CurrentProgressPercentage = 0; }
  });
  MkiDemo.route('DELETE', /^ScheduledTasks\/Running\/([\w-]+)$/, function () { if (run) task.State = 'Cancelling'; });
  MkiDemo.route('GET', /^MkiMergeVersions\/History$/, function () { tick(); return { Keep: 50, Runs: runs }; });
})();
