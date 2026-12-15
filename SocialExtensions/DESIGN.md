# Social Extensions: design

Author: Kneesox. Two parts:

- **Client** (`Client/`): a MelonLoader mod for ChilloutVR.
- **Server** (`Server/`): an ASP.NET Core 8 + SQLite backend. It verifies accounts, stores and serves images, keeps detailed status private to mutual friends, decides who may upload, and hosts the moderation panel.

Ground rules:
- **No player-to-player traffic.** Images and status never go through ModNetwork or other players. Every client talks only to the Social Extensions server over HTTPS, so players never learn each other's IPs.
- **One fixed server.** The server address is built into the mod (`https://socialext.kneesox.moe`); it isn't a setting.
- **No image leaks.** The menu only loads banner images from that server, in one exact URL format, so viewing a profile can't make the game contact any other host.

## Account ownership (bio challenge)

CVR authenticates with a static `Username` + `AccessKey` pair, which is a full account credential. It is **never** sent to our server. Instead:

1. Client → `POST /api/v1/auth/challenge {userId}` → the server returns a one-time code `SX-XXXXXXXXXXXX` (12 random characters, 5-minute expiry, single use).
2. The client saves its current bio to `UserData/SocialExtensions/bio-backup.json`, then appends the code to its own CVR bio with the game's own API call (`UpdateOurUserProfile`).
3. Client → `POST /api/v1/auth/verify {challengeId}`. The server burns the challenge first, so it can't be replayed or raced. It then reads `GET /1/users/{userId}` from the CVR API with its **own service account**, and checks that the returned profile id matches and the bio contains the code. It retries a couple of times in case CVR is slow to update.
4. The client restores the original bio, success or failure. If the game crashed mid-way, the backup is restored on the next login, but only if the bio still contains the code, so later edits are never overwritten.
5. The server issues a random 256-bit session token, stored only as a hash, valid for 30 days and bound to that user id. The client keeps it in `UserData/SocialExtensions/session.json`, tied to the server it came from.

A script can only pass this if it can edit that account's bio, which means it already holds the account's credentials. Anyone else's attempt fails at step 3.

Anyone may *request* a challenge for any account id, so there's deliberately no per-account limit on challenges; such a cap would let a stranger lock someone out of verifying. Abuse is bounded instead by the per-IP rate limit and a **global budget of 60 CVR API calls per minute**, which protects the service account from being throttled or flagged.

## Detailed status privacy (AutoAccept integration)

The CVR API only exposes online/offline. Detailed status (Ask / All / Select / DND / Away) exists only on our server:

- The client reads AutoAccept's MelonPref `[AutoAccept] invite_status` (`Ask`, `AllFriends`, `SelectCategories`, `DoNotDisturb`). It doesn't reference the AutoAccept DLL, so nothing breaks if AutoAccept is missing or changes.
- **Away:** the client also tracks idleness (`Afk.cs`). The player counts as active on keyboard, mouse or controller input, game movement, look or buttons, or, in VR, head movement beyond about 4° or 4 cm. While the game's own `PlayerSetup.IsAFK` is on (the AFK key, or the headset taken off), nothing counts as activity. After `AfkMinutes` (default 10, 0 = off) without activity, the published status becomes `away` instead of the AutoAccept mode. The exception is `dnd`, which is kept. Away also works without AutoAccept.
- The client publishes its status (`PUT /me/presence`; checked every 5 seconds, sent on change, heartbeat every 5 minutes) and its friend id list (`PUT /me/friends`).
- `POST /presence/query` returns user T's status to requester R **only if R is in T's friend list and T is in R's friend list** (mutual). Anyone else gets nothing, exactly as if T had no status, so the API can't be used to probe. A status without a heartbeat for 15 minutes counts as unknown.
- Friend lists are only used for this check and are never returned by any endpoint.

Friend list colours (online dot): Ask = green, Select = green, All = cyan, Away = yellow, DND = red. Offline becomes grey instead of red. Friends without a known status keep the game's default green.

## Banners and seeing them

