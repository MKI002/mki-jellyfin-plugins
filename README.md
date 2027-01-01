<p align="center">
  <a href="https://mki002.github.io/mki-jellyfin-plugins/">
    <img src="assets/banner.png" alt="MKI Plugins, a plugin repository for Jellyfin" width="100%">
  </a>
</p>

<p align="center">
  <a href="https://mki002.github.io/mki-jellyfin-plugins/"><b>Try the settings pages</b></a>
  &nbsp;·&nbsp; <a href="#install">Install</a>
  &nbsp;·&nbsp; <a href="#the-plugins">The plugins</a>
  &nbsp;·&nbsp; <a href="#before-you-install">Before you install</a>
  &nbsp;·&nbsp; <a href="docs/development.md">Development</a>
</p>

Eight plugins for [Jellyfin](https://jellyfin.org) 12, installed from one address. Each one fixes
a single thing Jellyfin leaves to you: a home screen without a banner, the same movie listed
twice, a second site for requests, a Continue Watching row that never empties, a 4K file
transcoded for a laptop, a browser that transcodes what the app would just play, passwords with no rules, and a sign-in page that shows nothing.

Each has a settings page with a live preview or a plain account of what it is about to change.

<p align="center">
  <img src="docs/readme/tour.webp" width="100%" alt="A walk through three settings pages: the banner preview of Media Hero changing its layout, the sign-in showcase switching style, and the device list of Screen Fit.">
</p>

<sub>The real settings pages, running in a browser without a server. Every title, user and device on this page is made-up example data; the same pages are <a href="https://mki002.github.io/mki-jellyfin-plugins/">open to click through</a>.</sub>

## Install

1. In Jellyfin, open **Dashboard → Plugins → Repositories** (on older layouts: **Catalog → ⚙ Settings**).
2. Add a repository with the name `MKI Plugins` and this address:
   ```
   https://raw.githubusercontent.com/MKI002/mki-jellyfin-plugins/main/manifest.json
   ```
3. Open the **Catalog**, pick a plugin and click **Install**.
4. Restart Jellyfin, then open the plugin's settings page under **Dashboard → Plugins**.

New versions show up in the catalog by themselves.

## The plugins

### A hero banner on the home screen

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.MediaHero"><img src="src/Jellyfin.Plugin.MediaHero/logo.png?v=1.1.0" alt="MKI Media Hero" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.MediaHero">MKI Media Hero</a></b><br>
      Jellyfin's home screen starts with rows of small posters. Media Hero puts a full-width banner above them that rotates through what is new, what is rated best and, if you use Seerr, what is trending and already in your library.
    </td>
  </tr>
</table>

The list is built on the server, once for each person: only what they are allowed to see, their favourites, what they have not watched. You decide how many titles each library gets and filter by title, genre, tag or rating. The settings page draws the banner with the plugin's own code, so what you see while you drag a slider is what lands on the home screen.

![The live preview on the settings page: the banner showing one title, next to the list built for this user](docs/readme/mediahero.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/mediahero.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.MediaHero#readme">Everything it does</a></sub>

### A sign-in page that shows off your library

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.MkiLoginShowcase"><img src="src/Jellyfin.Plugin.MkiLoginShowcase/logo.png?v=1.0.0" alt="MKI Login Showcase" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.MkiLoginShowcase">MKI Login Showcase</a></b><br>
      The first thing a guest sees of your server is a grey form. Login Showcase puts your library's artwork behind it, in one of four animated styles, with the form on a glass card.
    </td>
  </tr>
</table>

Because this page is open to anyone who knows the address, it sends pictures and nothing else: no item ids, no file paths, no library names, and no title names or counts unless you switch them on. You tick the libraries it may use and set the highest age rating. It has calm and still modes for TVs left on the sign-in page.

![The four styles: Poster Wall, Backdrop Spotlight, Neon Horizon and Flip Mosaic](docs/readme/loginshowcase.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/loginshowcase.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.MkiLoginShowcase#readme">Everything it does</a></sub>

### One entry per movie

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.MkiMergeVersions"><img src="src/Jellyfin.Plugin.MkiMergeVersions/logo.png?v=1.1.0" alt="MKI Merge Versions" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.MkiMergeVersions">MKI Merge Versions</a></b><br>
      If you keep a movie in 4K and in 1080p, Jellyfin shows it twice. Merge Versions turns the two files into one library entry with a version picker.
    </td>
  </tr>
</table>

Movies are matched by their TMDb ID, with IMDb as a fallback, and never by title, so a remake does not get merged into the original. You choose which version plays first: the highest resolution or the one closest to 1080p. It runs on a schedule and five minutes after the library has gone quiet, and a dry run writes what it would do to the log without changing anything. TV series are never merged. The version picker shows readable names such as `1080p · DV HDR10 · AV1` instead of raw file name tags.

![How a merge works, with the options: live or dry run, and which version leads](docs/readme/mergeversions.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/mergeversions.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.MkiMergeVersions#readme">Everything it does</a></sub>

### The right version for the screen

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.MkiScreenFit"><img src="src/Jellyfin.Plugin.MkiScreenFit/logo.png?v=1.0.0" alt="MKI Screen Fit" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.MkiScreenFit">MKI Screen Fit</a></b><br>
      Start a merged movie on a laptop and Jellyfin plays the 4K file, often transcoding it down for a screen that cannot show it. Screen Fit plays the Full HD file there, and keeps 4K for the screens that can use it.
    </td>
  </tr>
</table>

It only switches when both files are the same cut and the Full HD one has the audio and subtitle language you chose, and never when someone picked a version by hand. As a second, separate switch, a video Jellyfin has to transcode anyway is encoded only as large as the screen: a quarter of the pixels on a Full HD laptop. Browsers and apps built on the web client measure their screen themselves. For TV apps you set it per device. Bitrate limits and throttling stay as Jellyfin decides.

![The device list: the screen each device reported and what happens there](docs/readme/screenfit.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/screenfit.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.MkiScreenFit#readme">Everything it does</a></sub>

### A nudge to the app, only when it helps

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.MkiAppHint"><img src="src/Jellyfin.Plugin.MkiAppHint/logo.png?v=1.0.0" alt="MKI App Hint" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.MkiAppHint">MKI App Hint</a></b><br>
      Many videos transcode only because someone watches in a browser. App Hint tells them that the app would play this one in original quality, with a button to the right app for their device.
    </td>
  </tr>
</table>

Before it says anything, Jellyfin plans the same file for that app, and phones are asked whether they have a decoder for it. If the app would transcode too, if a lower quality was picked, or if someone is on a TV or already in an app, nothing shows. It is a small card in the corner of the player, at most once a week per person, and "Don't show again" means it.

![The hint's settings and a live preview of the card in the player](docs/readme/apphint.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/apphint.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.MkiAppHint#readme">Everything it does</a></sub>

### Seerr without leaving Jellyfin

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.SeerrBridge"><img src="src/Jellyfin.Plugin.SeerrBridge/logo.png?v=1.1.0" alt="MKI Seerr Bridge" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.SeerrBridge">MKI Seerr Bridge</a></b><br>
      Asking for a movie usually means opening a second site with a second login. Seerr Bridge adds a Requests button to Jellyfin's header and side menu and opens Seerr inside Jellyfin.
    </td>
  </tr>
</table>

Search for something your library does not have and Seerr's suggestions appear under Jellyfin's own results, with a button to request it. The request is made in that person's own Seerr account, with their quotas and approval rules, matched by Jellyfin user ID and never by name. Optionally people are signed in to Seerr with their Jellyfin account. The API key stays on the server.

![The Requests button settings, with a sketch of where it lands in Jellyfin's header and side menu](docs/readme/seerrbridge.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/seerrbridge.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.SeerrBridge#readme">Everything it does</a></sub>

### A Continue Watching row you can tidy

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.MkiContinueWatching"><img src="src/Jellyfin.Plugin.MkiContinueWatching/logo.png?v=1.0.0" alt="MKI Continue Watching Cleanup" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.MkiContinueWatching">MKI Continue Watching Cleanup</a></b><br>
      The pilot you gave up on after ten minutes stays in Continue Watching for good. This plugin adds a Remove button to every card, with Undo.
    </td>
  </tr>
</table>

It can also clear, once a day, what each person has not played for a set number of days. Removing only forgets the position to resume from. Files, watched marks, play counts, favourites and ratings are never touched, and every removal or cleanup run can be undone for 30 days.

![The Remove button on a computer and on a phone, and the daily cleanup with what the next run would clear](docs/readme/continuewatching.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/continuewatching.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.MkiContinueWatching#readme">Everything it does</a></sub>

### Password rules that hold on every device

<table>
  <tr>
    <td width="300" valign="top">
      <a href="src/Jellyfin.Plugin.MkiPasswordPolicy"><img src="src/Jellyfin.Plugin.MkiPasswordPolicy/logo.png?v=1.0.0" alt="MKI Password Policy" width="300"></a>
    </td>
    <td valign="top">
      <b><a href="src/Jellyfin.Plugin.MkiPasswordPolicy">MKI Password Policy</a></b><br>
      Jellyfin accepts any password, including none. Password Policy checks new passwords on the server, so the rules apply in every app and not only in the browser.
    </td>
  </tr>
</table>

Pick one of the ready-made profiles or build your own, for everyone or per user. An administrator can require a new password from one person or from all, at once or with a few days' notice. After the deadline that account cannot sign in on any device until the password is set. Accounts without a password are locked until they get a temporary one. Nothing changes for anyone until you assign a profile or ask for a new password, and no password is ever stored or logged.

![The ready-made profiles side by side, from no rules to passphrase](docs/readme/passwordpolicy.png)

<sub><a href="https://mki002.github.io/mki-jellyfin-plugins/passwordpolicy.html">Try its settings page</a> · <a href="src/Jellyfin.Plugin.MkiPasswordPolicy#readme">Everything it does</a></sub>

## Before you install

- **Jellyfin 12 only** (plugin ABI `12.0.0.0`). Older servers do not list the plugins.
- **Seven of the eight add a small script to the Jellyfin web client** by writing to its
  `index.html`; only Merge Versions does not. The Jellyfin process needs write access to the web
  folder for that. The official Docker image has it. Continue Watching Cleanup, Screen Fit,
  Login Showcase and App Hint add their script only while they are, or one of their parts is, switched on. Password Policy
  always adds its script: its sign-in dialog and popups switch on only while a profile is
  assigned or a password change is pending, and otherwise it adds nothing but the
  administrator's shortcut on user pages. Uninstalling removes it.
- **What shows in the web client shows in apps built on it**: browsers, the desktop app, the
  phone apps. Apps with their own interface (Android TV, Swiftfin, Findroid, Roku) do not get
  the banner, the Remove button or the sign-in showcase. App Hint is the exception: it shows only
  in a real browser, never in an app. What happens on the server works for
  every app: merged versions, password rules, the daily cleanup, and Screen Fit with a setting
  per device.
- **Seerr Bridge**, and the trending source of Media Hero, need a running
  [Seerr](https://github.com/seerr-team/seerr) and its API key.
- **English only.** The settings pages and everything the plugins show are in English.
- Installing a plugin by hand, without the repository: see
  [`docs/development.md`](docs/development.md#building-from-source).

## How they are made

All eight settings pages share one design kit, save every change by themselves with an undo, and
are published as clickable demos built from the same files Jellyfin loads. Every update goes
through the checks in [`RELEASING.md`](RELEASING.md) before it is released: a security review
against a written list, a personal-data scan, a version and changelog check. CI enforces what a
script can check.

Building from source, the design kit, the demo site, releasing a version and a map of the
repository are in [`docs/development.md`](docs/development.md).

## License

Copyright © 2026 MKI002. Licensed under the [GNU GPL-3.0](LICENSE). Jellyfin itself is GPL
licensed, and plugins build against its libraries.
