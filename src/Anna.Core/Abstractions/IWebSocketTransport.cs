using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Anna.Core.Abstractions
{
    public sealed class WebSocketMessageEventArgs : EventArgs
    {
        public WebSocketMessageEventArgs(string text)
        {
            Text = text ?? string.Empty;
        }

        public string Text { get; }
    }

    public sealed class WebSocketClosedEventArgs : EventArgs
    {
        public WebSocketClosedEventArgs(int code, string reason)
        {
            Code = code;
            Reason = reason ?? string.Empty;
        }

        public int Code { get; }
        public string Reason { get; }
    }

    /// <summary>
    /// Platform-agnostic WebSocket client abstraction (UWP MessageWebSocket vs .NET ClientWebSocket).
    /// </summary>
    public interface IWebSocketTransport : IDisposable
    {
        bool IsConnected { get; }

        event EventHandler Opened;
        event EventHandler<WebSocketMessageEventArgs> MessageReceived;
        event EventHandler<Exception> ErrorOccurred;
        event EventHandler<WebSocketClosedEventArgs> Closed;

        Task ConnectAsync(Uri uri, IDictionary<string, string> headers, CancellationToken cancellationToken);
        Task SendTextAsync(string payload, CancellationToken cancellationToken);
        Task CloseAsync(int closeCode = 1000, string reason = "Normal closure", CancellationToken cancellationToken = default(CancellationToken));
    }

    public interface IWebSocketTransportFactory
    {
        IWebSocketTransport Create();
    }
}