- A banner sits behind the whole left sidebar of the large-menu profile page (`#user-detail` / `#our-user-detail`). It's drawn as `background-size: cover`, anchored at the top, with a gradient fading into the menu colour. The fade reads the colour actually rendered behind the sidebar, so it matches any menu colour the player picked. The sidebar text gets a soft shadow. The recommended image size is in the README.
- The viewer decides whose banners load (MelonPref `ShowDecorationsFrom`): `Nobody`, `Friends` (default), `FriendsAndInstance` (friends plus anyone in your current instance), `Everyone`. Your own banner always shows on your own profile.
- **Image allowlist:** ChilloutVR's menu normally refuses images from anywhere but CVR's own CDN (`ImageCache.ShouldProcessImage`). A Harmony postfix adds exactly one exception: `https://socialext.kneesox.moe/i/<22-character id>.png|jpg`, checked with a strict regex. Every banner URL from the server is checked the same way before it reaches the menu.
- The toolbar gets three buttons, using the game's own button and modal styles:
  - **Upload Banner** and **Remove Banner** on your own profile;
  - **Report Banner** on other people's profiles, which opens the game's modal with a list of reasons.

  A button that can't be used is greyed out, with a tooltip explaining why.
- The client caches banners for 5 minutes. Opening your own profile re-reads your own state from the server, at most every 5 seconds, so moderator changes show up without restarting.
- **Player-list banners (disabled):** the code to show banners behind rows in instance player lists exists, but is switched off (`LIST_BANNERS_ENABLED` in `inject.js`). Cropping a profile banner to a row doesn't frame well; the plan is a separate row image later. The batched lookup behind it (`Decorations.GetMany`, one request per 200 users) stays wired up.
- **Welcome popup:** after an account first verifies, a one-time popup explains the upload requirements and rules, and that player's own upload status. It uses the server's actual limits from `/me`. It counts as seen once the player clicks *Got it* (`welcome-seen.json`, per account), so it can't get lost if the menu wasn't loaded yet.

## Upload rules (new-user gate)

CVR's "New User" flag isn't in the REST API. The CVR profile only has a `Rank`, and the game itself writes the "New User" nameplate from the game server's join data (`PlayerDescriptor.IsNewUser`). Only players in the same instance receive that data. A player's word about their own flag isn't trusted, because a modified client could lie. So the server goes by what *other* players' mods see.

- **Sightings:** every client reports the players in its instance every 5 minutes (`POST /sightings`), each marked as seen with or without the tag. This is always on. Each reporter keeps one row per person: their latest sighting.
- **Flagged as new:** at least **2** different, non-banned reporters' latest sightings within **7 days** show the tag, and fewer than 2 reporters have seen the person without it since the most recent tagged sighting. One malicious reporter can't block anyone alone.
- **Trusted reporters** can vouch but not flag. Moderators set them per user in the admin panel.
  - If the latest trusted sighting within the window shows no tag, the person counts as not new, whatever ordinary reporters say.
  - A trusted sighting *with* the tag gets no extra weight; it counts as one ordinary sighting.
  - A banned trusted reporter counts for nothing.
- **Moderator override** per user beats everything: automatic, *Never new* (always allowed), or *Always new* (always blocked).
- **Proof of not being new** (`RequireNotNewConfirmation`, **off by default** until there are enough mod users):
  - Before its first upload, an account must be seen *without* the tag by another mod user: the latest trusted sighting shows no tag, or 2 ordinary reporters saw it untagged after its last tagged sighting.
  - Once met, it's stored for good (`users.confirmed_not_new_at`), since the tag never comes back. The check runs when sightings arrive and when the account asks for its status.
  - A *Never new* override counts as proof.
- **Waiting period** (`NewUserWaitDays`, **default 0 = off**): optional days after an account first verifies before it can upload.

**What gets stored:** sightings reveal who shared an instance with whom, so the server only keeps what these rules need:
- sightings with the tag;
- sightings without the tag, of people who currently have a tagged sighting to clear;
- when proof of not being new is on, sightings without the tag of mod users still waiting for proof. They opted in, and this stops once they're confirmed.

Everything else is dropped on arrival. Self-sightings are ignored, and stored sightings are deleted after 7 days.

## Uploads

