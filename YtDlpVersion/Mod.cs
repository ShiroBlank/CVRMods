using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ABI_RC.Core.Savior;
using ABI_RC.VideoPlayer;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using UnityEngine.Networking;

[assembly: MelonInfo(typeof(YtDlpVersion.YtDlpVersionMod), "YtDlpVersion", "1.0.1", "Kneesox")]
[assembly: MelonGame("ChilloutVR", "ChilloutVR")]

namespace YtDlpVersion
{
    public enum YtDlpChannel
    {
        /// <summary>Whatever URL CVR's servers hand out at login (vanilla behaviour).</summary>
        GameDefault,
        /// <summary>Latest release from github.com/yt-dlp/yt-dlp.</summary>
        Stable,
        /// <summary>Latest release from github.com/yt-dlp/yt-dlp-nightly-builds.</summary>
        Nightly,
        /// <summary>A specific release tag (stable or nightly), set in Version.</summary>
        Version,
        /// <summary>Any direct download URL, set in CustomUrl.</summary>
        CustomUrl,
    }

    public class YtDlpVersionMod : MelonMod
    {
        private const string StableRepo = "yt-dlp/yt-dlp";
        private const string NightlyRepo = "yt-dlp/yt-dlp-nightly-builds";
        private const string ExeAsset = "yt-dlp.exe";
        private const string SumsAsset = "SHA2-256SUMS";
        private const int VersionListSize = 10;

        internal static MelonPreferences_Category Category;
        private static MelonPreferences_Entry<YtDlpChannel> _channel;
        private static MelonPreferences_Entry<string> _version;
        private static MelonPreferences_Entry<string> _customUrl;
        private static MelonPreferences_Entry<string> _customHashUrl;
        private static MelonPreferences_Entry<bool> _forceRedownload;
        private static MelonPreferences_Entry<string[]> _stableVersions;
        private static MelonPreferences_Entry<string[]> _nightlyVersions;

        // URLs CVR's login response gave us, so GameDefault can be (re)applied mid-session.
        internal static string GameExeUrl, GameHashUrl;

        private static bool _running, _rerunRequested;
        private static float _applyAt = -1f;
        private static MethodInfo _setVideoResolverPath;

        public override void OnInitializeMelon()
        {
            Category = MelonPreferences.CreateCategory("YtDlpVersion", "yt-dlp Version");

            _channel = Category.CreateEntry("Channel", YtDlpChannel.Stable, "Channel",
                "Which yt-dlp the game downloads on launch.\n" +
                "GameDefault = whatever CVR provides (vanilla)\n" +
                "Stable      = latest stable release\n" +
                "Nightly     = latest nightly build\n" +
                "Version     = the release tag in 'Version' (pick one from AvailableStableVersions / AvailableNightlyVersions)\n" +
                "CustomUrl   = the file at 'CustomUrl'");
            _version = Category.CreateEntry("Version", "", "Version",
                "Release tag used when Channel = Version, e.g. \"2026.12.06\" (stable) or \"2026.12.10.232943\" (nightly).\n" +
                "Older tags not shown in the lists below work too.");
            _customUrl = Category.CreateEntry("CustomUrl", "", "Custom URL",
                "Direct download URL of a Windows yt-dlp .exe, used when Channel = CustomUrl.");
            _customHashUrl = Category.CreateEntry("CustomHashUrl", "", "Custom hash URL",
                "Optional, for Channel = CustomUrl: a SHA2-256SUMS-style file or a bare SHA-256 hash.\n" +
                "When set, the download is verified against it. When empty, the file is only re-downloaded if CustomUrl changes.");
            _forceRedownload = Category.CreateEntry("ForceRedownload", false, "Force redownload",
                "Set to true to download again on next launch (or right away in-game). Resets itself to false.");
            _stableVersions = Category.CreateEntry("AvailableStableVersions", Array.Empty<string>(), "Available stable versions",
                "Read-only: the last 10 stable tags, refreshed from GitHub every launch (newest first).");
            _nightlyVersions = Category.CreateEntry("AvailableNightlyVersions", Array.Empty<string>(), "Available nightly versions",
                "Read-only: the last 10 nightly tags, refreshed from GitHub every launch (newest first).");

            // Settings edited while the game runs take effect shortly after (debounced, so typing a URL in a
            // prefs UI doesn't start a download per keystroke).
            _channel.OnEntryValueChanged.Subscribe((_, _) => ScheduleApply());
            _version.OnEntryValueChanged.Subscribe((_, _) => ScheduleApply());
            _customUrl.OnEntryValueChanged.Subscribe((_, _) => ScheduleApply());
            _customHashUrl.OnEntryValueChanged.Subscribe((_, _) => ScheduleApply());
            _forceRedownload.OnEntryValueChanged.Subscribe((_, now) => { if (now) ScheduleApply(); });

            _setVideoResolverPath = AccessTools.PropertySetter(typeof(YoutubeDl), nameof(YoutubeDl.VideoResolverPath));
        }

