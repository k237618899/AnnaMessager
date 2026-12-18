using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;

namespace Anna.Core.Transport
{
    /// <summary>
    /// Manages a single WebSocket connection with serialized sends, exponential-backoff reconnect, and inactivity watchdog.
    /// </summary>
    public sealed class ReconnectingWebSocketRunner : IDisposable
    {
        private static readonly int[] BackoffSeconds = { 1, 2, 5, 10, 30 };

        private readonly IWebSocketTransportFactory _transportFactory;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly object _lifecycleLock = new object();

        private IWebSocketTransport _activeTransport;
        private CancellationTokenSource _sessionCts;
        private Uri _targetUri;
        private IDictionary<string, string> _headers;
        private bool _autoReconnect;
        private int _heartbeatTimeoutSeconds;
        private long _lastActivityUtcTicks;
        private int _reconnectAttempt;
        private ConnectionState _state = ConnectionState.Disconnected;
        private bool _disposed;

        public ReconnectingWebSocketRunner(IWebSocketTransportFactory transportFactory)
        {
            _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        }

        public ConnectionState State => _state;

        public event EventHandler<ConnectionChangedNotice> StateChanged;
        public event EventHandler<string> TextMessageReceived;

        public async Task StartAsync(
            Uri uri,
            IDictionary<string, string> headers,
            bool autoReconnect,
            int heartbeatTimeoutSeconds,
            CancellationToken cancellationToken)
        {
            if (uri == null) throw new ArgumentNullException(nameof(uri));

            await StopAsync().ConfigureAwait(false);

            _targetUri = uri;
            _headers = headers != null ? new Dictionary<string, string>(headers) : new Dictionary<string, string>();
            _autoReconnect = autoReconnect;
            _heartbeatTimeoutSeconds = Math.Max(0, heartbeatTimeoutSeconds);
            _reconnectAttempt = 0;
            _sessionCts = new CancellationTokenSource();

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token, cancellationToken))
            {
                SetState(ConnectionState.Connecting, "Connecting");
                await ConnectOnceAsync(linked.Token).ConfigureAwait(false);
            }

