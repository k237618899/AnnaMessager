using System;
using Anna.Core.Abstractions;
using Anna.Core.Backends.AnnaHub;
using Anna.Core.Backends.Milky;
using Anna.Core.Backends.OneBot11;
using Anna.Core.Domain;

namespace Anna.Core.Backends.Common
{
    public sealed class ChatBackendFactory : IChatBackendFactory
    {
        private readonly IWebSocketTransportFactory _wsFactory;
        private readonly IHttpTransport _httpTransport;

        public ChatBackendFactory(IWebSocketTransportFactory wsFactory, IHttpTransport httpTransport = null)
        {
            _wsFactory = wsFactory ?? throw new ArgumentNullException(nameof(wsFactory));
            _httpTransport = httpTransport ?? new DefaultHttpTransport();
        }

        public IChatBackend Create(BackendProtocol protocol)
        {
            switch (protocol)
            {
                case BackendProtocol.OneBot11:
                    return new OneBot11Backend(_wsFactory);
                case BackendProtocol.Milky:
                    return new MilkyBackend(_wsFactory, _httpTransport);
                case BackendProtocol.AnnaHub:
                    return new AnnaHubBackend(_wsFactory, _httpTransport);
                default:
                    throw new NotSupportedException($"Unsupported protocol: {protocol}");
            }
        }
    }
}
