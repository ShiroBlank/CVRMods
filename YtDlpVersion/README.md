# YtDlpVersion

A ChilloutVR MelonLoader mod by **Kneesox**. Choose which version of [yt-dlp](https://github.com/yt-dlp/yt-dlp) the game downloads for its video players, instead of only the one CVR hands out. Handy when a site breaks and the fix is only in a newer (or nightly) build.

**Download:** [latest release (https://github.com/ShiroBlank/CVRMods/releases/tag/YtDlpVersion-v1.0.1)](https://github.com/ShiroBlank/CVRMods/releases/tag/YtDlpVersion-v1.0.1)

## Settings

In `MelonPreferences.cfg` under `[YtDlpVersion]`. Changes made while the game is running apply a moment later.

| Preference | Default | |
|---|---|---|
| `Channel` | `Stable` | `GameDefault` (what CVR provides), `Stable` (latest stable release), `Nightly` (latest nightly build), `Version` (a specific release tag), `CustomUrl` (any download URL) |
| `Version` | empty | Release tag for `Channel = Version`, e.g. `2026.12.06` (stable) or `2026.12.10.232943` (nightly). Older tags than the lists below work too. |
| `CustomUrl` | empty | Direct download URL of a Windows yt-dlp `.exe`, for `Channel = CustomUrl` |
| `CustomHashUrl` | empty | Optional: a `SHA2-256SUMS`-style file or a bare SHA-256 hash to verify the custom download against |
| `ForceRedownload` | `false` | Set to `true` to download again; it resets itself |
| `AvailableStableVersions` / `AvailableNightlyVersions` | | Read-only: the last 10 tags of each, refreshed from GitHub every launch |

Official stable and nightly downloads are checked against yt-dlp's published SHA-256 sums before they're used.

## License

[CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/), copyright © 2026 Kneesox. See [LICENSE](../LICENSE).
