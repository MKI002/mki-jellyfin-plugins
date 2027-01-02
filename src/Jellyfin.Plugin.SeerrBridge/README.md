<img src="logo.png?v=1.1.0" alt="MKI Seerr Bridge" width="100%">

# MKI Seerr Bridge

Brings [Seerr](https://github.com/seerr-team/seerr) (formerly Jellyseerr) into the Jellyfin web client, so users can discover and request media without leaving Jellyfin.

## Features

- **Menu button.** A Seerr button in the header, and in the side menu on phones and small windows. The Jellyfin app for Android shows the same web client, so the button is there too. Labelled "Requests" unless you set your own label.
- **Embedded view.** Seerr opens inside Jellyfin instead of in a new tab.
- **Search suggestions.** Seerr results appear below Jellyfin's own search results. Titles already in the library can be hidden, and users can request directly from the list.
- **Import status.** A title in the search results shows "Importing …" between the end of its download and the moment it is in the library, and changes by itself while the search page stays open. Seerr's own pages have no such status and keep showing "Requested" for that time.
- **Available without the wait.** When Jellyfin adds a movie or an episode, the plugin starts Seerr's "Recently Added" scan, so the request usually turns to available within half a minute instead of at Seerr's next scheduled scan. Several new titles share one scan. Can be turned off.
- **Requests under the right account.** Each request is made in the user's own Seerr account, matched by Jellyfin user ID, so per-user permissions, quotas, approval rules and request history keep working. A user whose account is not linked to Seerr yet is asked to sign in to Seerr once; nothing is requested under the administrator's account instead. Each user can send up to 30 requests per hour from the search results.
- **Single sign-on (optional).** Users signed in to Jellyfin are signed in to Seerr too. The plugin issues a one-time pass (valid for one minute, usable once, tied to the account), Seerr hands it back to Jellyfin, and Jellyfin confirms who it belongs to. Seerr never gets a password or a Jellyfin access token. Each Seerr sign-in belongs to one Jellyfin sign-in and ends with it: on signing out, a password change, a removed device, or a disabled or deleted account. Every time Requests opens, the plugin makes sure nobody else is still signed in to Seerr in that browser. If anything fails, Seerr shows its own sign-in form, and the failed attempt never counts as a wrong password in Jellyfin.
- **Legacy header bridge.** Jellyfin 12 only reads the `Authorization` header. Seerr and other older apps still send `X-Emby-Authorization` or `X-Emby-Token`, which makes sign-in fail with HTTP 400 and user sync stop with 401. The bridge fills in `Authorization` only when it is missing, with the same credentials, and only for a single well-formed token. It stays out of the way when Jellyfin's own legacy authorization setting is turned on.

## Setup

1. Install from the plugin catalog and restart Jellyfin.
2. Open **Dashboard → Plugins → MKI Seerr Bridge** and enter:
   - the **public URL** browsers use to reach Seerr,
   - the **server URL** Jellyfin uses to reach Seerr (leave empty if it is the same),
   - the Seerr **API key** (Seerr → Settings → General). Only administrators can read it on the settings page; it is never sent to regular users' browsers.
3. Click **Test connection**. Settings save as soon as you change them; reload the web client afterwards to see the menu button.

### Notes on sign-in

- Seerr's session cookie uses `SameSite=lax`. The embedded view keeps you signed in when Jellyfin and Seerr share a site (same host on different ports, or subdomains of one domain). On unrelated domains Seerr asks for a login every time.
- Single sign-on needs Jellyfin and Seerr on subdomains of a shared parent domain (for example `jellyfin.example.org` and `requests.example.org`). It does not work over bare IP addresses; Seerr shows its normal sign-in there.
- The browser only lets Jellyfin hand over the Seerr sign-in through a cookie for the shared parent domain. Other websites under that domain receive it too if the user visits them while Seerr is open in Jellyfin, or up to three minutes after. Only run sites you trust there.
- When a different Jellyfin user opens Requests in the same browser, a sign-in someone made on Seerr's own form is ended first. Where the plugin cannot make sure of that (the Jellyfin server cannot reach Seerr, or Seerr's CSRF protection is on and both are not on one domain), it asks the user once to look for themselves. This is remembered per Jellyfin address, so give everyone the same one.

### Plugin repository

The bridge also offers the MKI plugins installed on this server as a plugin repository at `/SeerrBridge/repository.json`, so other Jellyfin servers at home can install them from here. It answers only to devices in your local network (as set under Dashboard → Networking); from the internet nobody can list or download what is installed.