        public override void OnLateInitializeMelon()
        {
            MelonCoroutines.Start(RefreshVersionLists());
        }

        public override void OnUpdate()
        {
            if (_applyAt < 0f || Time.unscaledTime < _applyAt) return;
            _applyAt = -1f;
            // Before login there are no game URLs yet and the game will call us itself.
            if (GameExeUrl == null && _channel.Value == YtDlpChannel.GameDefault) return;
            if (GameExeUrl == null && YoutubeDl.VideoResolverPath == null) return;
            MelonCoroutines.Start(UpdateResolver());
        }

        private static void ScheduleApply() => _applyAt = Time.unscaledTime + 2f;

        // ---------------- Picking the source ----------------

        private struct Source
        {
            public string Label, ExeUrl, HashUrl;
        }

        private static string Latest(string repo, string asset) =>
            $"https://github.com/{repo}/releases/latest/download/{asset}";

        private static string Tagged(string repo, string tag, string asset) =>
            $"https://github.com/{repo}/releases/download/{Uri.EscapeDataString(tag)}/{asset}";

        private static bool TryGetSource(out Source src)
        {
            src = default;
            switch (_channel.Value)
            {
                case YtDlpChannel.GameDefault:
                    if (string.IsNullOrEmpty(GameExeUrl)) return false;
                    src = new Source { Label = "game default", ExeUrl = GameExeUrl, HashUrl = GameHashUrl };
                    return true;

                case YtDlpChannel.Stable:
                    src = new Source { Label = "latest stable", ExeUrl = Latest(StableRepo, ExeAsset), HashUrl = Latest(StableRepo, SumsAsset) };
                    return true;

                case YtDlpChannel.Nightly:
                    src = new Source { Label = "latest nightly", ExeUrl = Latest(NightlyRepo, ExeAsset), HashUrl = Latest(NightlyRepo, SumsAsset) };
                    return true;

                case YtDlpChannel.Version:
                {
                    string tag = (_version.Value ?? "").Trim();
                    if (tag.Length == 0)
                    {
                        MelonLogger.Error("Channel is Version but 'Version' is empty. Pick a tag from AvailableStableVersions / AvailableNightlyVersions.");
                        return false;
                    }
                    // Stable tags are YYYY.MM.DD(.N for re-releases is rare); nightly tags are YYYY.MM.DD.HHMMSS.
                    bool nightly = Regex.IsMatch(tag, @"^\d{4}\.\d{2}\.\d{2}\.\d{6}$")
                                   || (_nightlyVersions.Value?.Contains(tag) ?? false);
                    string repo = nightly ? NightlyRepo : StableRepo;
                    src = new Source
                    {
                        Label = (nightly ? "nightly " : "stable ") + tag,
                        ExeUrl = Tagged(repo, tag, ExeAsset),
                        HashUrl = Tagged(repo, tag, SumsAsset),
                    };
                    return true;
                }

                case YtDlpChannel.CustomUrl:
                {
                    string url = (_customUrl.Value ?? "").Trim();
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
                    {
                        MelonLogger.Error($"Channel is CustomUrl but 'CustomUrl' is not a valid http(s) URL: \"{url}\"");
                        return false;
                    }
                    string hash = (_customHashUrl.Value ?? "").Trim();
                    src = new Source { Label = "custom URL", ExeUrl = url, HashUrl = hash.Length == 0 ? null : hash };
                    return true;
                }
            }
            return false;
        }

        // ---------------- Download / verify / install ----------------

        /// <summary>Replacement for YoutubeDl.UpdateYoutubeDl.</summary>
        internal static IEnumerator UpdateResolver()
        {
            if (_running) { _rerunRequested = true; yield break; }
            _running = true;
            try
            {
                do
                {
                    _rerunRequested = false;
                    var inner = UpdateResolverOnce();
                    while (true)
                    {
                        object current;
                        try
                        {
                            if (!inner.MoveNext()) break;
                            current = inner.Current;
                        }
                        catch (Exception e)
                        {
                            MelonLogger.Error("yt-dlp update failed: " + e);
                            break;
                        }
                        yield return current;
                    }
                } while (_rerunRequested);
            }
            finally
            {
                _running = false;
            }
        }

