using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace TVHeadEnd
{
    /// <summary>
    /// Downloads images served by TVHeadend to local files.
    /// </summary>
    /// <remarks>
    /// Jellyfin fetches remote images without credentials (it ignores user:password in a URL),
    /// so TVHeadend answers 401. The plugin downloads them itself and hands Jellyfin a local path.
    /// The file name contains a hash of the content, so a changed image gets a new path, which is
    /// what makes Jellyfin replace its cached copies.
    /// </remarks>
    public sealed class ImageCache : IDisposable
    {
        private const int MaxImageBytes = 10 * 1024 * 1024;

        private readonly ILogger<ImageCache> _logger;
        private readonly string _directory;
        private readonly HttpClient _client;

        public ImageCache(ILogger<ImageCache> logger, IApplicationPaths applicationPaths)
            : this(
                logger,
                Path.Combine(applicationPaths.DataPath, "tvheadend", "images"),
                new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
        }

        public ImageCache(ILogger<ImageCache> logger, string directory, HttpMessageHandler handler)
        {
            _logger = logger;
            _directory = directory;
            _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxImageBytes };
        }

        /// <summary>
        /// Downloads the image and returns its local path.
        /// </summary>
        /// <param name="uri">The image URL, without credentials.</param>
        /// <param name="credential">The TVHeadend credentials.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The local path; the previous copy if the download failed; <c>null</c> if there is none.</returns>
        public async Task<string?> GetLocalPathAsync(Uri uri, NetworkCredential credential, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(uri);
            ArgumentNullException.ThrowIfNull(credential);

            string key = Hash(Encoding.UTF8.GetBytes(uri.AbsoluteUri), 16);
            string? previous = Directory.Exists(_directory) ? Directory.EnumerateFiles(_directory, key + "-*.*").FirstOrDefault() : null;
            try
            {
                using var response = await GetAsync(uri, credential, cancellationToken).ConfigureAwait(false);
                byte[] data = response.IsSuccessStatusCode
                    ? await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
                    : Array.Empty<byte>();
                string extension = ExtensionFor(data);
                if (extension.Length == 0)
                {
                    _logger.LogWarning("[TVHclient] ImageCache: no image at {Url} (HTTP {Status})", uri, (int)response.StatusCode);
                    return previous;
                }

                string path = Path.Combine(_directory, key + "-" + Hash(data, 8) + extension);
                if (!string.Equals(path, previous, StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(_directory);
                    string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    await File.WriteAllBytesAsync(temp, data, cancellationToken).ConfigureAwait(false);
                    File.Move(temp, path, true);
                    if (previous != null)
                    {
                        File.Delete(previous);
                    }
                }

                return path;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("[TVHclient] ImageCache: cannot fetch {Url}: {Message}", uri, ex.Message);
                return previous;
            }
        }

        public void Dispose() => _client.Dispose();

        private static string Hash(byte[] data, int length) => Convert.ToHexString(SHA256.HashData(data))[..length].ToLowerInvariant();

        /// <summary>
        /// Only raster formats recognised by their magic bytes are stored, whatever the server's
        /// Content-Type says: the files are served from Jellyfin's origin, where an SVG or a
        /// mislabelled HTML page could run script.
        /// </summary>
        private static string ExtensionFor(byte[] d)
        {
            if (d.Length >= 8 && d.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            {
                return ".png";
            }

            if (d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF)
            {
                return ".jpg";
            }

            if (d.Length >= 6 && d.AsSpan(0, 4).SequenceEqual("GIF8"u8))
            {
                return ".gif";
            }

            if (d.Length >= 12 && d.AsSpan(0, 4).SequenceEqual("RIFF"u8) && d.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            {
                return ".webp";
            }

            return string.Empty;
        }

        /// <summary>
        /// Answers an MD5 Digest challenge (RFC 7616). .NET's own Digest support cannot be used:
        /// it rejects TVHeadend's challenge because TVHeadend sends qop=auth without quotes.
        /// </summary>
        private static string Digest(string challenge, NetworkCredential credential, string path)
        {
            var fields = Regex.Matches(challenge, "(\\w+)=(?:\"([^\"]*)\"|([^,\\s]*))")
                .ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
            string realm = fields.GetValueOrDefault("realm", string.Empty);
            string nonce = fields.GetValueOrDefault("nonce", string.Empty);
            string cnonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            string ha1 = Md5(credential.UserName + ":" + realm + ":" + credential.Password);
            string ha2 = Md5("GET:" + path);
            bool qop = fields.ContainsKey("qop");
            string response = qop
                ? Md5(ha1 + ":" + nonce + ":00000001:" + cnonce + ":auth:" + ha2)
                : Md5(ha1 + ":" + nonce + ":" + ha2);

            string header = $"username=\"{credential.UserName}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{path}\", response=\"{response}\"";
            if (qop)
            {
                header += $", qop=auth, nc=00000001, cnonce=\"{cnonce}\"";
            }

            return fields.TryGetValue("opaque", out string? opaque) ? header + $", opaque=\"{opaque}\"" : header;
        }

#pragma warning disable CA5351 // HTTP Digest authentication is defined over MD5.
        private static string Md5(string value) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
#pragma warning restore CA5351

        private async Task<HttpResponseMessage> GetAsync(Uri uri, NetworkCredential credential, CancellationToken cancellationToken)
        {
            var response = await _client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            AuthenticationHeaderValue? authorization = null;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                foreach (var challenge in response.Headers.WwwAuthenticate)
                {
                    if (string.Equals(challenge.Scheme, "Digest", StringComparison.OrdinalIgnoreCase))
                    {
                        authorization = new AuthenticationHeaderValue("Digest", Digest(challenge.Parameter ?? string.Empty, credential, uri.PathAndQuery));
                        break;
                    }

                    if (string.Equals(challenge.Scheme, "Basic", StringComparison.OrdinalIgnoreCase))
                    {
                        authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credential.UserName + ":" + credential.Password)));
                    }
                }
            }

            if (authorization is null)
            {
                return response;
            }

            response.Dispose();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = authorization;
            return await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
