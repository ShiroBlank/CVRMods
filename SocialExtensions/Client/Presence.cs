using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using ABI_RC.Core.Networking.IO.Social;
using HarmonyLib;
using MelonLoader;
using Newtonsoft.Json.Linq;

namespace SocialExtensions
{
    /// <summary>
    /// Detailed invite status (from the AutoAccept mod) shared only with mutual friends via our server.
    /// We read AutoAccept's MelonPref by name, so there is no compile-time dependency on it.
    /// </summary>
    internal static class Presence
    {
        private const float StatusCheckInterval = 5f;     // cheap: reads a MelonPref
        private const float HeartbeatInterval = 300f;     // server treats >15 min as stale
        private const float FriendStatusInterval = 60f;

        private static readonly FieldInfo FriendsInfoField = AccessTools.Field(typeof(Friends), "CurrentFriendsInfo");

        private static float _nextStatusCheck, _nextHeartbeat, _nextFriendPoll;
        private static string _published;      // last status sent ("" = none sent yet, null = cleared)
        private static bool _publishedOnce;
        private static string _friendsHash;
        private static bool _friendsDirty = true;
        private static bool _busy;
        private static int _gen; // bumped by Reset so late responses from an old session are ignored

        /// <summary>userId -> ask | all | select | dnd | away, for mutual friends who share it.</summary>
        internal static Dictionary<string, string> FriendStatuses { get; private set; } = new Dictionary<string, string>();

        public static void Reset()
        {
            _gen++;
            _busy = false;
            _published = null;
            _publishedOnce = false;
            _friendsHash = null;
            _friendsDirty = true;
            FriendStatuses = new Dictionary<string, string>();
            _nextStatusCheck = _nextHeartbeat = _nextFriendPoll = 0f;
        }

        public static void OnVerified()
        {
            _publishedOnce = false;
            _friendsDirty = true;
            _nextStatusCheck = _nextFriendPoll = 0f;
        }

        public static void OnFriendListUpdated() => _friendsDirty = true;

        public static void ForcePublish() => _publishedOnce = false;

        /// <summary>Maps AutoAccept's invite_status to our wire value. Null when AutoAccept isn't installed.</summary>
        internal static string ReadAutoAcceptStatus()
        {
            MelonPreferences_Entry entry;
            try { entry = MelonPreferences.GetEntry("AutoAccept", "invite_status"); }
            catch (Exception) { return null; }
            switch (entry?.BoxedValue?.ToString())
            {
                case "Ask": return "ask";
                case "AllFriends": return "all";
                case "SelectCategories": return "select";
                case "DoNotDisturb": return "dnd";
                default: return null;
            }
        }

        /// <summary>
        /// What to publish: Away while idle (works without AutoAccept too), otherwise the AutoAccept mode.
        /// Do Not Disturb is never replaced: it was set on purpose, and red says more than yellow.
        /// </summary>
        internal static string CurrentStatus()
        {
            string mode = ReadAutoAcceptStatus();
            if (mode != "dnd" && Afk.IsAway) return "away";
            return mode;
        }

        /// <summary>Current CVR friend ids. Main thread only (reads the game's dictionary).</summary>
        internal static List<string> CurrentFriendIds()
        {
            if (FriendsInfoField?.GetValue(null) is IDictionary dict)
                return dict.Keys.Cast<object>().Select(k => k?.ToString()).Where(k => !string.IsNullOrEmpty(k)).ToList();
            return new List<string>();
        }

        public static void Tick(float now)
        {
            if (_busy) return;

            if (now >= _nextStatusCheck)
            {
                _nextStatusCheck = now + StatusCheckInterval;
                string want = SocialExtensionsMod.ShareInviteStatus.Value ? CurrentStatus() : null;
                if (!_publishedOnce || want != _published || (want != null && now >= _nextHeartbeat))
                {
                    _nextHeartbeat = now + HeartbeatInterval;
                    Publish(want);
                    return;
                }
            }

            if (_friendsDirty)
            {
                _friendsDirty = false;
                var ids = CurrentFriendIds();
                ids.Sort(StringComparer.Ordinal);
                var hash = string.Join(",", ids);
                if (hash != _friendsHash) UploadFriends(ids, hash);
                _nextFriendPoll = 0f; // friends changed: refresh statuses soon
                return;
            }

            if (now >= _nextFriendPoll)
            {
                _nextFriendPoll = now + FriendStatusInterval;
                PollFriendStatuses(CurrentFriendIds());
            }
        }

        private static void Publish(string status)
        {
            _busy = true;
            int gen = _gen;
            Task.Run(async () =>
            {
                var r = await SxApi.Put("/api/v1/me/presence", new { inviteStatus = status }).ConfigureAwait(false);
                SocialExtensionsMod.RunOnMain(() =>
                {
                    if (gen != _gen) return;
                    _busy = false;
                    if (r.Ok)
                    {
                        _published = status;
                        _publishedOnce = true;
                    }
                    else
                    {
                        _nextStatusCheck = UnityEngine.Time.unscaledTime + 60f; // server trouble: back off
                    }
                });
            });
        }

        private static void UploadFriends(List<string> ids, string hash)
        {
            _busy = true;
            int gen = _gen;
            Task.Run(async () =>
            {
                var r = await SxApi.Put("/api/v1/me/friends", new { friendIds = ids.Take(5000).ToList() }).ConfigureAwait(false);
                SocialExtensionsMod.RunOnMain(() =>
                {
                    if (gen != _gen) return;
                    _busy = false;
                    if (r.Ok) _friendsHash = hash;
                    else _friendsDirty = true; // retry on a later tick
                });
            });
        }

        private static void PollFriendStatuses(List<string> ids)
        {
            if (ids.Count == 0)
            {
                FriendStatuses = new Dictionary<string, string>();
                Menu.PushStatuses();
                return;
            }
            _busy = true;
            int gen = _gen;
            Task.Run(async () =>
            {
                var merged = new Dictionary<string, string>();
                bool anyOk = false;
                foreach (var chunk in SxApi.Chunk(ids, 500))
                {
                    var r = await SxApi.Post("/api/v1/presence/query", new { userIds = chunk }).ConfigureAwait(false);
                    if (!r.Ok || !(r.Body?["statuses"] is JObject statuses)) continue;
                    anyOk = true;
                    foreach (var p in statuses.Properties())
                    {
                        var v = p.Value.Type == JTokenType.String ? (string)p.Value : null;
                        if (v == "ask" || v == "all" || v == "select" || v == "dnd" || v == "away") merged[p.Name] = v;
                    }
                }
                SocialExtensionsMod.RunOnMain(() =>
                {
                    if (gen != _gen) return;
                    _busy = false;
                    if (!anyOk) return;
                    FriendStatuses = merged;
                    Menu.PushStatuses();
                });
            });
        }
    }
}