        private static IEnumerator UpdateResolverOnce()
        {
            string exePath = Path.Combine(MetaPort.APPLICATION_DATAPATH, YoutubeDl.VideoUrlResolverFileName + ".exe");
            string sourcePath = exePath + ".source";
            string tempPath = exePath + ".download";

            if (File.Exists(exePath) && (File.GetAttributes(exePath) & FileAttributes.ReadOnly) != 0)
            {
                MelonLogger.Warning($"{exePath} is read-only, leaving it alone (same as the game does).");
                SetResolverPath(exePath);
                yield break;
            }

            if (!TryGetSource(out var src))
            {
                if (File.Exists(exePath)) SetResolverPath(exePath);
                yield break;
            }

            bool force = _forceRedownload.Value;

            // 1. What hash should the file have?
            string hashListText = null;
            string expectedHash = null;
            if (!string.IsNullOrEmpty(src.HashUrl))
            {
                if (Regex.IsMatch(src.HashUrl, "^[0-9a-fA-F]{64}$"))
                {
                    expectedHash = src.HashUrl.ToLowerInvariant();
                }
                else
                {
                    using var req = UnityWebRequest.Get(src.HashUrl);
                    req.SetRequestHeader("User-Agent", "CVR-YtDlpVersion");
                    yield return req.SendWebRequest();
                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        hashListText = req.downloadHandler.text ?? "";
                        expectedHash = FindExeHash(hashListText);
                    }
                    else
                    {
                        MelonLogger.Warning($"Couldn't fetch hashes from {src.HashUrl}: {req.error}");
                        if (_channel.Value == YtDlpChannel.Version && req.responseCode == 404)
                        {
                            MelonLogger.Error($"Release '{_version.Value}' doesn't seem to exist. Keeping the current yt-dlp.");
                            if (File.Exists(exePath)) SetResolverPath(exePath);
                            yield break;
                        }
                    }
                }
            }

            // 2. Is the current file already the right one?
            string currentHash = null;
            if (File.Exists(exePath))
            {
                var t = Task.Run(() => Sha256(exePath));
                while (!t.IsCompleted) yield return null;
                currentHash = t.IsFaulted ? null : t.Result;
            }
            string previousSource = File.Exists(sourcePath) ? SafeRead(sourcePath) : null;

            if (!force && currentHash != null)
            {
                bool upToDate;
                if (expectedHash != null) upToDate = currentHash == expectedHash;
                else if (hashListText != null) upToDate = hashListText.ToLowerInvariant().Contains(currentHash); // unknown list format, game's own check
                else upToDate = previousSource == src.ExeUrl; // no hash available: only redownload when the URL changes

                if (upToDate)
                {
                    MelonLogger.Msg($"yt-dlp is up to date ({src.Label}).");
                    if (previousSource != src.ExeUrl) SafeWrite(sourcePath, src.ExeUrl);
                    SetResolverPath(exePath);
                    yield break;
                }
            }

            // 3. Download to a temp file, verify, then swap in.
            MelonLogger.Msg($"Downloading yt-dlp ({src.Label}) from {src.ExeUrl}");
            SafeDelete(tempPath);
            using (var dl = UnityWebRequest.Get(src.ExeUrl))
            {
                dl.SetRequestHeader("User-Agent", "CVR-YtDlpVersion");
                dl.downloadHandler = new DownloadHandlerFile(tempPath) { removeFileOnAbort = true };
                yield return dl.SendWebRequest();
                if (dl.result != UnityWebRequest.Result.Success)
                {
                    MelonLogger.Error($"Download failed ({dl.responseCode}): {dl.error}. Keeping the current yt-dlp.");
                    SafeDelete(tempPath);
                    if (File.Exists(exePath)) SetResolverPath(exePath);
                    yield break;
                }
            }

            var ht = Task.Run(() => Sha256(tempPath));
            while (!ht.IsCompleted) yield return null;
            string newHash = ht.IsFaulted ? null : ht.Result;

            string problem = null;
            if (newHash == null) problem = "couldn't read the downloaded file";
            else if (!LooksLikeExe(tempPath)) problem = "the download isn't a Windows executable (wrong URL?)";
            else if (expectedHash != null && newHash != expectedHash) problem = $"hash mismatch (expected {expectedHash}, got {newHash})";
            else if (expectedHash == null && hashListText != null && !hashListText.ToLowerInvariant().Contains(newHash)) problem = "hash not found in the hash list";

            if (problem != null)
            {
                MelonLogger.Error($"Rejected the downloaded yt-dlp: {problem}. Keeping the current one.");
                SafeDelete(tempPath);
                if (File.Exists(exePath)) SetResolverPath(exePath);
                yield break;
            }

