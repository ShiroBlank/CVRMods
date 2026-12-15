using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ABI_RC.Core.Player;
using UnityEngine;

namespace SocialExtensions
{
    /// <summary>
    /// Reports which players in the current instance CVR marks as "New User". The flag only reaches other
    /// players (the game server never tells you your own), so the server combines reports from several people.
    /// </summary>
    internal static class Sightings
    {
        private const float Interval = 300f;
        private static float _nextAt = -1f;
        private static bool _busy;

        public static void Schedule(float inSeconds)
        {
            float at = Time.unscaledTime + inSeconds;
            if (_nextAt < 0f || at < _nextAt) _nextAt = at;
        }

        public static void Tick(float now)
        {
            if (_busy || _nextAt < 0f || now < _nextAt) return;
            _nextAt = now + Interval;

            var mgr = CVRPlayerManager.Instance;
            if (mgr == null) return;
            var players = new List<object>();
            var seen = new HashSet<string>();
            foreach (var p in mgr.NetworkPlayers)
            {
                if (p == null || p.PlayerDescriptor == null || string.IsNullOrEmpty(p.Uuid)) continue;
                if (p.Uuid == Session.UserId || !seen.Add(p.Uuid)) continue;
                // The raw flag from the game server's join data (CleanPlates shows the same thing via GetRankFullName()).
                players.Add(new { userId = p.Uuid, isNewUser = p.PlayerDescriptor.IsNewUser });
            }
            if (players.Count == 0) return;

            _busy = true;
            Task.Run(async () =>
            {
                foreach (var batch in Batches(players, 100))
                    await SxApi.Post("/api/v1/sightings", new { players = batch }).ConfigureAwait(false);
                SocialExtensionsMod.RunOnMain(() => _busy = false);
            });
        }

        private static IEnumerable<List<object>> Batches(List<object> items, int size)
        {
            for (int i = 0; i < items.Count; i += size) yield return items.Skip(i).Take(size).ToList();
        }
    }
}
