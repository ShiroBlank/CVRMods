using System;
using System.IO;
using System.Threading.Tasks;
using ABI_RC.Core.Networking.API;
using ABI_RC.Core.Networking.API.Responses;
using MelonLoader;
using Newtonsoft.Json;

namespace SocialExtensions
{
    /// <summary>
    /// Proves to the Social Extensions server that this game client really is logged into the CVR account
    /// it claims, without ever sending CVR credentials anywhere:
    ///   1. server gives us a one-time code
    ///   2. we append it to our own CVR bio using the game's own API call (our credentials never leave the game)
    ///   3. server reads our public profile with its own service account and finds the code
    ///   4. we restore the bio (always), and keep a backup on disk in case the game dies mid-way.
    /// </summary>
    internal static class Session
    {
        private const int MaxBioLength = 512; // same limit the game enforces

        private sealed class SessionFile
        {
            public string ServerUrl;
            public string UserId;
            public string Token;
            public long ExpiresAt;
        }

        private sealed class BioBackup
        {
            public string UserId;
            public string OriginalBio;
            public string Code;
        }

        internal static string Dir => Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "SocialExtensions");
        private static string SessionPath => Path.Combine(Dir, "session.json");
        private static string BackupPath => Path.Combine(Dir, "bio-backup.json");

        public static string UserId { get; private set; }
        public static bool IsVerified => SxApi.Token != null && UserId != null;

        private static bool _running;

        public static void Clear()
        {
            SxApi.Token = null;
            UserId = null;
        }

        /// <summary>Restores a cached session or runs the bio challenge. Returns true when verified.</summary>
        public static async Task<bool> EnsureAsync(string userId)
        {
            if (_running) return false;
            _running = true;
            try
            {
                // 1. Cached token for this account + server?
                var cached = Read<SessionFile>(SessionPath);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (cached != null && cached.UserId == userId && cached.ServerUrl == SxApi.BaseUrl
                    && cached.Token != null && cached.ExpiresAt > now + 3600)
                {
                    SxApi.Token = cached.Token;
                    var me = await SxApi.Get("/api/v1/me").ConfigureAwait(false);
                    if (me.Ok)
                    {
                        UserId = userId;
                        return true;
                    }
                    SxApi.Token = null;
                    if (me.NetworkError) return false; // server unreachable; keep the cached token for next time
                    TryDelete(SessionPath);           // 401: token revoked or expired
                }

                // 2. Leftover from a crash mid-verification? Put the bio back first.
                await RecoverBioAsync(userId).ConfigureAwait(false);

                // 3. Fresh challenge.
                var ch = await SxApi.Post("/api/v1/auth/challenge", new { userId }).ConfigureAwait(false);
                if (!ch.Ok)
                {
                    MelonLogger.Warning($"Verification: couldn't get a challenge ({ch.ErrorCode}).");
                    return false;
                }
                var code = (string)ch.Body?["code"];
                var challengeId = (string)ch.Body?["challengeId"];
                if (string.IsNullOrEmpty(code) || !code.StartsWith("SX-") || code.Length > 32 || string.IsNullOrEmpty(challengeId))
                {
                    MelonLogger.Warning("Verification: server sent an invalid challenge.");
                    return false;
                }

                var original = await GetOwnBioAsync(userId).ConfigureAwait(false);
                if (original == null)
                {
                    MelonLogger.Warning("Verification: couldn't read your current CVR bio, not touching it.");
                    return false;
                }

                string withCode = original.Length == 0 ? code
                    : original.Length + 1 + code.Length <= MaxBioLength ? original + "\n" + code
                    : code; // bio is full: temporarily replace it entirely (the backup holds the original)

                Write(BackupPath, new BioBackup { UserId = userId, OriginalBio = original, Code = code });
                SocialExtensionsMod.Notify("Verifying your account with Social Extensions. Your bio will change for a few seconds.");

                if (!await SetOwnBioAsync(withCode).ConfigureAwait(false))
                {
                    TryDelete(BackupPath);
                    MelonLogger.Warning("Verification: couldn't update your bio.");
                    return false;
                }

                ApiResult verify;
                try
                {
                    verify = await SxApi.Post("/api/v1/auth/verify", new { challengeId }).ConfigureAwait(false);
                }
                finally
                {
                    // Always put the bio back, whatever happened above.
                    if (await SetOwnBioAsync(original).ConfigureAwait(false)) TryDelete(BackupPath);
                    else MelonLogger.Error("Couldn't restore your CVR bio! It will be retried next login. Original saved in UserData/SocialExtensions/bio-backup.json");
                }

                if (!verify.Ok)
                {
                    MelonLogger.Warning($"Verification failed ({verify.ErrorCode}).");
                    return false;
                }

                var token = (string)verify.Body?["token"];
                var verifiedId = (string)verify.Body?["userId"];
                var expiresAt = (long?)verify.Body?["expiresAt"] ?? 0;
                if (string.IsNullOrEmpty(token) || !string.Equals(verifiedId, userId, StringComparison.OrdinalIgnoreCase))
                {
                    MelonLogger.Warning("Verification: unexpected response from server.");
                    return false;
                }

                SxApi.Token = token;
                UserId = userId;
                Write(SessionPath, new SessionFile { ServerUrl = SxApi.BaseUrl, UserId = userId, Token = token, ExpiresAt = expiresAt });
                MelonLogger.Msg("Verified with the Social Extensions server.");
                return true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("Verification error: " + e);
                return false;
            }
            finally
            {
                _running = false;
            }
        }

        /// <summary>Puts the bio back after a crash, without clobbering edits the user made since.</summary>
        private static async Task RecoverBioAsync(string userId)
        {
            var b = Read<BioBackup>(BackupPath);
            if (b == null) return;
            if (b.UserId != userId || string.IsNullOrEmpty(b.Code)) return; // belongs to another account; leave it
            var current = await GetOwnBioAsync(userId).ConfigureAwait(false);
            if (current == null) return;
            if (!current.Contains(b.Code))
            {
                TryDelete(BackupPath); // already clean
                return;
            }
            string restored = current.Trim() == b.Code ? (b.OriginalBio ?? "") : current.Replace("\n" + b.Code, "").Replace(b.Code, "");
            if (await SetOwnBioAsync(restored).ConfigureAwait(false))
            {
                TryDelete(BackupPath);
                MelonLogger.Msg("Restored your CVR bio after an interrupted verification.");
            }
        }

        private static async Task<string> GetOwnBioAsync(string userId)
        {
            var resp = await ApiConnection.MakeRequest<UserDetailsResponse>(ApiConnection.ApiOperation.UserDetails, new { userID = userId }).ConfigureAwait(false);
            if (resp == null || !resp.IsSuccessStatusCode || resp.Data == null) return null;
            return resp.Data.ProfileBio ?? "";
        }

        private static async Task<bool> SetOwnBioAsync(string bio)
        {
            var resp = await ApiConnection.MakeRequest<UserDetailsResponse>(ApiConnection.ApiOperation.UpdateOurUserProfile, new { Bio = bio }).ConfigureAwait(false);
            return resp != null && resp.IsSuccessStatusCode;
        }

        public static void Forget()
        {
            Clear();
            TryDelete(SessionPath);
        }

        internal static T Read<T>(string path) where T : class
        {
            try { return File.Exists(path) ? JsonConvert.DeserializeObject<T>(File.ReadAllText(path)) : null; }
            catch (Exception) { return null; }
        }

        internal static void Write(string path, object value)
        {
            Directory.CreateDirectory(Dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(value));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
