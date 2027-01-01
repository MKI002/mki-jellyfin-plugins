<img src="logo.png?v=1.0.0" alt="MKI 4K Access" width="100%">

# MKI 4K Access

Jellyfin lets you hide a library from someone, but not the 4K version of a movie. So keeping 4K for a few people, for example because the upload or the server cannot take more, usually means a second library and every movie twice. This plugin keeps one library: you check the people who may have 4K, and everyone else gets the smaller version of the same entry.

## Features

- **A control panel for people.** The settings page lists every user with their profile picture and a check mark. Administrators are checked from the start, everyone else is not. That includes users you add later. Each change saves itself, with Undo.
- **Holds in every app.** The 4K file is missing from the version picker, the version count, lists, search, playback and downloads, on TVs, phones and in browsers, because the server leaves it out of its answers.
- **One entry per movie.** With [MKI Merge Versions](../Jellyfin.Plugin.MkiMergeVersions) 1.6 or newer a movie stays one merged entry for everyone. People with 4K can pick both versions, the others find only theirs. Older versions of Merge Versions split such movies, and the settings page warns about that.
- **Nobody loses their place.** Someone who is halfway through the 4K file when it is hidden goes on at the same spot in the smaller one, if both have the same length. Finished movies stay watched.
- **New files are covered.** A new 4K file is restricted while Jellyfin adds it to the library. A check at startup and every six hours catches anything that was missed.
- **Starts switched off, and leaves nothing behind.** Nothing changes until an administrator turns on the restriction. Turning it off or uninstalling the plugin gives everyone 4K back.

## Setup

1. Install from the plugin catalog and restart Jellyfin. If you use MKI Merge Versions, update it to 1.6 or newer first.
2. Open **Dashboard → Plugins → MKI 4K Access**.
3. Check the people who may have 4K.
4. Look at **Only in 4K**: people without 4K will not see these titles at all.
5. Turn on **Restrict 4K to the people checked below**.

## How it works

The plugin puts the tag `MKI 4K Access` on every 4K file and adds that tag to the blocked tags of every user without 4K. Hiding is then done by Jellyfin's own parental control, so the rule also holds while the plugin is not running. Other tags and other blocked tags stay as they are, and `.nfo` files are not written. Leave the tag and the blocked tag alone: the plugin puts back what it finds changed.

A file counts as 4K when its picture is larger than 2560×1440. The name does not matter, except for a file Jellyfin has not measured yet: that one counts as 4K when its path contains `2160p`.

## Limits

- **Titles that exist only in 4K are hidden completely** from people without 4K. They are not transcoded to a smaller size instead.
- **A 4K and a smaller file in the same movie folder** are one entry that belongs to the 4K file when Jellyfin lists that one first. People without 4K then do not see the movie at all. The settings page lists such titles under **Only in 4K**. Keep the two files in separate folders and let MKI Merge Versions link them.
- **A new 4K file without `2160p` in its name** can show up for everyone for about a second while Jellyfin measures it.
- **A direct file address is not protected.** Jellyfin plays a hand-built stream address with a file's internal id without asking who is calling. That is true for every file on a Jellyfin server and for every parental control setting. The apps never show people without 4K that id.
- Music videos and home videos in 4K are covered as well. Trailers, extras and Live TV are not.
