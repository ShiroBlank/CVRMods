using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MelonLoader;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SocialExtensions
{
    internal sealed class Decoration
    {
        public string BannerUrl;   // already validated against our server
        public string BannerImageId;
        public float FetchedAt;
    }

    /// <summary>Fetches other users' decorations, applying the viewer's visibility setting first.</summary>
    internal static class Decorations
    {
        private const float CacheSeconds = 300f;
        private static readonly Dictionary<string, Decoration> Cache = new Dictionary<string, Decoration>();
        private static readonly HashSet<string> InFlight = new HashSet<string>();

        public static void ClearCache()
        {
            Cache.Clear();
            InFlight.Clear();
        }

        public static void Invalidate(string userId) => Cache.Remove(userId);

        /// <summary>Main thread. Whether the viewer's setting allows showing this user's decorations.</summary>
        public static bool Allowed(string userId)
        {
            if (userId == Session.UserId) return true;
            switch (SocialExtensionsMod.ShowDecorationsFrom.Value)
            {
                case DecorationVisibility.Everyone: return true;
                case DecorationVisibility.Friends: return SocialExtensionsMod.IsFriend(userId);
                case DecorationVisibility.FriendsAndInstance:
                    return SocialExtensionsMod.IsFriend(userId) || SocialExtensionsMod.IsInMyInstance(userId);
                default: return false;
            }
        }

        /// <summary>
        /// Main thread. Batch version for player lists: one request per 200 users instead of one each. Calls back
        /// (main thread) once per user that has a visible banner; users without one get no callback.
        /// </summary>
        public static void GetMany(IList<string> userIds, Action<string, Decoration> callback)
        {
            if (!Session.IsVerified) return;
            var toFetch = new List<string>();
            foreach (var id in userIds)
            {
                if (!Allowed(id)) continue;
                if (Cache.TryGetValue(id, out var cached) && Time.unscaledTime - cached.FetchedAt < CacheSeconds)
                {
                    if (cached.BannerUrl != null) callback(id, cached);
                    continue;
                }
                if (InFlight.Add(id)) toFetch.Add(id);
            }
            foreach (var chunk in SxApi.Chunk(toFetch, 200))
            {
                Task.Run(async () =>
                {
                    var r = await SxApi.Post("/api/v1/decorations/query", new { userIds = chunk }).ConfigureAwait(false);
                    SocialExtensionsMod.RunOnMain(() =>
                    {
                        foreach (var id in chunk)
                        {
                            InFlight.Remove(id);
                            if (!r.Ok) continue; // try again next time the list is shown
                            var d = Parse(r.Body?["users"]?[id]?["banner"]);
                            Cache[id] = d;
                            if (d.BannerUrl != null) callback(id, d);
                        }
                    });
                });
            }
        }

        private static Decoration Parse(JToken banner)
        {
            var d = new Decoration { FetchedAt = Time.unscaledTime };
            var url = banner?["url"]?.Type == JTokenType.String ? (string)banner["url"] : null;
            var imageId = banner?["imageId"]?.Type == JTokenType.String ? (string)banner["imageId"] : null;
            if (url == null) return d;
            if (SxApi.IsTrustedImageUrl(url) && imageId != null && imageId.Length == 22
                && url.EndsWith("/i/" + imageId + url.Substring(url.LastIndexOf('.')), StringComparison.Ordinal))
            {
                d.BannerUrl = url;
                d.BannerImageId = imageId;
            }
            else
            {
                MelonLogger.Warning("Ignored a banner URL that isn't on the configured server.");
            }
            return d;
        }

        /// <summary>Main thread. Calls back (on the main thread) with the decoration, or null for none/not allowed.</summary>
        public static void Get(string userId, Action<Decoration> callback)
        {
            if (!Session.IsVerified || !Allowed(userId))
            {
                callback(null);
                return;
            }
            if (Cache.TryGetValue(userId, out var cached) && Time.unscaledTime - cached.FetchedAt < CacheSeconds)
            {
                callback(cached.BannerUrl == null ? null : cached);
                return;
            }
            if (!InFlight.Add(userId)) return; // the pending request will push its result to the menu
            Task.Run(async () =>
            {
                var r = await SxApi.Post("/api/v1/decorations/query", new { userIds = new[] { userId } }).ConfigureAwait(false);
                SocialExtensionsMod.RunOnMain(() =>
                {
                    InFlight.Remove(userId);
                    if (!r.Ok)
                    {
                        callback(null);
                        return;
                    }
                    var d = Parse(r.Body?["users"]?[userId]?["banner"]);
                    Cache[userId] = d;
                    callback(d.BannerUrl == null ? null : d);
                });
            });
        }
    }
}
