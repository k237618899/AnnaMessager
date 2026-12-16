#if !NETSTANDARD1_4
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;

namespace Anna.Core.Transport
{
    /// <summary>
    /// Built-in ClientWebSocket transport for .NET 10 targets (Android, iOS, Desktop tests).
    /// </summary>
    public sealed class ClientWebSocketTransport : IWebSocketTransport
    {
        private ClientWebSocket _socket;
        private CancellationTokenSource _receiveCts;
        private bool _disposed;

        public bool IsConnected => _socket != null && _socket.State == WebSocketState.Open;

        public event EventHandler Opened;
        public event EventHandler<WebSocketMessageEventArgs> MessageReceived;
        public event EventHandler<Exception> ErrorOccurred;
        public event EventHandler<WebSocketClosedEventArgs> Closed;

        public async Task ConnectAsync(Uri uri, IDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ClientWebSocketTransport));

            _socket = new ClientWebSocket();
            if (headers != null)
            {
                foreach (var kv in headers)
                {
                    _socket.Options.SetRequestHeader(kv.Key, kv.Value);
                }
            }

            await _socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            Opened?.Invoke(this, EventArgs.Empty);

            _receiveCts = new CancellationTokenSource();
            _ = ReceiveLoopAsync(_socket, _receiveCts.Token);
        }

        public async Task SendTextAsync(string payload, CancellationToken cancellationToken)
        {
            var socket = _socket;
            if (socket == null || socket.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("WebSocket is not open.");
            }

            var bytes = Encoding.UTF8.GetBytes(payload ?? string.Empty);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }

        public async Task CloseAsync(int closeCode = 1000, string reason = "Normal closure", CancellationToken cancellationToken = default(CancellationToken))
        {
            _receiveCts?.Cancel();
            var socket = _socket;
            if (socket != null && (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived))
            {
                try
                {
                    await socket.CloseAsync((WebSocketCloseStatus)closeCode, reason, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
        {
            var buffer = new byte[8192];
            try
            {
                while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    using (var ms = new MemoryStream())
                    {
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                var code = (int)(result.CloseStatus ?? WebSocketCloseStatus.NormalClosure);
                                Closed?.Invoke(this, new WebSocketClosedEventArgs(code, result.CloseStatusDescription ?? string.Empty));
                                return;
                            }

                            if (result.Count > 0)
                            {
                                ms.Write(buffer, 0, result.Count);
                            }
                        } while (!result.EndOfMessage);

                        if (result.MessageType == WebSocketMessageType.Text)
                        {
                            var text = Encoding.UTF8.GetString(ms.ToArray());
                            MessageReceived?.Invoke(this, new WebSocketMessageEventArgs(text));
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _receiveCts?.Cancel(); } catch { }
            _receiveCts?.Dispose();
            _socket?.Dispose();
        }
    }

    public sealed class ClientWebSocketTransportFactory : IWebSocketTransportFactory
    {
        public IWebSocketTransport Create() => new ClientWebSocketTransport();
    }
}
#endif
