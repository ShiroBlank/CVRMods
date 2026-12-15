using System;
using System.IO;
using System.Reflection;
using ABI.Scripting.CVRSTL.Common.UnityEngine;
using ABI_RC.Core.InteractionSystem;
using ABI_RC.Core.Savior;
using ABI_RC.Core.UI;
using HarmonyLib;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(AnisoFilterMod.AnisoMod), "AnisotropicFiltering", "1.0.1", "Kneesox")]
[assembly: MelonGame("ChilloutVR", "ChilloutVR")]

namespace AnisoFilterMod
{
    public class AnisoMod : MelonMod
    {
        // Setting ids used by the injected menu widgets. They are not CVR settings:
        // CVRSettings.SetSetting is patched to catch them before the game sees them.
        internal const string ModeSettingId = "AnisoModMode";
        internal const string LevelSettingId = "AnisoModLevel";

        private static MelonPreferences_Entry<int> _mode;   // 0 = Off, 1 = Per Texture, 2 = Forced On
        private static MelonPreferences_Entry<int> _level;  // 2, 4, 8 or 16

        private static readonly int[] ValidLevels = { 2, 4, 8, 16 };
        private float _nextCheck;

        public override void OnInitializeMelon()
        {
            var cat = MelonPreferences.CreateCategory("AnisotropicFiltering", "Anisotropic Filtering");
            _mode = cat.CreateEntry("Mode", 2, "Mode",
                "0 = Off, 1 = Per Texture (uses each texture's own Aniso Level), 2 = Forced On (all textures)");
            _level = cat.CreateEntry("Level", 16, "Level",
                "2, 4, 8 or 16. Forced On: the level every texture uses. Per Texture: the maximum allowed.");

            _mode.OnEntryValueChanged.Subscribe((_, _) => { Apply(); SyncMenu(); });
            _level.OnEntryValueChanged.Subscribe((_, _) => { Apply(); SyncMenu(); });

            Apply();
        }

        public override void OnSceneWasInitialized(int buildIndex, string sceneName) => Apply();

        // Quality-level changes (and anything else) can reset QualitySettings.anisotropicFiltering.
        // Polling one property once a second is effectively free.
        public override void OnUpdate()
        {
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 1f;
            if (QualitySettings.anisotropicFiltering != DesiredMode) Apply();
        }

        private static UnityEngine.AnisotropicFiltering DesiredMode
        {
            get
            {
                switch (_mode?.Value ?? 2)
                {
                    case 0: return UnityEngine.AnisotropicFiltering.Disable;
                    case 1: return UnityEngine.AnisotropicFiltering.Enable;
                    default: return UnityEngine.AnisotropicFiltering.ForceEnable;
                }
            }
        }

        private static int DesiredLevel
        {
            get
            {
                int l = _level?.Value ?? 16;
                return Array.IndexOf(ValidLevels, l) >= 0 ? l : 16;
            }
        }

        internal static void Apply()
        {
            if (_mode == null) return;
            int level = DesiredLevel;
            QualitySettings.anisotropicFiltering = DesiredMode;
            // forcedMin: used for textures below it when ForceEnable. globalMax: hard cap for every texture.
            Texture.SetGlobalAnisotropicFilteringLimits(level, level);
        }

        // Called from the CVRSettings.SetSetting patch when a menu widget changes.
        internal static bool HandleMenuSetting(string name, string value)
        {
            if (name != ModeSettingId && name != LevelSettingId) return false;
            if (!int.TryParse(value, out int v)) return true;

            if (name == ModeSettingId && v >= 0 && v <= 2) _mode.Value = v;
            else if (name == LevelSettingId && Array.IndexOf(ValidLevels, v) >= 0) _level.Value = v;
            MelonPreferences.Save();
            return true;
        }

        // ---------------- Main menu injection ----------------

        private static string _injectTemplate;
        private static PropertyInfo _internalViewProp;

        internal static void InjectMenu(CohtmlControlledView view)
        {
            try
            {
                if (_injectTemplate == null)
                {
                    using var s = typeof(AnisoMod).Assembly.GetManifestResourceStream("AnisotropicFiltering.inject.js");
                    using var r = new StreamReader(s);
                    _injectTemplate = r.ReadToEnd();
                }

                string script = _injectTemplate
                    .Replace("__ANISO_MODE__", _mode.Value.ToString())
                    .Replace("__ANISO_LEVEL__", DesiredLevel.ToString());

                Execute(view, script);
            }
            catch (Exception e)
            {
                MelonLogger.Error("Failed to add settings to the main menu: " + e);
            }
        }

        private static void SyncMenu()
        {
            var vm = ViewManager.Instance;
            if (vm == null || vm.cohtmlView == null || !vm.IsReady) return;
            try
            {
                Execute(vm.cohtmlView,
                    "if (typeof updateGameSettingsValue === 'function') {" +
                    $"updateGameSettingsValue('{ModeSettingId}', '{_mode.Value}');" +
                    $"updateGameSettingsValue('{LevelSettingId}', '{DesiredLevel}');" +
                    "}");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("Failed to sync menu values: " + e.Message);
            }
        }

        private static void Execute(CohtmlControlledView view, string script)
        {
            // CohtmlControlledViewWrapper only exposes the underlying cohtml.Net.View internally.
            _internalViewProp ??= AccessTools.Property(typeof(CohtmlControlledViewWrapper), "InternalView");
            var raw = (cohtml.Net.View)_internalViewProp.GetValue(view.View);
            raw.ExecuteScript(script);
        }
    }

    [HarmonyPatch]
    internal static class Patches
    {
        // Main menu finished loading (also fires after a menu reload) -> add our rows.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ViewManager), "OnFinishedLoad")]
        private static void ViewManager_OnFinishedLoad(ViewManager __instance)
        {
            AnisoMod.InjectMenu(__instance.cohtmlView);
        }

        // The menu saves through CVRAppCallSaveSetting -> CVRSettings.SetSetting(name, value).
        // Unknown names are ignored by the game, so we intercept ours here.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(CVRSettings), nameof(CVRSettings.SetSetting), typeof(string), typeof(string), typeof(bool))]
        private static bool CVRSettings_SetSetting(string name, string value)
        {
            return !AnisoMod.HandleMenuSetting(name, value);
        }

        // World Lua scripts can change the global filtering state; put the user's choice back.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(_LUASTATIC_ScriptedTexture), nameof(_LUASTATIC_ScriptedTexture.anisotropicFiltering), MethodType.Setter)]
        private static void Lua_SetMode() => AnisoMod.Apply();

        [HarmonyPostfix]
        [HarmonyPatch(typeof(_LUASTATIC_ScriptedTexture), nameof(_LUASTATIC_ScriptedTexture.SetGlobalAnisotropicFilteringLimits))]
        private static void Lua_SetLimits() => AnisoMod.Apply();
    }
}