            if (_heartbeatTimeoutSeconds > 0)
            {
                _ = WatchdogLoopAsync(_sessionCts.Token);
            }
        }

        public async Task SendTextAsync(string payload, CancellationToken cancellationToken)
        {
            var transport = _activeTransport;
            if (transport == null || !transport.IsConnected)
            {
                throw new InvalidOperationException("WebSocket is not connected.");
            }

            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                transport = _activeTransport;
                if (transport == null || !transport.IsConnected)
                {
                    throw new InvalidOperationException("WebSocket is not connected.");
                }
                await transport.SendTextAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task StopAsync()
        {
            CancellationTokenSource cts;
            IWebSocketTransport transport;

            lock (_lifecycleLock)
            {
                cts = _sessionCts;
                _sessionCts = null;
                transport = _activeTransport;
                _activeTransport = null;
                _autoReconnect = false;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }

            if (transport != null)
            {
                DetachTransport(transport);
                try { await transport.CloseAsync().ConfigureAwait(false); } catch { }
                try { transport.Dispose(); } catch { }
            }

            SetState(ConnectionState.Disconnected, "Disconnected");
        }

        private async Task ConnectOnceAsync(CancellationToken ct)
        {
            if (_targetUri == null) return;

            var transport = _transportFactory.Create();
            transport.Opened += OnTransportOpened;
            transport.MessageReceived += OnTransportMessageReceived;
            transport.ErrorOccurred += OnTransportErrorOccurred;
            transport.Closed += OnTransportClosed;

            IWebSocketTransport oldTransport;
            lock (_lifecycleLock)
            {
                oldTransport = _activeTransport;
                _activeTransport = transport;
            }

            if (oldTransport != null)
            {
                DetachTransport(oldTransport);
                try { oldTransport.Dispose(); } catch { }
            }

            try
            {
                var connectUri = await RedirectResolver.ResolveWebSocketUriAsync(_targetUri, ct).ConfigureAwait(false) ?? _targetUri;
                await transport.ConnectAsync(connectUri, _headers, ct).ConfigureAwait(false);
                TouchActivity();
                _reconnectAttempt = 0;
                SetState(ConnectionState.Connected, "Connected");
            }
            catch (Exception ex)
            {
                DetachTransport(transport);
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_activeTransport, transport))
                    {
                        _activeTransport = null;
                    }
                }
                try { transport.Dispose(); } catch { }
                SetState(ConnectionState.Faulted, ex.Message);
                throw;
            }
        }

        private void OnTransportOpened(object sender, EventArgs e)
        {
            TouchActivity();
            _reconnectAttempt = 0;
            SetState(ConnectionState.Connected, "Connected");
        }

        private void OnTransportMessageReceived(object sender, WebSocketMessageEventArgs e)
        {
            TouchActivity();
            TextMessageReceived?.Invoke(this, e.Text);
        }

        private void OnTransportErrorOccurred(object sender, Exception e)
        {
            ScheduleReconnectIfEnabled($"Transport error: {e.Message}");
        }

        private void OnTransportClosed(object sender, WebSocketClosedEventArgs e)
        {
            ScheduleReconnectIfEnabled($"Closed ({e.Code}): {e.Reason}");
        }

        private void ScheduleReconnectIfEnabled(string reason)
        {
            CancellationTokenSource cts;
            bool shouldReconnect;

            lock (_lifecycleLock)
            {
                cts = _sessionCts;
                shouldReconnect = _autoReconnect && cts != null && !cts.IsCancellationRequested && !_disposed;
                if (shouldReconnect && _state == ConnectionState.Reconnecting)
                {
                    return;
                }
            }

            if (!shouldReconnect || cts == null)
            {
                if (_state != ConnectionState.Disconnected)
                {
                    SetState(ConnectionState.Disconnected, reason);
                }
                return;
            }

            SetState(ConnectionState.Reconnecting, reason);
            _ = ReconnectLoopAsync(cts.Token);
        }

        private async Task ReconnectLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _autoReconnect && !_disposed)
            {
                var idx = Math.Min(_reconnectAttempt, BackoffSeconds.Length - 1);
                var delay = TimeSpan.FromSeconds(BackoffSeconds[idx]);
                _reconnectAttempt++;

                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (ct.IsCancellationRequested || !_autoReconnect) return;

                try
                {
                    SetState(ConnectionState.Reconnecting, $"Reconnecting (attempt {_reconnectAttempt})");
                    await ConnectOnceAsync(ct).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    SetState(ConnectionState.Reconnecting, $"Retry failed: {ex.Message}");
                }
            }
        }

        private async Task WatchdogLoopAsync(CancellationToken ct)
        {
            var checkInterval = TimeSpan.FromSeconds(Math.Max(5, _heartbeatTimeoutSeconds / 3));
            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    await Task.Delay(checkInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (_state != ConnectionState.Connected || _heartbeatTimeoutSeconds <= 0) continue;

                var lastTicks = Interlocked.Read(ref _lastActivityUtcTicks);
                var elapsed = DateTime.UtcNow - new DateTime(lastTicks, DateTimeKind.Utc);
                if (elapsed.TotalSeconds > _heartbeatTimeoutSeconds)
                {
                    var stale = _activeTransport;
                    if (stale != null)
                    {
                        DetachTransport(stale);
                        try { await stale.CloseAsync(1001, "Heartbeat timeout", CancellationToken.None).ConfigureAwait(false); } catch { }
                        try { stale.Dispose(); } catch { }
                    }
                    ScheduleReconnectIfEnabled("Heartbeat timeout");
                }
            }
        }

        private void TouchActivity()
        {
            Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
        }

        private void DetachTransport(IWebSocketTransport transport)
        {
            transport.Opened -= OnTransportOpened;
            transport.MessageReceived -= OnTransportMessageReceived;
            transport.ErrorOccurred -= OnTransportErrorOccurred;
            transport.Closed -= OnTransportClosed;
        }

        private void SetState(ConnectionState newState, string reason)
        {
            _state = newState;
            StateChanged?.Invoke(this, new ConnectionChangedNotice { State = newState, Reason = reason });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { StopAsync().GetAwaiter().GetResult(); } catch { }
            _sendLock.Dispose();
        }
    }
}
