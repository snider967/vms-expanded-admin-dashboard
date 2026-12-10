# VMS Admin Ext. Dash.

Administrator dashboard for Jellyfin Server **12.4.0** and Jellyfin Web from the same release. The build targets .NET 10.

The Overview shows timestamped trends for playback starts, sign-ins, indexed additions, and free space. Live stream counts and playback methods refresh while the Overview is visible. The Media & usage, Logs, Imports, Notifications, and Settings tabs retain the detailed checks. Jellyfin stores successful capacity and mount checks and the scheduled charts. Most other manual checks return after navigation in the same administrator browser tab. Raw log excerpts are fetched on demand. The shareable snapshot omits user and device names, titles, paths, and raw log excerpts.

Four Jellyfin tasks support independent schedules. The Diagnostic Scan samples media storage and checks recent Jellyfin and FFmpeg errors. The new movies and TV task scans library additions for Discord alerts. **Update visual dash** refreshes the Overview charts from retained Jellyfin activity, indexed movie and episode creation dates, and saved storage measurements. A separately hosted HTTPS monitor can send Discord outage and recovery notifications. Notifications shows webhook readiness, delivery history, queued media alerts, and low-storage and mount incidents.

In **Overview → Playback troubleshooting**, **Check recent transcodes** summarizes the four latest FFmpeg logs. Expand a log to see recorded position, frame count, frame rate, encoding speed, dropped frames, and any matching error lines. **Read raw log tail** fetches up to 96 KiB from the end of the selected file. Raw output is only displayed in the current page.

## Release status

