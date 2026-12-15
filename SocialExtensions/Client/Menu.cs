using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using ABI_RC.Core.InteractionSystem;
using ABI_RC.Core.UI;
using HarmonyLib;
using MelonLoader;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SocialExtensions
{
    /// <summary>
    /// Bridge to the large menu (Cohtml). C# -> JS goes through TriggerEvent with plain arguments (never string
    /// concatenation into script), so nothing from the network can inject script into the menu.
    /// </summary>
    internal static class Menu
    {
        private static string _script;
        private static PropertyInfo _internalView;

        // Last known own-profile state, re-sent after a menu reload.
        private static string _selfStateJson = "{}";
        private static string _selfBannerUrl = "", _selfBannerId = "";

        private static bool Ready => ViewManager.Instance != null && ViewManager.Instance.IsReady && ViewManager.Instance.cohtmlView != null;

        // ---------------- Setup (called from Harmony patches) ----------------

        internal static void RegisterEvents(ViewManager vm)
        {
            var view = vm.cohtmlView.View;
            view.RegisterForEvent("SXRequestDecorations", new Action<string, bool>(OnRequestDecorations));
            view.RegisterForEvent("SXRequestListDecorations", new Action<string>(OnRequestListDecorations));
            view.RegisterForEvent("SXReportImage", new Action<string, string>(OnReportImage));
            view.RegisterForEvent("SXStartBannerUpload", new Action(BannerUpload.Begin));
            view.RegisterForEvent("SXRemoveBanner", new Action(OnRemoveBanner));
            view.RegisterForEvent("SXRequestState", new Action(PushAll));
            view.RegisterForEvent("SXWelcomeSeen", new Action(Welcome.Acknowledge));
        }

        internal static void Inject(ViewManager vm)
        {
            try
            {
                if (_script == null)
                {
                    using (var s = typeof(Menu).Assembly.GetManifestResourceStream("SocialExtensions.inject.js"))
                    using (var r = new StreamReader(s))
                        _script = r.ReadToEnd();
                }
                _internalView = _internalView ?? AccessTools.Property(typeof(CohtmlControlledViewWrapper), "InternalView");
                var raw = (cohtml.Net.View)_internalView.GetValue(vm.cohtmlView.View);
                raw.ExecuteScript(_script);
                // The script asks for state itself via SXRequestState once its handlers are in place.
            }
            catch (Exception e)
            {
                MelonLogger.Error("Failed to add Social Extensions to the main menu: " + e);
            }
        }

        // ---------------- JS -> C# ----------------

        private static float _lastSelfRefresh = -100f;

        private static void OnRequestDecorations(string userId, bool isLocal)
        {
            if (string.IsNullOrEmpty(userId) || userId.Length > 64) return;
            if (isLocal || userId == Session.UserId)
            {
                PushDecoration(userId, _selfBannerUrl, _selfBannerId, false);
                // Pick up changes made elsewhere (a moderator lifting the wait, removing the banner, a ban...).
                if (isLocal && Session.IsVerified && UnityEngine.Time.realtimeSinceStartup - _lastSelfRefresh > 5f)
                {
                    _lastSelfRefresh = UnityEngine.Time.realtimeSinceStartup;
                    RefreshSelf();
                }
                return;
            }
            Decorations.Get(userId, d => PushDecoration(userId, d?.BannerUrl ?? "", d?.BannerImageId ?? "", d != null));
        }

        /// <summary>Player lists (instance details, profile activity): banners for every row, batched.</summary>
        private static void OnRequestListDecorations(string idsJson)
        {
            if (string.IsNullOrEmpty(idsJson) || idsJson.Length > 64 * 1024) return;
            List<string> ids;
            try { ids = JsonConvert.DeserializeObject<List<string>>(idsJson); }
            catch (JsonException) { return; }
            if (ids == null) return;
            var valid = new List<string>();
            var seen = new HashSet<string>();
            foreach (var raw in ids)
            {
                if (raw == null || raw.Length != 36 || !Guid.TryParse(raw, out _)) continue;
                if (!seen.Add(raw)) continue;
                if (raw == Session.UserId)
                {
                    if (_selfBannerUrl.Length > 0) PushDecoration(raw, _selfBannerUrl, _selfBannerId, false);
                    continue;
                }
                valid.Add(raw);
                if (valid.Count >= 500) break;
            }
            Decorations.GetMany(valid, (id, d) => PushDecoration(id, d.BannerUrl, d.BannerImageId ?? "", true));
        }

        private static void OnReportImage(string imageId, string reason)
        {
            if (!Session.IsVerified || string.IsNullOrEmpty(imageId) || imageId.Length != 22) return;
            switch (reason)
            {
                case "sexual": case "violence": case "hate": case "harassment":
                case "personal_info": case "impersonation": case "spam": case "other":
                    break;
                default: return;
            }
            Task.Run(async () =>
            {
                var r = await SxApi.Post("/api/v1/reports", new { imageId, reason, note = "" }).ConfigureAwait(false);
                if (r.Ok) SocialExtensionsMod.Notify((string)r.Body?["status"] == "already_reported" ? "You already reported this." : "Thanks, the report was sent to the moderators.");
                else SocialExtensionsMod.NotifyError(r.ErrorCode == "banned" ? "You can't send reports." : "Couldn't send the report (" + r.ErrorCode + ").");
            });
        }

        private static void OnRemoveBanner()
        {
            if (!Session.IsVerified) return;
            Task.Run(async () =>
            {
                var r = await SxApi.Delete("/api/v1/me/banner").ConfigureAwait(false);
                SocialExtensionsMod.RunOnMain(() =>
                {
                    if (r.Ok) SocialExtensionsMod.Notify("Banner removed.");
                    else SocialExtensionsMod.NotifyError("Couldn't remove the banner (" + r.ErrorCode + ").");
                    RefreshSelf();
                });
            });
        }

        // ---------------- C# -> JS ----------------

        public static void PushAll()
        {
            PushConfig();
            PushStatuses();
            PushSelfState();
            PushWelcome();
        }

        /// <summary>Shows the one-time welcome popup if one is waiting. Safe to repeat: the menu ignores it while open.</summary>
        private static void PushWelcome()
        {
            if (!Ready || Welcome.PendingJson == null) return;
            ViewManager.Instance.cohtmlView.View.TriggerEvent("SXWelcome", Welcome.PendingJson);
        }

        public static void PushConfig()
        {
            if (!Ready) return;
            ViewManager.Instance.cohtmlView.View.TriggerEvent("SXConfig", SocialExtensionsMod.ColorFriendStatuses.Value);
        }

        public static void PushStatuses()
        {
            if (!Ready) return;
            ViewManager.Instance.cohtmlView.View.TriggerEvent("SXStatuses", JsonConvert.SerializeObject(Presence.FriendStatuses));
        }

        private static void PushSelfState()
        {
            if (!Ready) return;
            ViewManager.Instance.cohtmlView.View.TriggerEvent("SXSelfState", _selfStateJson);
            if (Session.UserId != null)
                PushDecoration(Session.UserId, _selfBannerUrl, _selfBannerId, false);
        }

        private static void PushDecoration(string userId, string url, string imageId, bool canReport)
        {
            if (!Ready) return;
            if (url.Length > 0 && !SxApi.IsTrustedImageUrl(url)) url = "";
            ViewManager.Instance.cohtmlView.View.TriggerEvent("SXDecoration", userId, url, imageId ?? "", canReport && url.Length > 0);
        }

        /// <summary>Main thread. Re-reads our own state from the server and updates the own-profile page.</summary>
        public static void RefreshSelf()
        {
            if (!Session.IsVerified)
            {
                SetSelfState(false, "", "", false, NotConnectedMessage());
                return;
            }
            Task.Run(async () =>
            {
                var r = await SxApi.Get("/api/v1/me").ConfigureAwait(false);
                SocialExtensionsMod.RunOnMain(() => ApplyMe(r));
            });
        }

        private static string NotConnectedMessage() =>
            SxApi.BaseUrl == null ? "Social Extensions: server unavailable." : "Social Extensions: connecting…";

        private static void ApplyMe(ApiResult r)
        {
            if (!r.Ok || r.Body == null)
            {
                SetSelfState(false, "", "", false, "Social Extensions: couldn't reach the server.");
                return;
            }
            var me = r.Body;
            var maxBytes = (long?)me["limits"]?["maxBytes"];
            if (maxBytes > 0) BannerUpload.MaxBytes = maxBytes.Value;

            string url = "", id = "", message = "";
            var banner = me["banner"] as JObject;
            if (banner != null)
            {
                var status = (string)banner["status"];
                var u = banner["url"]?.Type == JTokenType.String ? (string)banner["url"] : null;
                if (u != null && SxApi.IsTrustedImageUrl(u))
                {
                    url = u;
                    id = (string)banner["imageId"] ?? "";
                }
                if (status == "hidden") message = "Your banner is hidden while moderators review reports about it.";
            }

            bool banned = (bool?)me["banned"] ?? false;
            bool canUpload = (bool?)me["upload"]?["allowed"] ?? false;
            if (banned) message = "You are banned from Social Extensions images.";
            else if (!canUpload)
            {
                switch ((string)me["upload"]?["reason"])
                {
                    case "unconfirmed":
                        message = "Banner uploads unlock once another Social Extensions user sees you in an instance without the New User tag.";
                        break;
                    case "new_user":
                        message = "Banner uploads unlock once CVR's New User tag is gone.";
                        break;
                    case "wait_period":
                        var at = (long?)me["upload"]?["unlockAt"];
                        message = at.HasValue
                            ? "Banner uploads unlock " + DateTimeOffset.FromUnixTimeSeconds(at.Value).ToLocalTime().ToString("MMM d, HH:mm") + "."
                            : "Banner uploads unlock in a few days.";
                        break;
                }
            }
            SetSelfState(true, url, id, canUpload, message);
            Welcome.Consider(Session.UserId, me);
            PushWelcome();
        }

        private static void SetSelfState(bool connected, string bannerUrl, string bannerId, bool canUpload, string message)
        {
            _selfBannerUrl = bannerUrl;
            _selfBannerId = bannerId;
            _selfStateJson = JsonConvert.SerializeObject(new
            {
                connected,
                canUpload,
                hasBanner = bannerUrl.Length > 0,
                message,
            });
            PushSelfState();
        }
    }

    [HarmonyPatch]
    internal static class MenuPatches
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ViewManager), "OnReadyForBindings")]
        private static void ReadyForBindings(ViewManager __instance)
        {
            try { Menu.RegisterEvents(__instance); }
            catch (Exception e) { MelonLogger.Error("Failed to register menu events: " + e); }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ViewManager), "OnFinishedLoad")]
        private static void FinishedLoad(ViewManager __instance) => Menu.Inject(__instance);

        // The game's upload overlay Cancel button also cancels our banner drop.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ViewManager), "CancelUploadOverlay")]
        private static void CancelUploadOverlay() => BannerUpload.Cancel();
    }
}
