# Social Extensions

A ChilloutVR MelonLoader mod by **Kneesox**, plus the small server it talks to (`https://socialext.kneesox.moe`).

- **Profile banners**: an image behind the left sidebar of the large-menu profile page (picture, name, pronouns, rank), fading out downwards.
- **Your choice of whose banners you see**: Nobody, Friends (default), Friends + people in your instance, or Everyone.
- **Friend status colours**: Ask / Select = green, All = cyan, DND = red (from the AutoAccept mod), **Away = yellow** after 10 minutes idle, offline = grey. Only **mutual friends** can read your status. The server enforces this, even against direct API calls.
- **Moderation**: every banner can be reported from the profile page. A web admin panel lets moderators review reports, remove images, ban users and more. Optional Discord notifications.
- **Safe by design**: no ModNetwork, players never connect to each other, your CVR AccessKey never leaves the game, and the menu only loads banner images from the Social Extensions server.

See [DESIGN.md](DESIGN.md) for how everything works and why.

**Download:** [latest release](https://github.com/ShiroBlank/CVRMods/releases/tag/SocialExtensions-v1.5.0). It has the mod (`SocialExtensions.dll`) and the server bundle (`socialext-server-x64.tar.gz`).

## Layout

| Folder | What |
|---|---|
| `Client/` | The MelonLoader mod (`SocialExtensions.dll`) |
| `Server/` | ASP.NET Core 8 + SQLite server, including the admin panel |
| `Server.Tests/` | Integration tests for the server (`dotnet test`) |
| `deploy/` | Release build script and the Debian/LXC installer |
| `dev/` | Local test server and seed data (development only) |

## For players

### Installing
Download `SocialExtensions.dll` from the [latest release](https://github.com/ShiroBlank/CVRMods/releases/tag/SocialExtensions-v1.5.0), put it in `ChilloutVR/Mods`, and start the game. The mod always connects to `https://socialext.kneesox.moe`. That address is built in, not a setting, so the mod can't be pointed at another server.

The first time you log in, the mod proves you own your account (see below). Then a one-time **welcome popup** explains the banner rules and tells you whether you can upload yet.

### Settings
In `UserData/MelonPreferences.cfg`, under `[SocialExtensions]`:

| Preference | Default | |
|---|---|---|
| `ShowDecorationsFrom` | `Friends` | Whose banners you see: `Nobody`, `Friends`, `FriendsAndInstance`, `Everyone`. Your own banner always shows. |
| `ShareInviteStatus` | `true` | Share your status (AutoAccept mode, or Away) with mutual friends |
| `AfkMinutes` | `10` | Show you as **Away** after this many minutes without input. `0` = never. |

**Away** means no keyboard, mouse or controller input for `AfkMinutes` minutes. In VR, moving the headset also counts as activity. Time with the game's own AFK on (the AFK key, or the headset taken off) counts as idle. Away works without AutoAccept too. *Do Not Disturb* is never replaced by Away.
| `ColorFriendStatuses` | `true` | Colour friend dots by status, grey when offline |

Every copy of the mod reports which players in your instance CVR marks as **New User**. This is always on, because it's what enforces the upload rules (see [Upload rules](#upload-rules)).

### Banners
- **Upload:** open your own profile in the large menu, click **Upload Banner** in the toolbar, then drop a PNG or JPG onto the game window.
- **Remove:** **Remove Banner** takes it down.
- **Report:** on someone else's profile, **Report Banner** opens a list of reasons. If a button is greyed out, hovering over it says why.

#### Recommended banner size
**1024 × 2048 px** (portrait, 1:2). The banner fills the profile sidebar, which is 20% of the menu wide and 70.4% of it tall. The menu is always 16:9, so that's a ratio of 0.505 whatever your screen resolution. 1024 × 2048 is the largest 1:2 size the server accepts.

- **Fitting:** the image is scaled to cover the sidebar and pinned to the top centre. If it's wider than 1:2, the sides are cut off; if it's taller, the bottom is. It's never stretched. At exactly 1:2, about 1% is trimmed off the bottom.
- **What's drawn on top**, measured from a 2048 px tall image:

  | From the top | What's there |
  |---|---|
  | 0–60 px | Clear: only the banner shows. |
  | 60–920 px (3–45%) | The hexagon profile picture, nearly the full width. The banner shows only in the corners around it. |
  | 920–1130 px (45–55%) | The rank text (e.g. "User"), centred. |
  | 1130 px down (55%+) | The featured badge, group and avatar rows, left-aligned. |

- **The fade** into the menu colour:

  | From the top | What you see |
  |---|---|
  | 0–615 px (0–30%) | Fully visible, lightly shaded |
  | 615–1230 px (30–60%) | Fading out, about 80% hidden by the bottom of this band |
  | 1230–1740 px (60–85%) | Nearly gone |
  | 1740 px down (85%+) | Hidden, filled with the menu colour |

- **Layout tips:** the parts people actually see are the corners around the profile picture and the band just below it, roughly 0–1230 px. Put colour and texture there, keep detail out of the middle where the picture covers it, and avoid text.

### How account ownership is proven
The mod never sends your CVR AccessKey anywhere except CVR itself. Instead:

1. The server gives the mod a one-time code (`SX-…`, valid for 5 minutes).
2. The mod adds the code to your CVR bio, using your own logged-in game session.
3. The server reads your public profile through the CVR API, using its own service account, and checks that the code is there.
4. The mod puts your original bio back right away. A backup is saved first, so a crash mid-way gets fixed on the next launch.

A script can only pass this if it can already edit your bio, which means it already has your CVR credentials. The resulting session lasts 30 days and is stored in `UserData/SocialExtensions/session.json`.

## Upload rules

- **Accounts CVR tags as New User can't upload.** CVR's API doesn't say who is new; the game server only tells players in the same instance. So the server goes by what other players' mods see:
  - An account is blocked once **2 different mod users** have seen it with the tag in the last 7 days.
  - It's cleared again once 2 mod users see it without the tag after that.
  - One player alone can't block anyone.
- **Trusted reporters** can vouch for people. Moderators can make any user one. When a trusted reporter sees someone without the tag, that clears them straight away, whatever other players say. A trusted reporter seeing the tag gets no extra weight; it counts like anyone else's sighting.
- **Moderator overrides** win over all of this: per user, *Never new* (always allowed) or *Always new* (always blocked).
- **Banned users** can't upload or report. Deleting the account doesn't lift a ban.
- **Files:** PNG or JPG, up to 8 MB and 2048×2048 pixels, and up to 10 uploads an hour.
- **Content:** banners must follow the ChilloutVR Terms of Service. That means nothing sexual, violent, hateful or harassing, no personal information, no impersonation, and no spam.

Two optional extras are **off by default**:
- **Proof of not being new** (`SX__RequireNotNewConfirmation=true`). Before its first upload, an account must be seen *without* the New User tag by another mod user: one trusted reporter, or 2 ordinary players. That's recorded once and kept for good. This is meant for when there are enough mod users that joining an instance or two does it.
- **A waiting period** (`SX__NewUserWaitDays`): days after an account first verifies with the mod before it can upload.

## Moderation

Moderators use the web panel at `https://socialext.kneesox.moe/admin`. They log in with their name (for the audit log) and the shared admin password. In the panel you can:

- **Work through the report queue.** Each entry shows a preview, every open report with its reason and note, and each reporter's history (reports filed and how many were dismissed). For each one you can dismiss the reports, remove the image, or ban the owner.
- **Look up a user** by name or CVR user id. From their page you can:
  - ban or unban them (a ban deletes all their images);
  - set their new-user status: automatic, *Never new* or *Always new*;
  - make them a **trusted reporter**;
  - **block them from reporting**.
- **Pre-emptively ban** someone who has never used the mod, by opening `/admin/users/<their CVR user id>`.
- **Read the audit log** of every moderator action.

Automatic behaviour:
- **Auto-hide:** a banner with **3** open reports is hidden until a moderator reviews it. Dismissing the reports brings it back.
- **Reporting blocks:** a blocked user's reports are silently ignored (they still see "reported"). Blocking also throws out their open reports, and brings back any banner that was hidden only because of them.
- **Discord** (optional, `SX__DiscordWebhookUrl`): the channel gets every new report (reason, note, owner, reporter) and auto-hides. It also gets removals, bans, unbans, dismissals, reporting blocks and trusted-reporter changes. Never IP addresses. User-written text is escaped and pings are disabled, so a report note can't `@everyone` or slip in a disguised link.

## Running the server

### 1. A CVR service account
The CVR API needs a login even to read public profiles, so the server reads bios through a CVR account of its own. **Use a separate, dedicated account, not your main one.**

The game saves the login in `ChilloutVR/ChilloutVR_Data/autologin.profile` (`<Username>` and `<AccessKey>`). Log in to the game once with the service account, copy both values, then log back in to your main account. The server only ever calls `GET /1/users/{id}`, and at most 60 times a minute in total.

### 2. Debian / LXC install (recommended)
Build the bundle on a machine with the .NET 8 SDK. It runs the tests first:

```bash
deploy/build-release.sh
```

Take `socialext-server-x64.tar.gz` from the release (or `deploy/out/` after building) and copy it to the Debian 12/13 machine or LXC, then as root:

```bash
tar xzf socialext-server-x64.tar.gz && ./socialext-server/install.sh
```

The installer asks for the public URL, the listen address, the reverse proxy's IP, and whether you're behind Cloudflare. It also asks for the CVR service account, the admin password (it generates one if you leave it empty) and an optional Discord webhook. It then:
- installs the system libraries;
- creates a `socialext` service user and a hardened systemd service;
- checks `/health`;
- can test the service account against a CVR profile.

Where things live:
- Program: `/opt/socialext`.
- Settings: `/etc/socialext/socialext.env`. Edit it, then `systemctl restart socialext`.
- Data: `/var/lib/socialext`, which holds `sx.db` and `images/`. **Back this up.**
- Logs: `journalctl -u socialext -f`.

Commands:
- **Upgrade:** run `install.sh` from a newer bundle. Settings and data are kept, and the database updates itself.
- `--reconfigure` asks for the settings again. Leaving a secret empty keeps the current one.
- `--check-cvr <user id>` re-tests the service account.
- `--uninstall` removes the program but keeps settings and data.

Unprivileged LXCs without *nesting* can't apply all of systemd's sandboxing. The installer notices, steps the sandbox down and warns you; enabling nesting on the container restores it.

**Reverse proxy:** forward `https://socialext.kneesox.moe` to `http://<container ip>:8080`. The upstream is plain **http**; the proxy does the TLS. Also:
- pass `X-Forwarded-For` and `X-Forwarded-Proto`;
- allow request bodies of at least 10 MB;
- put the proxy's IP in `SX__TrustedProxies`.

Consider limiting `/admin` to your own IPs at the proxy.

### 3. Settings
Environment variables (`SX__Name`) in `/etc/socialext/socialext.env`, or `Server/appsettings.json`:

| Setting | Default | Meaning |
|---|---|---|
| `SX__PublicBaseUrl` | (required) | Must be exactly `https://socialext.kneesox.moe`. The mod has that address built in and refuses image URLs from anywhere else. |
| `SX__CvrServiceUsername` / `SX__CvrServiceAccessKey` | (required) | The service account from step 1 |
| `SX__AdminPassword` | (required) | Shared admin panel password, at least 12 characters. Changing it (and restarting) logs every moderator out. |
| `SX__TrustedProxies` | empty | Your reverse proxy's IP(s) or CIDR range(s), comma-separated, so rate limits apply per player. Empty = only a proxy on the same machine is trusted. |
| `SX__TrustCloudflareHeaders` | `false` | Set to `true` behind Cloudflare. Rate limits then use `CF-Connecting-IP`, but only when a trusted proxy relays it. |
| `SX__DiscordWebhookUrl` | empty | Discord webhook for moderation events. Keep it secret. |
| `SX__RequireNotNewConfirmation` | `false` | Require proof of not being new before the first upload (see [Upload rules](#upload-rules)) |
| `SX__NewUserWaitDays` | `0` | Optional waiting period before an account's first upload |
| `SX__NewUserReporterThreshold` | `2` | Mod users needed to flag or clear someone (trusted reporters excepted) |
| `SX__AutoHideReportThreshold` | `3` | Open reports that hide a banner until review |
| `SX__MaxUploadsPerHour` | `10` | Per user |
| `SX__MaxUploadBytes` | 8 MB | Largest upload |
| `SX__MaxImageWidth` / `SX__MaxImageHeight` | `2048` | Largest image |
| `SX__DataDir` | `data` | Database and images. The installer uses `/var/lib/socialext`, Docker uses `/data`. |

Everything else (session length, retention, rate limits) is in `Server/Services/SxOptions.cs` and can be overridden the same way.

### 4. Docker (alternative)
From this folder:

```bash
docker build -t social-extensions-server -f Server/Dockerfile .
```

```bash
docker run -d --name social-extensions --restart unless-stopped -p 127.0.0.1:8080:8080 -v sx-data:/data -e SX__PublicBaseUrl=https://socialext.kneesox.moe -e SX__CvrServiceUsername=... -e SX__CvrServiceAccessKey=... -e SX__AdminPassword=... social-extensions-server
```

The container speaks plain HTTP on port 8080, so put it behind a TLS reverse proxy. The mod only talks HTTPS.

## Privacy

- **No IP logs:** the server doesn't log requests or store IP addresses. IPs only live in memory, briefly, for rate limiting.
- **Clean images:** every upload is decoded and re-encoded, which strips EXIF/GPS metadata and anything hidden in the file.
- **Where images load from:**
  - Banner images load from the Social Extensions server, so the server operator (and Cloudflare, if used) can see the IPs of players who view banners. Players never see each other's IPs.
  - ChilloutVR's menu normally only loads images from CVR's own CDN. The mod adds exactly one exception: `https://socialext.kneesox.moe/i/<id>.png|jpg`, in that exact form. No other host is allowed.
- **Status stays between mutual friends:** detailed status is only ever given to mutual friends. Friend lists are only used for that check and are never returned by any endpoint.
- **New User sightings are kept to a minimum:** the server stores a sighting only when someone was seen *with* the New User tag. It also keeps "not new" sightings, but only of people who currently have a "new" sighting to clear, or, when proof of not being new is on, of mod users still waiting for it. Everything else is dropped on arrival, and stored sightings expire after 7 days.
- **Account deletion:** `DELETE /api/v1/me` wipes your banner, images, status, friend list, sightings and sessions. Reports you filed on other people's banners stay, so moderation still works. A ban record is kept too, so deleting doesn't lift it.
- **Terms:** before running a public server, check that it fits the ChilloutVR Terms of Service and API rules.

## Development

```bash
cd Server.Tests && dotnet test
```

```bash
cd Client && dotnet build -c Release -p:DeployToGame=true
```

The second command builds the mod and copies it into `ChilloutVR/Mods`.

`dev/run-dev-server.sh` runs a local server on `127.0.0.1:5080` with CVR verification switched off. That dev mode is refused unless the server's address is localhost. Because the mod's server address is built in, testing the mod against a local server means changing `ServerUrl` in `Client/Mod.cs`. The mod also only speaks HTTPS, so allow `http://127.0.0.1` in `SxApi.SetBaseUrl`. Rebuild afterwards, and don't ship that build.

## License

[CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/), copyright © 2026 Kneesox. See [LICENSE](../LICENSE).
