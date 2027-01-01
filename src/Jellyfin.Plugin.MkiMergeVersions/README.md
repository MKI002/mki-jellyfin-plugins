<img src="logo.png?v=1.1.0" alt="MKI Merge Versions" width="100%">

# MKI Merge Versions

Two resolutions, one entry. If a movie exists as 1080p and 2160p in separate folders, this plugin links them into a single library item, and the version you choose (1080p or the highest resolution) becomes the primary version.

## Features

- **Safe matching.** Movies are grouped by TMDb ID, falling back to IMDb ID. Never by title and year. TV series are left untouched.
- **Respects permissions.** Versions are only linked when exactly the same users can see them (library access, parental controls, tags) and they share a production year, so merging never shows anyone a file they could not open before. Links that break this rule, for example after a library's access changed, are split again. Groups of more than eight versions are skipped as suspicious.
- **You pick the primary version.** Either the highest resolution (the default, usually 4K) or 1080p leads: it is the version that opens and plays first, and the version picker on the movie page still offers every version the user may play. With 1080p, the version closest to 1920 px across wins, measured as a ratio: a movie without a 1080p file uses 720p over 4K, but 4K over a DVD copy. Files Jellyfin has not measured yet never lead.
- **Existing merges follow.** With *Apply to existing merges* on (the default), each run rebuilds earlier merges whose primary version does not match the choice, so switching from the highest resolution to 1080p switches every merged movie on the next run. Played state and resume points are shared across versions, and favourites, ratings and likes are carried over to the new primary version. Versions Jellyfin links itself (several files in one movie folder) are left to Jellyfin.
- **Readable version names.** Jellyfin names versions after their files, so the picker can say `1080p][DV HDR10][Opus 7.1][AV1]-GROUP`. This plugin shows `1080p · DV HDR10 · Opus 7.1 · AV1` instead, in every app and for every movie with more than one version, including versions Jellyfin linked itself. A release group after the brackets only appears when it differs between the versions. The tag `PQ` is shown as `HDR`, which is what it means. Episodes keep Jellyfin's names, because the web client uses them to find the same version of the next episode. Only the displayed name changes, never the file, and it also applies during a dry run.
- **You choose who may play 4K.** The settings page lists every user with their picture and a check mark. Administrators start with 4K, everyone else without it, new users included. Users without a check mark do not see the 4K version in the version picker, and an app that asks for it gets the smaller version. Movies stay merged, nothing in the library or in Jellyfin's user settings changes, and a new check mark counts at once. This covers every video Jellyfin plays, so a movie or episode that exists only in 4K stays listed but does not play for them. 4K means wider than 2600 px. Limit: Jellyfin streams a file to anyone who knows its internal ID, even without a sign-in. The plugin no longer hands out that ID, but it cannot recognise a user in a request that carries none.
- **Runs on its own.** A scheduled task (*Library → Merge movie versions (MKI)*) runs at startup and every hour, and an extra run starts once the library has been quiet for five minutes after changes.
- **Dry run.** Log what would be merged without writing anything.

## Setup

1. Install from the plugin catalog and restart Jellyfin.
2. Open **Dashboard → Plugins → MKI Merge Versions**. Pick the primary version (1080p or highest resolution). Turn on the dry run first if you want to check the result in the Jellyfin log. Settings save as soon as you change them.
3. Click **Run now** or wait for the scheduled task.