**0.8.1.1** limits the load Media Management puts on your services. The Downloads view reuses a qBittorrent session for 10 minutes, and after a rejected login it stops trying for 30 minutes, so a changed password can never trigger qBittorrent's failed-login ban. The Overview's automatic refresh reuses downloads data up to 5 minutes old instead of re-reading the queues every minute. Seerr titles are looked up four at a time. It also fixes some wording: ages under an hour show in minutes, a service waiting for its first check is amber rather than red, Overview messages tell "not configured" apart from "could not be read", service cards show a Details hint, and stream counts use the right singular or plural. **0.8.1.0** redesigns Media Management to match the rest of the dashboard and adds it to the Overview. While it is enabled, the Overview shows a Media pipeline section: services working, downloads with problems, downloads needing attention and pending requests, each service's status and key numbers, and a chart of downloads by stage. The Media Management tab loads everything when it opens. It has the same stat tiles, service cards with status pills, and a Downloads list with a stage chart, show/service/sort filters, severity markers, torrent progress bars and collapsible episode ranges (the first 100 matches are shown). Requests and Local helper jobs use the same lists and charts, and all buttons use Jellyfin's style. A second action started while one is running now says so, and a stalled qBittorrent reads 0 B/s instead of 1 KiB/s. **0.8.0.1** fixes issues found on the first live install: collapsed service cards now say when credentials are rejected; long release names wrap on phones instead of being cut off; saving a key with polling left off says so; pasted API keys and usernames are trimmed; and the Notifications webhook hint no longer reads like a missing setting. **0.8.0.0** adds optional Media Management: monitoring for Sonarr, Radarr, Bazarr, Prowlarr, Seerr, qBittorrent and Gluetun, a Downloads view with episode ranges, media alerts with recovery notices, guarded actions (search, recheck, resume, import retry, Seerr approve/decline) and local helper status. Everything is off until an administrator turns it on. **0.7.0.0** adds the daily Discord health digest, actionable diagnostic alerts, and administrator incident history. **0.6.2.0** introduced complete event history across the Overview ranges and a separate storage range selector. See [GitHub Releases](https://github.com/snider967/vms-expanded-admin-dashboard/releases) for packages.

## Media Management in v0.8.0.0

Open **Settings → Media Management** to opt in to read-only monitoring. Enable only the services you want to monitor. Each service has its own URL prefix, credentials, polling interval and request timeout. Spaces or line breaks around a pasted API key, token or username are removed when it is saved. Passwords are kept exactly as typed. A service is checked only after **Enable polling for this service** is ticked and saved. Remote public endpoints require HTTPS. The **Media Management** tab shows cached observations and their freshness, and **Test saved connection** performs an explicit read-only retest.

Existing diagnostic and notification settings continue to use their established configuration. A pre-existing Sonarr or Radarr connection is separate from the optional pipeline settings.

**Turning features on and off.** Every part of Media Management is optional, so servers with a different acquisition stack, or none, are unaffected:
- **Enable Media Management** is the main switch. While it is off, the tab is hidden, nothing is polled, and no service is contacted by views, actions, alerts or the digest.
- Each **service** is enabled separately. Configure only the ones you run; the rest stay off.
- **Media alerts and digest section** (on by default once Media Management is on) controls the Discord alerts and the digest's Media section. Turning it off stops the scan and digest from reading the services.
- **Local helper jobs** (off by default) shows the status of helper scripts that only some servers run (SRT coverage audit and helper status files). While it is off, no helper file is read.
- **Guarded actions** are each off until enabled in **Guarded actions**.

All Media Management routes require a signed-in Jellyfin administrator (`RequiresElevation` plus a user session; API keys are refused). They work from any browser or network the administrator signs in from. Service addresses are resolved by the Jellyfin server, not by the browser.

**Known limitation:** the older **Sonarr and Radarr** API-key fields under Plugin settings (the 0.7 Queue panel) still read `127.0.0.1:8989` and `127.0.0.1:7878` on the Jellyfin server. If your Arr services run elsewhere, leave those fields blank and use Media Management, which takes any URL.


### Downloads (pipeline view)

**Media Management → Downloads → Check downloads** reads the Sonarr and Radarr queues and groups queue rows by download, so a season pack with one row per episode appears once. Each download shows its stage: waiting (delay profile or client), downloading, fetching metadata, stalled, files missing in qBittorrent, importing, import needs attention, failed or warning. Problems are listed first, then downloads that need attention. Use **Show**, **Service** and **Sort** to filter the list; healthy downloads are hidden unless **Show → All** is chosen. When qBittorrent is configured, its state, progress, speed and seeds are added by torrent hash. Sonarr downloads have an expandable **Episodes** list with compact ranges, such as `S01E01–E12, S02E03`, plus absolute numbers when every episode has one. The episode data comes in the same queue request (`includeEpisode`), so it needs no extra lookups, and episode titles are not kept. The view reads up to 2,000 queue rows per service, says when a queue was truncated, and is cached for a minute. Forced refreshes are spaced at least 15 seconds apart. It is built on request, kept only in memory and administrator-only, and is not part of the shareable snapshot. Requests are GET-only, apart from the qBittorrent login.

### Media alerts and digest

When Media Management is enabled, the Diagnostic Scan also checks Media Management and sends these to the diagnostics webhook, each at most once every 12 hours:
- a service that rejected its saved credentials
- a service with no usable data for 30 minutes
- Prowlarr indexers temporarily disabled after failures (from an observation less than 2 hours old)
- Prowlarr indexers averaging 30 seconds or more per query over the last day (from an observation less than 2 hours old)
- downloads that have had problems for more than a day, with a count per stage

**Existing backlog.** The first scan that reads a download queue records the downloads that already have problems as known, and does not alert on them. This happens when alerting starts, and again whenever Media Management or the webhook is turned off and on. Only downloads that get stuck later raise an alert. A known download that leaves the queue or stops having problems is forgotten, so if it fails again it counts as new. A truncated queue read never forgets anything.

**Recoveries.** Once an alert has been delivered, the scan announces once when it clears: the service accepts its credentials or returns usable data again, no indexers are disabled or slow, or no downloads are stuck. A recovery needs positive evidence. For downloads that means a complete read of every queue; for Prowlarr it means data less than 2 hours old. A missing read never counts as a recovery. After a recovery, the same problem alerts straight away instead of waiting out the 12-hour repeat interval. If a service is removed from Media Management, its open alerts are dropped without a notice.

The daily digest gains a Media section with each service's state and the download counts. It reads the services only when a digest is actually due. Discord messages contain service names and counts only, never release titles, Arr status text, URLs or credentials. The scan and digest reuse the Downloads view's one-minute cache. If Media Management cannot be read, they continue without it.

### Guarded actions

Media Management's first write capability. Every action is off by default. Enable them in **Settings → Media Management → Guarded actions**:
- **Search again**: Sonarr `EpisodeSearch` or Radarr `MoviesSearch` for the episodes or movie in a download
- **Recheck torrent**: qBittorrent recheck
- **Resume torrent**: qBittorrent `start`, falling back to `resume` on 4.x
- **Retry import**: for a download whose import is blocked, asks Sonarr/Radarr which files they found (`manualimport`). It then sends a `ManualImport` command for only the files they accept with **no rejection** and a complete series/episode or movie match. It uses `importMode: copy`, which becomes a hardlink when that is enabled, so the torrent keeps seeding. Rejections are never overridden and matches are never chosen here. If nothing qualifies, the button explains that the download needs Manual Import in Sonarr/Radarr.
- **Approve request** / **Decline request**: Seerr `POST /request/{id}/approve|decline`, offered only for requests that are still pending when previewed

Enabled download actions appear as buttons on matching downloads in **Downloads**. Approve/Decline appear in the **Requests** card. That card lists up to 20 pending Seerr requests, oldest first, with title, year, seasons, 4K and the requester's display name. Titles are looked up through Seerr and cached in memory. Every action works the same way:
- It targets only a download currently listed in the pipeline, or a Seerr request that is still pending.
- The server returns a preview of exactly what will be sent and a single-use token that expires after 2 minutes. The token is tied to the administrator who requested it.
- The page asks for confirmation before sending.
- Actions run one at a time, at most 10 per minute.
- Each action is written to a private audit log (latest 200 entries, see **Show recent actions**) *before* anything is sent. If the audit log cannot be written, the action is refused.
- Changing the action settings cancels outstanding previews.

No action deletes, removes or blocklists anything.

### Local helper jobs

**Media Management → Local helper jobs → Read helper status** summarizes the server's own SRT coverage audit, which `jellyfin-srt-audit.service` writes to `/var/lib/jellyfin-srt-audit/coverage.json`. Set `RAD_SRT_COVERAGE_PATH` to an absolute path to read a different file. The summary shows files discovered, how many have an external or embedded SRT candidate, the audit's status counts, and when it ran. It is marked stale after 13 hours. The file is streamed and its per-file records are skipped, so no paths or titles are returned. It is re-read only when the file changes. When readable, the daily digest adds one Subtitles line.

The other helpers (config backup, SRT acquisition, qBittorrent queue rotation, container watchdog) are shown from small status files they write to `/var/lib/vms-helper-status/<helper>.json`, or the directory in `RAD_HELPER_STATUS_DIR`. The files are world-readable and hold counts and codes only:

```json
{"schema":1,"helper":"config-backup","updated_at":"2026-12-09T04:31:00-04:00","outcome":"ok",
 "last_success_at":"2026-12-09T04:31:00-04:00","expected_interval_minutes":1440,"code":null,"counts":{"archives":7}}
```

Only these four helper names are read. A file is refused if it is over 16 KiB, has an unknown schema or outcome, or names a different helper. Counts are limited to 16 non-negative integers with simple keys. A helper is marked stale after two missed intervals (at least 15 minutes) or when its timestamp is in the future. The plugin never runs the helpers. Until the helpers write these files, each shows "status files not set up yet". When any are readable, the daily digest adds one Helpers line.

### Live read-only validation

To check the adapters against real services without installing the plugin, export `RAD_LIVE_<SERVICE>_URL` and `RAD_LIVE_<SERVICE>_KEY` (and `RAD_LIVE_<SERVICE>_USER` for qBittorrent or Gluetun Basic authentication) for the services to check, where `<SERVICE>` is `SONARR`, `RADARR`, `BAZARR`, `PROWLARR`, `SEERR`, `QBITTORRENT` or `GLUETUN`. Then run `dotnet run --project tests/Trends.csproj -c Release -- --live`. Services without variables are skipped. Requests are GET-only, except the qBittorrent login, which runs only when its credentials are supplied. The output lists statuses, versions and counts. It never includes credentials, URLs or response bodies. The exit code is 1 if a configured service fails to authenticate. Add `--pipeline` to read the Sonarr and Radarr queues instead and print download counts by stage, severity and age, without release titles.

Versions whose capabilities all read successfully in live validation are reported as **Tested**: Sonarr 4.0, Radarr 6.4, Bazarr 1.6 and Prowlarr 2.5. Other versions that respond correctly are reported as compatible responses.

## Build and use in staging

With a .NET 10 SDK, Python 3 and NuGet access, run from this directory:

```bash
python3 Scripts/build-release.py --out dist
```

To generate a catalog manifest, also pass `--archive-url` with the final HTTPS URL of the generated release ZIP. Host the generated ZIP and the manifest over HTTPS. Use **Dashboard → Plugins → Repositories** to add the manifest, then install from the catalog on a staging server. Jellyfin requires a restart to load the plugin. An installation zip contains the compiled plugin DLL at the root. The source archive has a project directory and cannot be used in the catalog.

After restart, open **Dashboard → VMS Admin Ext. Dash.** or the installed plugin's configuration page.

## Schedules and Discord

Open **Dashboard → Scheduled Tasks → VMS Admin Ext. Dash.** to run each task manually or set its trigger. New installs start with no triggers. Run the Diagnostic Scan to collect storage readings, then run **Update visual dash**. The event charts count retained records across a rolling 24 hours or the latest 7, 30, or 90 UTC calendar dates, including the current date through the snapshot time. Free Space and Runway has its own 7-, 30-, and 90-day selector and defaults to 7 days. An earlier chart snapshot remains available until the refresh succeeds.

On Linux, enter the diagnostics and media HTTPS Discord webhook URLs in **Settings → Plugin settings**. Both accept a standard webhook on `discord.com`. Use Notifications to check readiness and delivery. The diagnostic task alerts on low free space, unavailable mounts, recognized serious server log failures, multiple distinct FFmpeg failure signals within an hour, and repeated observed media or visual task failures. Each alert category has a 12-hour repeat interval. Storage and mount recoveries appear in the incident history and daily digest. The first successful media check establishes a baseline. Later checks collect the complete scan window before sending one heading with the total. Longer title lists continue in additional Discord messages. Delivery resumes from its saved checkpoint after a retry or restart. Library dates follow Jellyfin's indexing configuration. Confirmed downloader completion requires Arr or downloader history.

To opt into the digest, open **Dashboard → Scheduled Tasks → VMS daily health digest** and add a daily trigger. It sends to the diagnostics webhook at most once per UTC day after a successful delivery. Rerun the task to retry a failed delivery, or run it manually to preview the first message in Discord. The digest includes recent incident activity, task outcomes, free space and runway when samples support it. An older reading is marked stale. The first digest runs even when there are no recorded incidents.

On other platforms, or to manage secrets outside the UI, provide `RAD_DIAGNOSTICS_DISCORD_WEBHOOK` and `RAD_MEDIA_DISCORD_WEBHOOK` in Jellyfin's private service environment. Existing environment values take precedence. VMS stores web-entered credentials in a service-owner-only Linux file with mode `0600`. Include that file only in protected backups. The dashboard reports whether a value is set and never returns the credential.

For downtime, put `Scripts/monitor.py` on an always-on machine outside the Jellyfin host. Provide `RAD_HEALTH_URL` with the externally reachable HTTPS Jellyfin `/health` URL and `RAD_UPTIME_DISCORD_WEBHOOK` with its webhook. Schedule one invocation every one or two minutes using the monitor machine's scheduler and a private configuration:

```bash
python3 /path/to/monitor.py --state /private/path/uptime.json
```

Three failed checks trigger an outage alert by default. A healthy response triggers recovery. This check detects unreachability from that machine. To determine whether the cause was a Jellyfin process crash, reverse proxy failure, or home network outage, compare the alert time with host and proxy logs.

Seerr has a built-in **Settings → Notifications → Discord** agent. Use the pending-request notification type for items awaiting approval. Its settings are independent of Jellyfin.

## Optional import and branch diagnostics

Enter Sonarr and Radarr API keys in Settings on Linux, or set `RAD_SONARR_API_KEY` and `RAD_RADARR_API_KEY` in the private Jellyfin service environment. VMS issues read-only queue and history GET requests to Sonarr on `127.0.0.1:8989` and Radarr on `127.0.0.1:7878`. The upstream keys may grant broader rights and should stay private on the host. Both services must share Jellyfin's network namespace and use their default ports and base paths.

**Check import history** reads up to 20 recent grab, import, failure, and ignored-download events per service. Imported paths are compared by exact match against up to 120 recently indexed Jellyfin movies and episodes. If the file falls outside that sample or the services use different paths, VMS shows that it could not confirm a match. Grab events indicate release selection. Arr import events have their own timestamps, and exact downloader completion times are still unavailable.

Enter expected branch mount points in Settings as a colon-separated list, or set `RAD_MEDIA_BRANCHES` in the service environment. For example, `/mnt/media5tb:/mnt/media10tb`. The branch view reads up to eight expected mount points, reports a missing mount even when its underlying directory still exists, and keeps branch numbers separate from union capacity. The diagnostic task can flag missing and recovered mounts when Discord is configured.

## GitHub Releases and Jellyfin updates

The catalog is the `manifest.json` asset attached to the latest published GitHub release. Add this URL in **Dashboard → Plugins → Repositories** after the first release is published.

```text
https://github.com/snider967/vms-expanded-admin-dashboard/releases/latest/download/manifest.json
```

Open **Catalog**, install **VMS Admin Ext. Dash.**, and restart Jellyfin when convenient. Jellyfin's **Update Plugins** scheduled task checks the configured feed for compatible versions.

To publish an update, increment both `AssemblyVersion` and `Version`, then push the source and a matching tag such as `v0.3.0.0`. You can also run **Publish Jellyfin plugin** from GitHub Actions. The workflow tests and builds the plugin, uploads a versioned ZIP and manifest to a draft release, then publishes it as latest. Earlier catalog entries remain available.

## Local checks

```bash
dotnet run --project tests/Trends.csproj -c Release
node --test tests/dashboard.test.cjs
python3 -m unittest discover -s tests -v
```
