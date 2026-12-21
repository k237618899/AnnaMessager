using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Anna.Core.Abstractions
{
    public sealed class HttpResponseData
    {
        public int StatusCode { get; set; }
        public string Body { get; set; } = string.Empty;
        public bool IsSuccessStatusCode => StatusCode >= 200 && StatusCode <= 299;
    }

    /// <summary>
    /// HTTP POST/GET transport abstraction used by Milky (/api/*) and media fetching, mockable in unit tests.
    /// </summary>
    public interface IHttpTransport : IDisposable
    {
        Task<HttpResponseData> PostJsonAsync(
            Uri uri,
            string jsonBody,
            IDictionary<string, string> headers,
            CancellationToken cancellationToken);

        Task<HttpResponseData> PostBytesAsync(
            Uri uri,
            byte[] body,
            string contentType,
            IDictionary<string, string> headers,
            CancellationToken cancellationToken);

        Task<byte[]> GetBytesAsync(
            Uri uri,
            IDictionary<string, string> headers,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Shared HttpClient-backed implementation compatible with both netstandard1.4 and net10.0.
    /// </summary>
    public sealed class DefaultHttpTransport : IHttpTransport
    {
        private readonly HttpClient _client;
        private readonly HttpClient _noRedirectClient;
        private readonly bool _ownsClient;

        public DefaultHttpTransport(HttpClient client = null)
        {
            _ownsClient = client == null;
            if (_ownsClient)
            {
                _client = new HttpClient();
                _noRedirectClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            }
            else
            {
                _client = client;
                _noRedirectClient = client;
            }
        }

        public async Task<HttpResponseData> PostJsonAsync(
            Uri uri,
            string jsonBody,
            IDictionary<string, string> headers,
            CancellationToken cancellationToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, uri))
            {
                ApplyHeaders(request, headers);
                request.Content = new StringContent(jsonBody ?? "{}", Encoding.UTF8, "application/json");

                using (var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    var body = response.Content != null
                        ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                        : string.Empty;

                    return new HttpResponseData
                    {
                        StatusCode = (int)response.StatusCode,
                        Body = body
                    };
                }
            }
        }

        public async Task<HttpResponseData> PostBytesAsync(
            Uri uri,
            byte[] body,
            string contentType,
            IDictionary<string, string> headers,
            CancellationToken cancellationToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, uri))
            {
                ApplyHeaders(request, headers);
                var content = new ByteArrayContent(body ?? new byte[0]);
                MediaTypeHeaderValue parsedContentType;
                if (!string.IsNullOrWhiteSpace(contentType) &&
                    MediaTypeHeaderValue.TryParse(contentType, out parsedContentType))
                {
                    content.Headers.ContentType = parsedContentType;
                }
                else
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                }
                request.Content = content;

                using (var response = await _noRedirectClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    var respBody = response.Content != null
                        ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                        : string.Empty;

                    return new HttpResponseData
                    {
                        StatusCode = (int)response.StatusCode,
                        Body = respBody
                    };
                }
            }
        }

        public async Task<byte[]> GetBytesAsync(
            Uri uri,
            IDictionary<string, string> headers,
            CancellationToken cancellationToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                ApplyHeaders(request, headers);
                using (var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    return response.Content != null
                        ? await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)
                        : new byte[0];
                }
            }
        }

        private static void ApplyHeaders(HttpRequestMessage request, IDictionary<string, string> headers)
        {
            if (headers == null) return;
            foreach (var kv in headers)
            {
                if (string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", kv.Value);
                }
                else
                {
                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public void Dispose()
        {
            if (_ownsClient)
            {
                _noRedirectClient.Dispose();
                _client.Dispose();
            }
        }
    }
}
