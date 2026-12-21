using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;

namespace Anna.Core.Tests.Fakes
{
    public sealed class FakeWebSocketTransport : IWebSocketTransport
    {
        public bool IsConnected { get; private set; }
        public Uri? ConnectedUri { get; private set; }
        public IDictionary<string, string>? LastHeaders { get; private set; }
        public List<string> SentPayloads { get; } = new List<string>();
        public Func<string, string?>? AutoResponder { get; set; }

        public event EventHandler? Opened;
        public event EventHandler<WebSocketMessageEventArgs>? MessageReceived;
        public event EventHandler<Exception>? ErrorOccurred;
        public event EventHandler<WebSocketClosedEventArgs>? Closed;

        public Task ConnectAsync(Uri uri, IDictionary<string, string>? headers, CancellationToken cancellationToken)
        {
            ConnectedUri = uri;
            LastHeaders = headers != null ? new Dictionary<string, string>(headers) : new Dictionary<string, string>();
            IsConnected = true;
            Opened?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string payload, CancellationToken cancellationToken)
        {
            SentPayloads.Add(payload);
            var reply = AutoResponder?.Invoke(payload);
            if (!string.IsNullOrEmpty(reply))
            {
                MessageReceived?.Invoke(this, new WebSocketMessageEventArgs(reply!));
            }
            return Task.CompletedTask;
        }

        public Task CloseAsync(int closeCode = 1000, string reason = "Normal closure", CancellationToken cancellationToken = default(CancellationToken))
        {
            IsConnected = false;
            Closed?.Invoke(this, new WebSocketClosedEventArgs(closeCode, reason));
            return Task.CompletedTask;
        }

        public void SimulateIncomingText(string json)
        {
            MessageReceived?.Invoke(this, new WebSocketMessageEventArgs(json));
        }

        public void SimulateDrop(Exception ex)
        {
            IsConnected = false;
            ErrorOccurred?.Invoke(this, ex);
        }

        public void Dispose()
        {
            IsConnected = false;
        }
    }

    public sealed class FakeWebSocketTransportFactory : IWebSocketTransportFactory
    {
        public FakeWebSocketTransport Latest { get; } = new FakeWebSocketTransport();
        public Func<string, string?>? AutoResponder
        {
            get => Latest.AutoResponder;
            set => Latest.AutoResponder = value;
        }

        public IWebSocketTransport Create() => Latest;
    }

    public sealed class FakeHttpTransport : IHttpTransport
    {
        public sealed class RecordedRequest
        {
            public Uri Uri { get; set; } = new Uri("http://localhost");
            public string Body { get; set; } = string.Empty;
            public byte[]? RawBytes { get; set; }
            public string? ContentType { get; set; }
            public IDictionary<string, string>? Headers { get; set; }
        }

        public List<RecordedRequest> Requests { get; } = new List<RecordedRequest>();
        public ConcurrentDictionary<string, string> ResponsesByAction { get; } = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        public Func<Uri, byte[], string, IDictionary<string, string>?, HttpResponseData>? PostBytesHandler { get; set; }

        public Task<HttpResponseData> PostJsonAsync(
            Uri uri,
            string jsonBody,
            IDictionary<string, string>? headers,
            CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest { Uri = uri, Body = jsonBody, Headers = headers });
            var action = uri.AbsolutePath.TrimEnd('/');
            var lastSlash = action.LastIndexOf('/');
            var actionName = lastSlash >= 0 ? action.Substring(lastSlash + 1) : action;

            if (ResponsesByAction.TryGetValue(actionName, out var body))
            {
                return Task.FromResult(new HttpResponseData { StatusCode = 200, Body = body });
            }

            return Task.FromResult(new HttpResponseData
            {
                StatusCode = 200,
                Body = "{\"status\":\"ok\",\"retcode\":0,\"data\":{}}"
            });
        }

        public Task<HttpResponseData> PostBytesAsync(
            Uri uri,
            byte[] body,
            string contentType,
            IDictionary<string, string>? headers,
            CancellationToken cancellationToken)
        {
            var copyHeaders = headers != null ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) : null;
            Requests.Add(new RecordedRequest
            {
                Uri = uri,
                RawBytes = body,
                ContentType = contentType,
                Headers = copyHeaders
            });

            if (PostBytesHandler != null)
            {
                return Task.FromResult(PostBytesHandler(uri, body, contentType, copyHeaders));
            }

            return Task.FromResult(new HttpResponseData
            {
                StatusCode = 200,
                Body = "{\"media_id\":\"m-fake\",\"url\":\"/media/m-fake?token=sig\"}"
            });
        }

        public Task<byte[]> GetBytesAsync(Uri uri, IDictionary<string, string>? headers, CancellationToken cancellationToken)
        {
            return Task.FromResult(new byte[0]);
        }

        public void Dispose() { }
    }
}
