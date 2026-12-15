using ABI_RC.Core.IO;
using HarmonyLib;

namespace SocialExtensions
{
    /// <summary>
    /// The game's menu only loads remote images from an allowlist (files.chilloutvr.net and Discord avatars),
    /// so it can't be used to grab IPs. We add exactly one more thing: image URLs on the configured Social
    /// Extensions server, in the exact shape that server produces (&lt;server&gt;/i/&lt;22-char id&gt;.png|jpg).
    /// Nothing else is widened.
    /// </summary>
    [HarmonyPatch(typeof(ImageCache), nameof(ImageCache.ShouldProcessImage))]
    internal static class ImageAllowlistPatch
    {
        private static void Postfix(string url, ref bool __result)
        {
            if (!__result && SxApi.IsTrustedImageUrl(url)) __result = true;
        }
    }
}
