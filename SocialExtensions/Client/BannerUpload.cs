using System;
using System.IO;
using System.Threading.Tasks;
using ABI_RC.Core.InteractionSystem;
using ABI_RC.Core.IO.FileDragDrop;
using MelonLoader;

namespace SocialExtensions
{
    /// <summary>
    /// Banner upload through the game's own drag-and-drop system (the same one the profile picture uses).
    /// Our listener has a higher priority than the game's and only accepts drops while the user is
    /// actively setting a banner.
    /// </summary>
    internal static class BannerUpload
    {
        private static readonly FileDragDropListener Listener = new FileDragDropListener { Priority = 200, AcceptingDrops = false };
        private static bool _uploading;

        internal static long MaxBytes = 8 * 1024 * 1024; // refreshed from the server's /me

        public static void Init()
        {
            Listener.ValidExtensions.Add("png");
            Listener.ValidExtensions.Add("jpg");
            Listener.ValidExtensions.Add("jpeg");
            Listener.OnFileDrop = OnDrop;
            FileDragDropHandler.AddListener(Listener);
        }

        public static void Begin()
        {
            if (!Session.IsVerified)
            {
                SocialExtensionsMod.NotifyError("Not connected to the Social Extensions server yet.");
                return;
            }
            if (_uploading) return;
            Listener.AcceptingDrops = true;
            ShowOverlay(true, $"Drop a PNG or JPG, up to {MaxBytes / (1024 * 1024)} MB, on the game window to set your profile banner!");
        }

        /// <summary>Called when the game's overlay Cancel button is pressed (patched CancelUploadOverlay).</summary>
        public static void Cancel() => Listener.AcceptingDrops = false;

        // The game HTML-escapes this text and then shows it as plain text, so & < > " ' ( ) would appear as
        // entities (e.g. "&lpar;"). Keep overlay messages free of those characters.
        private static void ShowOverlay(bool show, string message)
        {
            var vm = ViewManager.Instance;
            if (vm == null || !vm.IsReady) return;
            vm.cohtmlView.View.TriggerEvent("uploadImageOverlay", show, message);
        }

        private static void OnDrop(string path)
        {
            // Runs on the main thread (the game's window-message hook).
            Listener.AcceptingDrops = false;
            ShowOverlay(false, "");

            byte[] data;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return;
                if (info.Length > MaxBytes)
                {
                    SocialExtensionsMod.NotifyError($"That file is too big ({info.Length / (1024 * 1024.0):0.0} MB). The limit is {MaxBytes / (1024 * 1024)} MB.");
                    return;
                }
                data = File.ReadAllBytes(path);
            }
            catch (Exception e)
            {
                SocialExtensionsMod.NotifyError("Couldn't read that file: " + e.Message);
                return;
            }

            _uploading = true;
            SocialExtensionsMod.Notify("Uploading banner…");
            var name = Path.GetFileName(path);
            Task.Run(async () =>
            {
                var r = await SxApi.UploadFile("/api/v1/me/banner", data, name).ConfigureAwait(false);
                SocialExtensionsMod.RunOnMain(() =>
                {
                    _uploading = false;
                    if (r.Ok)
                    {
                        SocialExtensionsMod.Notify("Profile banner updated!");
                        Decorations.Invalidate(Session.UserId);
                        Menu.RefreshSelf();
                    }
                    else
                    {
                        SocialExtensionsMod.NotifyError(Describe(r));
                    }
                });
            });
        }

        internal static string Describe(ApiResult r)
        {
            switch (r.ErrorCode)
            {
                case "banned": return "You are banned from uploading images.";
                case "new_user": return "New CVR accounts can't upload banners yet. Try again once the New User tag is gone.";
                case "unconfirmed": return "Banner uploads unlock once another Social Extensions user sees you in an instance without the New User tag.";
                case "wait_period": return "Uploads unlock a few days after you first connect to Social Extensions.";
                case "too_large": return "That file is too big.";
                case "too_many_uploads":
                case "rate_limited": return "Too many uploads. Try again later.";
                case "invalid_image":
                    var detail = (string)r.Body?["message"];
                    switch (detail)
                    {
                        case "UnsupportedFormat": return "Only PNG and JPG images are supported.";
                        case "TooManyPixels": return "That image is too large (max 2048×2048).";
                        case "TooLargeAfterProcessing": return "That image is too big after processing. Try a smaller one.";
                        default: return "That image couldn't be processed.";
                    }
                case "network_error": return "Couldn't reach the Social Extensions server.";
                default: return "Upload failed (" + r.ErrorCode + ").";
            }
        }
    }
}
