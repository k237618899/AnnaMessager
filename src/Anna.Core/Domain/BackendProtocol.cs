using System;

namespace Anna.Core.Domain
{
    /// <summary>
    /// Supported IM backend wire protocols.
    /// </summary>
    public enum BackendProtocol
    {
        OneBot11 = 0,
        Milky = 1,
        AnnaHub = 2
    }

    /// <summary>
    /// Connection lifecycle state exposed to UI layers.
    /// </summary>
    public enum ConnectionState
    {
        Disconnected = 0,
        Connecting = 1,
        Connected = 2,
        Reconnecting = 3,
        Faulted = 4
    }

    /// <summary>
    /// Declares optional capabilities supported by the active backend driver so UI and store degrade gracefully.
    /// </summary>
    public sealed class BackendCapabilities
    {
        public bool SupportsRecentContacts { get; set; }
        public bool SupportsRemoteHistory { get; set; }
        public bool SupportsMarkAsRead { get; set; }
        public bool SupportsRecallMessage { get; set; }
        public bool SupportsSelfSentSync { get; set; }
        public bool SupportsForwardedMessages { get; set; }
        public bool SupportsFileResolution { get; set; }
        public bool SupportsCustomStickers { get; set; }
    }

    /// <summary>
    /// Persistent connection profile for a remote OneBot 11 or Milky backend (e.g. on OCI Ubuntu).
    /// </summary>
    public sealed class ServerProfile
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Default Server";
        public BackendProtocol Protocol { get; set; } = BackendProtocol.OneBot11;

        /// <summary>
        /// Primary endpoint URL. For OneBot 11: ws:// or wss://. For Milky: http:// or https:// base URL.
        /// </summary>
        public string ServerUrl { get; set; } = string.Empty;

        /// <summary>
        /// Optional override for Milky event WebSocket URL (e.g. wss://host/event).
        /// Derived automatically from ServerUrl when empty.
        /// </summary>
        public string EventWebSocketUrl { get; set; }

        public string AccessToken { get; set; } = string.Empty;
        public int RequestTimeoutSeconds { get; set; } = 30;
        public bool AutoReconnect { get; set; } = true;
        public int HeartbeatTimeoutSeconds { get; set; } = 45;
        public bool IsDefault { get; set; }
    }
}