            try
            {
                if (File.Exists(exePath)) File.Delete(exePath);
                File.Move(tempPath, exePath);
            }
            catch (Exception e)
            {
                // Most likely a video is being resolved right now and the exe is in use.
                MelonLogger.Error($"Couldn't replace {exePath} ({e.Message}). It'll be retried next launch.");
                SafeDelete(tempPath);
                if (File.Exists(exePath)) SetResolverPath(exePath);
                yield break;
            }

            SafeWrite(sourcePath, src.ExeUrl);
            if (force) _forceRedownload.Value = false;
            Category.SaveToFile(false);
            SetResolverPath(exePath);
            MelonLogger.Msg($"Installed yt-dlp ({src.Label}), sha256 {newHash}");
        }

        /// <summary>Finds yt-dlp.exe's hash in a SHA2-256SUMS file ("hash  name" per line), or a bare hash.</summary>
        private static string FindExeHash(string text)
        {
            var lines = text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in lines)
            {
                var parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[1].TrimStart('*') == ExeAsset && IsSha256(parts[0]))
                    return parts[0].ToLowerInvariant();
            }
            if (lines.Length == 1 && IsSha256(lines[0].Trim())) return lines[0].Trim().ToLowerInvariant();
            return null;
        }

        private static bool IsSha256(string s) => s.Length == 64 && Regex.IsMatch(s, "^[0-9a-fA-F]{64}$");

        private static string Sha256(string path)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        private static bool LooksLikeExe(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                return fs.Length > 1024 && fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
            }
            catch { return false; }
        }

        private static void SetResolverPath(string path)
        {
            try { _setVideoResolverPath?.Invoke(null, new object[] { path }); }
            catch (Exception e) { MelonLogger.Error("Couldn't set YoutubeDl.VideoResolverPath: " + e.Message); }
        }

        private static string SafeRead(string p) { try { return File.ReadAllText(p).Trim(); } catch { return null; } }
        private static void SafeWrite(string p, string s) { try { File.WriteAllText(p, s); } catch { } }
        private static void SafeDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

        // ---------------- Version lists ----------------

        private static IEnumerator RefreshVersionLists()
        {
            yield return FetchTags(StableRepo, tags => _stableVersions.Value = tags);
            yield return FetchTags(NightlyRepo, tags => _nightlyVersions.Value = tags);
            Category.SaveToFile(false);

            if (_stableVersions.Value.Length > 0)
                MelonLogger.Msg("Stable yt-dlp versions: " + string.Join(", ", _stableVersions.Value));
            if (_nightlyVersions.Value.Length > 0)
                MelonLogger.Msg("Nightly yt-dlp versions: " + string.Join(", ", _nightlyVersions.Value));
        }

        private static readonly Regex TagRegex = new Regex("\"tag_name\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);

        private static IEnumerator FetchTags(string repo, Action<string[]> onResult)
        {
            using var req = UnityWebRequest.Get($"https://api.github.com/repos/{repo}/releases?per_page={VersionListSize}");
            req.SetRequestHeader("User-Agent", "CVR-YtDlpVersion");
            req.SetRequestHeader("Accept", "application/vnd.github+json");
            yield return req.SendWebRequest();
            if (req.result != UnityWebRequest.Result.Success)
            {
                MelonLogger.Warning($"Couldn't list {repo} releases ({req.responseCode}): {req.error}. Keeping the previous list.");
                yield break;
            }
            var tags = new List<string>();
            foreach (Match m in TagRegex.Matches(req.downloadHandler.text))
            {
                if (!tags.Contains(m.Groups[1].Value)) tags.Add(m.Groups[1].Value);
                if (tags.Count >= VersionListSize) break;
            }
            if (tags.Count > 0) onResult(tags.ToArray());
        }
    }

    [HarmonyPatch]
    internal static class Patches
    {
        // private static IEnumerator UpdateYoutubeDl(string executableUrl, string hashesUrl)
        // Started from YoutubeDl.UpdateVideoResolverAndJsRuntime after login. We remember the game's URLs
        // (for Channel = GameDefault) and hand back our own coroutine instead.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(YoutubeDl), "UpdateYoutubeDl")]
        private static bool UpdateYoutubeDl_Prefix(string __0, string __1, ref IEnumerator __result)
        {
            YtDlpVersionMod.GameExeUrl = __0;
            YtDlpVersionMod.GameHashUrl = __1;
            __result = YtDlpVersionMod.UpdateResolver();
            return false;
        }
    }
}
