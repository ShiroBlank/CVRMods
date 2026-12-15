# AnisotropicFiltering

A ChilloutVR MelonLoader mod by **Kneesox**. Adds anisotropic filtering options to the game, so textures seen at an angle (floors, roads, walls) stay sharp instead of going blurry.

**Download:** [latest release (https://github.com/ShiroBlank/CVRMods/releases/tag/AnisotropicFiltering-v1.0.1)](https://github.com/ShiroBlank/CVRMods/releases/tag/AnisotropicFiltering-v1.0.1)

## Settings

Two dropdowns appear in **Settings › Graphics**, right after *Mirror Anti-Aliasing*. They're saved in `MelonPreferences.cfg` under `[AnisotropicFiltering]`, and changes apply immediately.

| Preference | Default | |
|---|---|---|
| `Mode` | `2` | `0` = Off, `1` = Per Texture (each texture's own Aniso Level), `2` = Forced On (every texture) |
| `Level` | `16` | `2`, `4`, `8` or `16`. With Forced On, the level every texture uses. With Per Texture, the maximum allowed. |

The mod re-applies your choice whenever something else (such as a graphics quality change) resets it.

## License

[CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/), copyright © 2026 Kneesox. See [LICENSE](../LICENSE).
