<img src="logo.png?v=1.0.1" alt="MKI App Hint" width="100%">

# MKI App Hint

Many videos transcode only because someone watches in a browser: it cannot play the codec, the HDR or the subtitles, while the Jellyfin app on the same device could. This plugin says so, with a button that gets the right app. It stays quiet whenever installing an app would change nothing.

## Features

- **Only when the app would help.** When a browser transcodes, the plugin lets Jellyfin plan the same file, with the same audio and subtitle track, for the app on that device. The hint shows only if the picture would not be transcoded there.
- **Asks the device.** Phones and tablets play what their chip can decode. On Android, and for AV1 on iPhones and iPads, the browser is asked whether the device has a hardware decoder for this very file. Without a clear yes there is no hint.
- **The right app for the device.** Windows, Mac and Linux get Jellyfin's desktop app, Android gets the Jellyfin app. iPhones and iPads get [Swiftfin](https://github.com/jellyfin/Swiftfin), because the app called Jellyfin Mobile plays with the same engine as Safari and would transcode just the same.
- **One click instead of a file list.** On Windows and Mac, **Get the app** starts the download of the right installer, always the newest stable release. Where a Mac's browser does not say which chip it has, the card asks. Linux, Android, iPhones and iPads get their store page.
- **Then it says what to do.** The next steps show large in the middle: open the file, enter this address (ready to copy), sign in as you do here. They stay until someone closes them, also after a trip to the app store or a reload.
- **A small card, not a dialog.** Until someone presses the button, it sits in the corner of the player, never pauses or covers the video, and leaves after 20 seconds.
- **As often as you like.** Every time, once per video, or at most once in a number of days (7 to begin with), per person and on all their browsers together. Never again after **Don't show again**.
- **Shows its reasoning.** The settings page has a live preview, lists who saw the hint and what they did, and says for the last 50 playbacks why it showed or stayed quiet.
- **Starts switched off.** After installing, nothing changes, not even the web client, until an administrator turns it on. **Only admins** lets you try it before anyone else sees it.

## When it stays quiet

| Situation | Why |
|---|---|
| Someone already uses an app | The card belongs to the browser version only. Apps built on the web client are recognised and left alone. |
| TVs, sticks, consoles and Chromebooks | There is often no better app, and their browsers say nothing reliable about what an app could play. |
| The app would transcode too | For example styled (ASS) subtitles on Android, which are burned in there as well. |
| The device has no decoder for the file | An app cannot change that. |
| A lower quality was picked, or a bitrate limit applies | That is about the connection, not about the player. |
| Only the audio or the container is converted | It costs the server next to nothing, and the picture is the original. |
| Live TV, or anything unclear | No hint is better than a wrong one. |

## Setup

1. Install from the plugin catalog and restart Jellyfin.
2. Open **Dashboard → Plugins → MKI App Hint**.
3. Choose **Only admins**, reload Jellyfin in a browser, and play something the browser has to transcode. Under **Recent checks** you see what the plugin decided.
4. Choose **Everyone** when you like it. Browsers that are open pick it up after a reload.

The text can be replaced with your own, for example in your users' language. `{app}` becomes the name of the app. The buttons are in English.

## Notes

- The web client script is written to Jellyfin's `index.html` only while the hint is on, and taken out again when it is off or the plugin is uninstalled.
- It is part of the web client, so it reaches every browser that plays from this server, and a browser that was already open needs one reload. An iPhone's own full screen and picture-in-picture cover web pages; the card then waits until the video is back in the page.
- Jellyfin's built-in messages are not used because they cannot hold a button: a toast is plain text for about three seconds, and the other kind is a dialog over the video.
- The browser sends which kind of device it is and, if asked, whether it has a decoder for the file. Who is watching, and what, comes from the sign-in on the server. Nothing about them leaves your server. At most once a day the server asks GitHub for the newest desktop app, and links to GitHub, Flathub, Google Play and the App Store are only opened when someone presses the button.
- The desktop app is not signed by its makers. Windows and macOS may warn when it is opened; the steps say which button to press.
- When and how often each person saw the hint is kept in the plugin's configuration folder, with **Once per video** also for which videos. The recent checks are kept in memory only.
- What an app can play is judged from the apps' own published code and default settings. Someone who changed an app's player settings may see a different result.
