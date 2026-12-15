using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using ABI_RC.Core.InteractionSystem;
using ABI_RC.Core.Networking.API.Responses;
using ABI_RC.Core.Networking.IO.Social;
using ABI_RC.Core.Player;
using ABI_RC.Systems.GameEventSystem;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(SocialExtensions.SocialExtensionsMod), "Social Extensions", SocialExtensions.SocialExtensionsMod.Version, "Kneesox")]
[assembly: MelonGame("ChilloutVR", "ChilloutVR")]

namespace SocialExtensions
{
    public enum DecorationVisibility
    {
        /// <summary>Show nobody's decorations (except your own on your own profile).</summary>
        Nobody,
        /// <summary>Only your CVR friends' decorations.</summary>
        Friends,
        /// <summary>Friends, plus whoever is in your current instance.</summary>
        FriendsAndInstance,
        /// <summary>Everyone's.</summary>
        Everyone,
    }

    public class SocialExtensionsMod : MelonMod
    {
        public const string Version = "1.5.0";

        /// <summary>
        /// The Social Extensions server. Fixed on purpose: it isn't a setting, so nobody can point the mod (and the
        /// image exception it adds to the menu) at another host.
        /// </summary>
        internal const string ServerUrl = "https://socialext.kneesox.moe";
        internal static MelonPreferences_Entry<DecorationVisibility> ShowDecorationsFrom;
        internal static MelonPreferences_Entry<bool> ShareInviteStatus;
        internal static MelonPreferences_Entry<bool> ColorFriendStatuses;
        internal static MelonPreferences_Entry<int> AfkMinutes;

        private static readonly ConcurrentQueue<Action> MainThread = new ConcurrentQueue<Action>();

        private static string _loggedInUserId;
        private static float _nextVerifyAttempt = -1f;
        private static int _verifyFailures;

        public override void OnInitializeMelon()
        {
            var cat = MelonPreferences.CreateCategory("SocialExtensions", "Social Extensions");
            ShowDecorationsFrom = cat.CreateEntry("ShowDecorationsFrom", DecorationVisibility.Friends, "Show decorations from",
                "Whose profile banners you see: Nobody, Friends, FriendsAndInstance or Everyone. Your own is always shown to you.");
            ShareInviteStatus = cat.CreateEntry("ShareInviteStatus", true, "Share invite status with friends",
                "Publish your status (AutoAccept invite mode, or Away when you're idle) to mutual friends who also use Social Extensions.");
            ColorFriendStatuses = cat.CreateEntry("ColorFriendStatuses", true, "Colour friend statuses",
                "Friends list dots: Ask / Select = green, All = cyan, Away = yellow, DND = red, offline = grey.");
            AfkMinutes = cat.CreateEntry("AfkMinutes", 10, "Away after (minutes)",
                "Show you as Away to friends after this many minutes without input (or with the game's AFK on). 0 = never. Do Not Disturb is kept as it is.");

            ShowDecorationsFrom.OnEntryValueChanged.Subscribe((_, _) => RunOnMain(Decorations.ClearCache));
            ColorFriendStatuses.OnEntryValueChanged.Subscribe((_, _) => RunOnMain(Menu.PushConfig));
            ShareInviteStatus.OnEntryValueChanged.Subscribe((_, _) => RunOnMain(Presence.ForcePublish));
            AfkMinutes.OnEntryValueChanged.Subscribe((_, _) => RunOnMain(Presence.ForcePublish));

            if (!SxApi.SetBaseUrl(ServerUrl))
                MelonLogger.Error($"Built-in server URL \"{ServerUrl}\" is invalid; online features are off.");

            CVRGameEventSystem.Authentication.OnLogin.AddListener(OnLogin);
            CVRGameEventSystem.Authentication.OnLogout.AddListener(OnLogout);
            CVRGameEventSystem.Player.OnJoinEntity.AddListener(_ => Sightings.Schedule(15f));
            Friends.OnFriendListUpdated += () => RunOnMain(Presence.OnFriendListUpdated);

            BannerUpload.Init();
        }

        public override void OnUpdate()
        {
            while (MainThread.TryDequeue(out var a))
            {
                try { a(); }
                catch (Exception e) { MelonLogger.Error(e); }
            }

            float now = Time.unscaledTime;
            Afk.Tick(now);
            if (_nextVerifyAttempt >= 0f && now >= _nextVerifyAttempt)
            {
                _nextVerifyAttempt = -1f;
                StartVerification();
            }
            if (Session.IsVerified)
            {
                Presence.Tick(now);
                Sightings.Tick(now);
            }
        }

        // ---------------- Lifecycle ----------------

        private static void OnLogin(UserAuthResponse data)
        {
            _loggedInUserId = data?.UserId;
            _verifyFailures = 0;
            Session.Clear();
            Decorations.ClearCache();
            Presence.Reset();
            Welcome.Reset();
            Menu.RefreshSelf(); // shows "connecting…" instead of the previous account's state
            Menu.PushAll();
            StartVerification();
        }

        private static void OnLogout()
        {
            _loggedInUserId = null;
            _nextVerifyAttempt = -1f;
            Session.Clear();
            Decorations.ClearCache();
            Presence.Reset();
            Welcome.Reset();
            Menu.RefreshSelf();
            Menu.PushAll();
        }

        private static void StartVerification()
        {
            var userId = _loggedInUserId;
            if (userId == null || SxApi.BaseUrl == null) return;
            Task.Run(async () =>
            {
                bool ok = await Session.EnsureAsync(userId).ConfigureAwait(false);
                RunOnMain(() =>
                {
                    if (_loggedInUserId != userId) return; // logged out / switched account meanwhile
                    if (ok)
                    {
                        _verifyFailures = 0;
                        Presence.OnVerified();
                        Sightings.Schedule(30f);
                        Menu.RefreshSelf();
                    }
                    else if (++_verifyFailures < 4)
                    {
                        // Back off: 2, 4, 8 minutes. Each attempt briefly edits the bio, so don't hammer.
                        _nextVerifyAttempt = Time.unscaledTime + 60f * (1 << _verifyFailures);
                    }
                    else
                    {
                        MelonLogger.Warning("Giving up on verification for this session. Check the server status.");
                    }
                    Menu.PushAll();
                });
            });
        }

        // ---------------- Helpers ----------------

        internal static void RunOnMain(Action a) => MainThread.Enqueue(a);

        /// <summary>Shows a short HUD/menu notification. Safe from any thread.</summary>
        internal static void Notify(string message) => RunOnMain(() =>
        {
            try { ViewManager.Instance?.NotifyUser("Social Extensions", message, 5f); }
            catch (Exception) { MelonLogger.Msg(message); }
        });

        internal static void NotifyError(string message) => RunOnMain(() =>
        {
            try { ViewManager.Instance?.NotifyUserAlert("Social Extensions", "Social Extensions", message); }
            catch (Exception) { MelonLogger.Warning(message); }
        });

        internal static bool IsFriend(string userId) => Friends.FriendsWith(userId);

        internal static bool IsInMyInstance(string userId)
        {
            var mgr = CVRPlayerManager.Instance;
            if (mgr == null) return false;
            foreach (var p in mgr.NetworkPlayers)
                if (p != null && p.Uuid == userId) return true;
            return false;
        }
    }
}
