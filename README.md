# CVRMods

ChilloutVR [MelonLoader](https://github.com/LavaGang/MelonLoader) mods by **Kneesox**.

| Mod | Version | What it does | Download |
|---|---|---|---|
| [Social Extensions](SocialExtensions/) | 1.5.0 | Profile banners, friends-only detailed status colours (with AutoAccept) and Away when idle, and moderation | [Release](https://github.com/ShiroBlank/CVRMods/releases/tag/SocialExtensions-v1.5.0) · [DLL](https://github.com/ShiroBlank/CVRMods/releases/download/SocialExtensions-v1.5.0/SocialExtensions.dll) |
| [AnisotropicFiltering](AnisotropicFiltering/) | 1.0.1 | Anisotropic filtering settings for every texture, in Settings › Graphics | [Release](https://github.com/ShiroBlank/CVRMods/releases/tag/AnisotropicFiltering-v1.0.1) · [DLL](https://github.com/ShiroBlank/CVRMods/releases/download/AnisotropicFiltering-v1.0.1/AnisotropicFiltering.dll) |
| [YtDlpVersion](YtDlpVersion/) | 1.0.1 | Choose which yt-dlp the video player uses: stable, nightly, a specific release or your own URL | [Release](https://github.com/ShiroBlank/CVRMods/releases/tag/YtDlpVersion-v1.0.1) · [DLL](https://github.com/ShiroBlank/CVRMods/releases/download/YtDlpVersion-v1.0.1/YtDlpVersion.dll) |

All releases: [https://github.com/ShiroBlank/CVRMods/releases](https://github.com/ShiroBlank/CVRMods/releases)

## Installing

1. Install MelonLoader for ChilloutVR.
2. Download the mod's `.dll` from its release and put it in `ChilloutVR/Mods`.
3. Start the game. Settings live in `ChilloutVR/UserData/MelonPreferences.cfg`.

## Building

Needs the .NET 8 SDK and a ChilloutVR install with MelonLoader. The projects look for the game in the default Steam location on Linux; point them elsewhere with `-p:CVRPath=/path/to/ChilloutVR`.

```bash
./build-all.sh
```

That builds every mod, plus the Social Extensions server bundle (after running its tests), into `dist/<Mod>-v<version>/`, ready to attach to a release. To build one mod and copy it straight into the game:

```bash
dotnet build AnisotropicFiltering -c Release -p:DeployToGame=true
```

## Releases

Each mod is released separately, tagged `<Mod>-v<version>` (e.g. `SocialExtensions-v1.5.0`). The version lives in the mod's `MelonInfo` (`Mod.cs`). To publish one, bump it, run `./build-all.sh`, then create a GitHub release with that tag and attach the files from its `dist/` folder. Remember to update the table above.

## License

Copyright © 2026 Kneesox. All mods in this repository are licensed under [Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International](https://creativecommons.org/licenses/by-nc-sa/4.0/) (CC BY-NC-SA 4.0); the full text is in [LICENSE](LICENSE). In short, you may share and adapt them if you:
- **credit** Kneesox and link to this repository;
- **don't use them commercially**;
- **share your changes under the same licence**.