- **Formats and sizes:** PNG and JPEG only. Up to 8 MiB uploaded and 2048×2048 pixels. 10 uploads per user per hour.
- **GIF was dropped:** ChilloutVR's menu engine (Cohtml/Gameface) can't animate GIFs used as CSS backgrounds, and in game they didn't render at all.
- **File type:** checked from the file's first bytes, never its name; ImageMagick is forced to that decoder (no SVG/MVG or other surprises).
- **Size checks before decoding:** the header is read first, so oversized images are rejected before any pixels are decoded. ImageMagick also has hard memory, size and time limits. Only 2 images are decoded at once.
- **Re-encoding:** the server decodes and **re-encodes** every image, applying EXIF rotation first. This strips all metadata (EXIF GPS and the rest) and neutralises malformed files before any client sees them. Only the first frame is kept.
- **Serving:** images get random 128-bit ids and are served from `/i/{id}.png|jpg` with `nosniff`, a sandboxing CSP and a 5-minute cache, so removals reach a CDN quickly.
- **Old banners:** a replaced or removed banner stays on disk for 7 days so late reports can still be reviewed, then it's purged. Purging waits while a report on it is still open.

## Moderation

- **Reporting:**
  - Any verified, non-banned user can report another user's banner, once per image.
  - Reasons: sexual, violence, hate, harassment, personal info, impersonation, spam, other. The API also accepts an optional note of up to 300 characters, but the in-game dialog only sends the reason.
  - A banner is **auto-hidden after 3** reports from different users until a moderator reviews it.
- **Admin panel** at `/admin`:
  - Server-rendered HTML with no JavaScript. Every value is HTML-escaped. It sends a strict CSP and refuses to be framed.
  - Login is the moderator's name (recorded in the audit log) plus the shared password, with 5 attempts per minute per IP.
  - Sessions last 12 hours in an HttpOnly, SameSite=Strict cookie that's only sent over HTTPS. Every action carries a CSRF token. Sessions are cleared when the server restarts, so changing the password logs everyone out.
- **Panel actions:**
  - **Report queue:** previews, every open report, and each reporter's track record (reports filed, reports dismissed).
  - **Dismiss** closes the reports and un-hides the banner.
  - **Remove** deletes the image file for good.
  - **Ban** deletes all of the user's images and clears their banner; their uploads and reports are refused from then on. It also works on ids that never used the mod (pre-emptive ban). Deleting the account keeps the ban record.
  - **Block from reporting:** the user's reports are silently dropped; they still see "reported". Their open reports are closed, and any banner hidden only because of them comes back.
  - **Trusted reporter** and **new-user override**: see [Upload rules](#upload-rules-new-user-gate).
  - **Audit log** of every moderator action.
- **Discord webhook** (optional):
  - What's posted: new reports, auto-hides, removals, bans, unbans, dismissals, reporting blocks and trusted-reporter changes.
  - Sending: events are queued and posted in the background, so Discord being slow or down never slows the API. It waits out Discord's rate limits, and drops events (with a notice) if the queue fills up.
  - Safety: user-written text is escaped and mentions are disabled, so a note can't ping `@everyone` or hide a link. The webhook URL is never logged.

## Security

- **Rate limits** (per client IP, held in memory only):
  - Account verification: 10 requests a minute.
  - Admin login: 5 a minute.
  - Images: 600 a minute.
  - Logged-in API calls: 120 a minute per session.
  - Uploads: 5 a minute per session.
  - Everything combined: 1200 a minute per IP, so made-up tokens can't dodge the per-session limits.
- **Behind a reverse proxy:** `X-Forwarded-For` is only believed from `TrustedProxies` (or a proxy on the same machine). `CF-Connecting-IP` is only believed when `TrustCloudflareHeaders` is on *and* a trusted proxy relayed it.
- **Mod-side protections:**
  - HTTPS only, and redirects aren't followed.
  - The session token is only ever sent to the server it was issued for.
  - Response sizes are capped.
- **Calls to CVR:** redirects aren't followed and responses are size-capped. Only error *types* are logged, never credentials or profiles.
- **Startup checks:** the server refuses to start with bad settings, such as a missing service account, a short admin password, a malformed webhook URL or bad proxy ranges.
- **Dev mode:** `DevSkipCvrVerification` skips the bio check for local testing. It's refused unless the server's own address is localhost.

## Privacy

- **No IP logs:** the server doesn't log requests or store IP addresses; IPs live only in memory, briefly, for rate limiting.
- **Account deletion:** `DELETE /api/v1/me` wipes the caller's banner, images, status, friend list, sightings (as reporter and as subject), sessions and challenges. Two things stay: reports they filed on other people's banners, so open moderation cases still work, and a ban record, so deleting doesn't lift a ban.
- **Cloudflare:** running behind Cloudflare (or similar) hides the server's IP and caches images.
