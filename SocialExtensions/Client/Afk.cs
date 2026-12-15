using System;
using ABI_RC.Core.Player;
using ABI_RC.Core.Savior;
using ABI_RC.Systems.InputManagement;
using MelonLoader;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SocialExtensions
{
    /// <summary>
    /// Idle detection for the "Away" status. The player counts as away after AfkMinutes without any activity.
    /// Activity = keyboard, mouse or controller input, game movement/look/buttons, or (in VR) the headset moving.
    /// While the game itself says the player is AFK (the AFK keybind, or the headset taken off), nothing counts
    /// as activity, so that time adds up towards Away too.
    /// </summary>
    internal static class Afk
    {
        private const float HeadAngleThreshold = 4f;      // degrees
        private const float HeadMoveThreshold = 0.04f;    // metres

        private static float _lastActive = -1f;
        private static bool _haveHeadAnchor;
        private static Quaternion _headAnchorRot;
        private static Vector3 _headAnchorPos;
        private static bool _errorLogged;

        /// <summary>True once the player has been idle for AfkMinutes (never when AfkMinutes is 0).</summary>
        internal static bool IsAway
        {
            get
            {
                int minutes = SocialExtensionsMod.AfkMinutes?.Value ?? 10;
                if (minutes <= 0 || _lastActive < 0f) return false;
                return Time.unscaledTime - _lastActive >= minutes * 60f;
            }
        }

        internal static void MarkActive() => _lastActive = Time.unscaledTime;

        /// <summary>Every frame: input is often only "pressed" for a single frame.</summary>
        internal static void Tick(float now)
        {
            if (_lastActive < 0f) _lastActive = now; // start of the session counts as active
            try
            {
                if (GameSaysAfk())
                {
                    _haveHeadAnchor = false; // re-anchor when they come back
                    return;
                }
                if (AnyInput() || HeadMoved()) _lastActive = now;
            }
            catch (Exception e)
            {
                // Never let a game update break the mod; just stop treating anything as idle.
                _lastActive = now;
                if (!_errorLogged) { _errorLogged = true; MelonLogger.Warning("AFK detection error: " + e.Message); }
            }
        }

        private static bool GameSaysAfk() => PlayerSetup.Instance != null && PlayerSetup.Instance.IsAFK;

        private static bool AnyInput()
        {
            var kb = Keyboard.current;
            if (kb != null && kb.anyKey.isPressed) return true;

            var mouse = Mouse.current;
            if (mouse != null)
            {
                if (mouse.delta.ReadValue().sqrMagnitude > 0.25f || mouse.scroll.ReadValue().sqrMagnitude > 0f) return true;
                if (mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed) return true;
            }

            var im = CVRInputManager.Instance;
            if (im == null) return false;
            return im.movementVector.sqrMagnitude > 0.01f
                || im.lookVector.sqrMagnitude > 0.0001f
                || im.jump || im.mainMenuButton || im.quickMenuButton
                || im.interactLeftValue > 0.2f || im.interactRightValue > 0.2f
                || im.gripLeftValue > 0.2f || im.gripRightValue > 0.2f;
        }

        /// <summary>VR only: a person wearing the headset never holds perfectly still; a headset on a desk does.</summary>
        private static bool HeadMoved()
        {
            if (MetaPort.Instance == null || !MetaPort.Instance.isUsingVr) { _haveHeadAnchor = false; return false; }
            var cam = PlayerSetup.Instance != null ? PlayerSetup.Instance.vrCamera : null;
            if (cam == null) return false;
            var t = cam.transform;
            if (!_haveHeadAnchor)
            {
                _haveHeadAnchor = true;
                _headAnchorRot = t.localRotation;
                _headAnchorPos = t.localPosition;
                return false;
            }
            if (Quaternion.Angle(_headAnchorRot, t.localRotation) < HeadAngleThreshold
                && (t.localPosition - _headAnchorPos).sqrMagnitude < HeadMoveThreshold * HeadMoveThreshold)
                return false;
            _headAnchorRot = t.localRotation;
            _headAnchorPos = t.localPosition;
            return true;
        }
    }
}
