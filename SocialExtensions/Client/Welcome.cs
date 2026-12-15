using System;
using System.Collections.Generic;
using System.IO;
using MelonLoader;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SocialExtensions
{
    /// <summary>
    /// One-time welcome popup after an account first verifies: explains the banner upload requirements and rules,
    /// using the server's actual limits. Shown once per account; it only counts as seen when the player clicks
    /// "Got it", so it survives the menu not being loaded yet.
    /// </summary>
    internal static class Welcome
    {
        private sealed class SeenFile
        {
            public List<string> UserIds = new List<string>();
        }

        private static string SeenPath => Path.Combine(Session.Dir, "welcome-seen.json");

        /// <summary>Popup content waiting to be shown/acknowledged, or null.</summary>
        internal static string PendingJson { get; private set; }

        private static string _pendingFor;

        private static bool Seen(string userId) =>
            Session.Read<SeenFile>(SeenPath)?.UserIds?.Contains(userId) ?? false;

        /// <summary>Main thread. Called with each fresh /me response; queues the popup if this account hasn't seen it.</summary>
        internal static void Consider(string userId, JObject me)
        {
            if (userId == null || me == null) return;
            if ((bool?)me["banned"] ?? false) return;
            if (_pendingFor == userId && PendingJson != null) return; // already queued
            if (Seen(userId)) return;
            _pendingFor = userId;
            PendingJson = JsonConvert.SerializeObject(new { title = "Welcome to Social Extensions", lines = Build(me) });
        }

        /// <summary>Main thread. The player clicked "Got it".</summary>
        internal static void Acknowledge()
        {
            var userId = _pendingFor;
            PendingJson = null;
            _pendingFor = null;
            if (userId == null) return;
            try
            {
                var seen = Session.Read<SeenFile>(SeenPath) ?? new SeenFile();
                if (seen.UserIds == null) seen.UserIds = new List<string>();
                if (!seen.UserIds.Contains(userId)) seen.UserIds.Add(userId);
                Session.Write(SeenPath, seen);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("Couldn't save that the welcome popup was seen: " + e.Message);
            }
        }

        /// <summary>Account switched / logged out: drop anything queued for the previous account.</summary>
        internal static void Reset()
        {
            PendingJson = null;
            _pendingFor = null;
        }

        private static object Heading(string text) => new { h = true, text };
        private static object Line(string text) => new { h = false, text };

        private static List<object> Build(JObject me)
        {
            var limits = me["limits"] as JObject;
            long maxBytes = (long?)limits?["maxBytes"] ?? 8 * 1024 * 1024;
            int maxW = (int?)limits?["maxWidth"] ?? 2048, maxH = (int?)limits?["maxHeight"] ?? 2048;
            int perHour = (int?)limits?["uploadsPerHour"] ?? 10;
            int waitDays = (int?)limits?["waitDays"] ?? 0;
            int hideAt = (int?)limits?["autoHideReports"] ?? 3;
            bool needsProof = (bool?)limits?["requireNotNewConfirmation"] ?? false;

            string status;
            bool allowed = (bool?)me["upload"]?["allowed"] ?? false;
            if (allowed) status = "You can upload a banner right now.";
            else
            {
                switch ((string)me["upload"]?["reason"])
                {
                    case "wait_period":
                        var at = (long?)me["upload"]?["unlockAt"];
                        status = at.HasValue
                            ? "You can upload a banner from " + DateTimeOffset.FromUnixTimeSeconds(at.Value).ToLocalTime().ToString("dddd MMM d, HH:mm") + "."
                            : "You can upload a banner in a few days.";
                        break;
                    case "unconfirmed":
                        status = "Not confirmed yet: join an instance with another Social Extensions user and it unlocks automatically.";
                        break;
                    case "new_user":
                        status = "You can upload a banner once ChilloutVR no longer shows the New User tag on your account.";
                        break;
                    default:
                        status = "You can't upload a banner right now.";
                        break;
                }
            }

            var mb = maxBytes / (1024.0 * 1024.0);
            var lines = new List<object>
            {
                Line("You're connected! Social Extensions adds profile banners, and shares your AutoAccept status with mutual friends."),
                Heading("Before you can upload a banner"),
                Line(needsProof
                    ? "• Your account must not have ChilloutVR's New User tag, and another Social Extensions user has to see you in an instance to confirm it. You only need this once."
                    : "• Your account must not have ChilloutVR's New User tag (other players' mods report whether they still see it)."),
            };
            // Only when the server has the optional extra wait turned on.
            if (waitDays > 0)
                lines.Add(Line($"• Your account has to have been using Social Extensions for {waitDays} day{(waitDays == 1 ? "" : "s")}."));
            lines.AddRange(new[]
            {
                Line(status),
                Heading("Banner rules"),
                Line($"• PNG or JPG, up to {mb:0.#} MB and {maxW}×{maxH} pixels. Up to {perHour} uploads per hour."),
                Line("• Follow the ChilloutVR Terms of Service: nothing sexual, violent, hateful or harassing, no personal info, impersonation or spam."),
                Line($"• Anyone who sees your banner can report it; {hideAt} report{(hideAt == 1 ? "" : "s")} hide{(hideAt == 1 ? "s" : "")} it until a moderator reviews it. Breaking the rules gets it removed and can get you banned from uploading."),
                Heading("How to"),
                Line("• Open your profile, click Upload Banner, and drop the image onto the game window."),
                Line("• Friends see your banner by default; each player chooses whose banners they see."),
            });
            return lines;
        }
    }
}
