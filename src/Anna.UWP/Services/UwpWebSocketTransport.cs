using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;
using Anna.Core.Abstractions;
using UwpWebSocketClosedEventArgs = Windows.Networking.Sockets.WebSocketClosedEventArgs;
using CoreWebSocketClosedEventArgs = Anna.Core.Abstractions.WebSocketClosedEventArgs;

namespace Anna.UWP.Services
{
    public sealed class UwpWebSocketTransport : IWebSocketTransport
    {
        private MessageWebSocket _socket;
        private bool _isConnected;
        private bool _disposed;

        public bool IsConnected => _isConnected;

        public event EventHandler Opened;
        public event EventHandler<WebSocketMessageEventArgs> MessageReceived;
        public event EventHandler<Exception> ErrorOccurred;
        public event EventHandler<CoreWebSocketClosedEventArgs> Closed;

        public async Task ConnectAsync(Uri uri, IDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(UwpWebSocketTransport));

            await CloseAsync().ConfigureAwait(false);

            var socket = new MessageWebSocket();
            socket.Control.MessageType = SocketMessageType.Utf8;
            if (headers != null)
            {
                foreach (var kv in headers)
                {
                    socket.SetRequestHeader(kv.Key, kv.Value);
                }
            }

            socket.MessageReceived += OnMessageReceived;
            socket.Closed += OnSocketClosed;
            _socket = socket;

            try
            {
                await socket.ConnectAsync(uri).AsTask(cancellationToken).ConfigureAwait(false);
                _isConnected = true;
                var opened = Opened;
                if (opened != null) opened(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _isConnected = false;
                var err = ErrorOccurred;
                if (err != null) err(this, ex);
                throw;
            }
        }

        public async Task SendTextAsync(string payload, CancellationToken cancellationToken)
        {
            var socket = _socket;
            if (socket == null || !_isConnected)
            {
                throw new InvalidOperationException("WebSocket is not connected.");
            }

            using (var writer = new DataWriter(socket.OutputStream))
            {
                writer.UnicodeEncoding = UnicodeEncoding.Utf8;
                writer.WriteString(payload ?? string.Empty);
                await writer.StoreAsync().AsTask(cancellationToken).ConfigureAwait(false);
                writer.DetachStream();
            }
        }

        public Task CloseAsync(int closeCode = 1000, string reason = "Normal closure", CancellationToken cancellationToken = default(CancellationToken))
        {
            _isConnected = false;
            var socket = _socket;
            _socket = null;
            if (socket != null)
            {
                socket.MessageReceived -= OnMessageReceived;
                socket.Closed -= OnSocketClosed;
                try { socket.Close((ushort)closeCode, reason ?? string.Empty); } catch { }
                try { socket.Dispose(); } catch { }
            }
            return Task.CompletedTask;
        }

        private void OnMessageReceived(MessageWebSocket sender, MessageWebSocketMessageReceivedEventArgs args)
        {
            try
            {
                using (var reader = args.GetDataReader())
                {
                    reader.UnicodeEncoding = UnicodeEncoding.Utf8;
                    var text = reader.ReadString(reader.UnconsumedBufferLength);
                    var handler = MessageReceived;
                    if (handler != null) handler(this, new WebSocketMessageEventArgs(text));
                }
            }
            catch (Exception ex)
            {
                var err = ErrorOccurred;
                if (err != null) err(this, ex);
            }
        }

        private void OnSocketClosed(IWebSocket sender, UwpWebSocketClosedEventArgs args)
        {
            _isConnected = false;
            var closed = Closed;
            if (closed != null) closed(this, new CoreWebSocketClosedEventArgs(args.Code, args.Reason));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CloseAsync().GetAwaiter().GetResult();
        }
    }

    public sealed class UwpWebSocketTransportFactory : IWebSocketTransportFactory
    {
        public IWebSocketTransport Create() => new UwpWebSocketTransport();
    }
}
