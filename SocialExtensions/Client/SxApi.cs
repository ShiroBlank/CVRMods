using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SocialExtensions
{
    /// <summary>Result of a call to the Social Extensions server.</summary>
    internal sealed class ApiResult
    {
        public HttpStatusCode Status;
        public JObject Body;     // null for empty / non-JSON bodies
        public bool NetworkError;

        public bool Ok => !NetworkError && (int)Status >= 200 && (int)Status < 300;
        public string ErrorCode => Body?["error"]?.Type == JTokenType.String ? (string)Body["error"] : (NetworkError ? "network_error" : ((int)Status).ToString());
    }

    /// <summary>
    /// Thin HTTP client for the Social Extensions server. Never sends CVR credentials: the only secret it
    /// carries is our own session token. All methods are safe to call from any thread.
    /// </summary>
    internal static class SxApi
    {
        // No redirects: a redirect could carry our session token (or the game's requests) to another host.
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        private static readonly Regex ImageName = new Regex("^[A-Za-z0-9_-]{22}\\.(png|jpg)\\z", RegexOptions.Compiled);
        // Characters allowed in the server URL: it ends up inside CSS url("...") in the menu, so nothing that could break out.
        private static readonly Regex SafeUrl = new Regex("^[A-Za-z0-9.:/_~-]+\\z", RegexOptions.Compiled);

        /// <summary>Validated base URL (no trailing slash), or null when not configured / invalid.</summary>
        public static string BaseUrl { get; private set; }

        private static volatile TokenBinding _token;

        private sealed class TokenBinding
        {
            public string Token;
            public string ServerUrl;
        }

        /// <summary>
        /// Our session token. It's bound to the server it was set for and is only ever sent to that server,
        /// so changing ServerUrl mid-request can't hand it to a different host.
        /// </summary>
        public static string Token
        {
            get => _token?.Token;
            set => _token = value == null ? null : new TokenBinding { Token = value, ServerUrl = BaseUrl };
        }

        static SxApi()
        {
            Http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SocialExtensions", SocialExtensionsMod.Version));
        }

        /// <summary>
        /// Accepts https URLs only, so the session token never travels unencrypted.
        /// </summary>
        public static bool SetBaseUrl(string url)
        {
            BaseUrl = null;
            if (string.IsNullOrWhiteSpace(url)) return false;
            url = url.Trim().TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps) return false;
            if (!string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment) || !string.IsNullOrEmpty(u.UserInfo)) return false;
            if (!SafeUrl.IsMatch(url)) return false;
            BaseUrl = url;
            return true;
        }

        /// <summary>
        /// Only image URLs on our own server, in the exact shape the server produces, are ever shown in the
        /// menu. This is what stops a profile view from making the game contact any other host.
        /// </summary>
        public static bool IsTrustedImageUrl(string url)
        {
            if (BaseUrl == null || string.IsNullOrEmpty(url)) return false;
            var prefix = BaseUrl + "/i/";
            if (!url.StartsWith(prefix, StringComparison.Ordinal)) return false;
            return ImageName.IsMatch(url.Substring(prefix.Length));
        }

        public static Task<ApiResult> Get(string path) => Send(HttpMethod.Get, path, null);

        public static Task<ApiResult> Delete(string path) => Send(HttpMethod.Delete, path, null);

        public static Task<ApiResult> Post(string path, object body) => Send(HttpMethod.Post, path, Json(body));

        public static Task<ApiResult> Put(string path, object body) => Send(HttpMethod.Put, path, Json(body));

        public static Task<ApiResult> UploadFile(string path, byte[] data, string fileName)
        {
            var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(data);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Add(file, "file", fileName);
            return Send(HttpMethod.Post, path, content);
        }

        private static HttpContent Json(object body) =>
            new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");

        private static async Task<ApiResult> Send(HttpMethod method, string path, HttpContent content)
        {
            var result = new ApiResult();
            var baseUrl = BaseUrl;
            if (baseUrl == null)
            {
                content?.Dispose();
                result.NetworkError = true;
                return result;
            }
            try
            {
                using (var req = new HttpRequestMessage(method, baseUrl + path) { Content = content })
                {
                    var binding = _token;
                    if (binding != null && binding.ServerUrl == baseUrl)
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", binding.Token);
                    using (var resp = await Http.SendAsync(req).ConfigureAwait(false))
                    {
                        result.Status = resp.StatusCode;
                        var text = resp.Content == null ? "" : await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (text.Length > 0 && text.Length < 4 * 1024 * 1024 && text.TrimStart().StartsWith("{"))
                        {
                            try { result.Body = JObject.Parse(text); }
                            catch (JsonException) { }
                        }
                    }
                }
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is WebException || e is InvalidOperationException)
            {
                result.NetworkError = true;
            }
            return result;
        }

        public static List<List<string>> Chunk(IList<string> items, int size)
        {
            var chunks = new List<List<string>>();
            for (int i = 0; i < items.Count; i += size)
                chunks.Add(new List<string>(System.Linq.Enumerable.Take(System.Linq.Enumerable.Skip(items, i), size)));
            return chunks;
        }
    }
}
