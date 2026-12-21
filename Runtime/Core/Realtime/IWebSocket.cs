using System;

namespace Magicweave
{
    /// <summary>
    /// The one socket seam of the realtime engine. An adapter (the native <c>ClientWebSocketAdapter</c>, the WebGL
    /// <c>JsWebSocketAdapter</c>, a test socket) is created per dial and used once. Every event is raised on
    /// the main thread (the adapter posts it to the <see cref="MainThreadQueue"/>), never inside <see cref="Open"/>,
    /// <see cref="Send"/> or <see cref="Close"/>. <see cref="Closed"/> is raised at most once and is the last event:
    /// a close frame gives its code and reason, a socket that ends with no close frame or a failed handshake gives
    /// <c>1006</c> and an empty reason. <see cref="Close"/> may be called in any state and more than once.
    /// </summary>
    internal interface IWebSocket
    {
        /// <summary>Starts the handshake. Returns at once; <see cref="Opened"/> or <see cref="Closed"/> follows.</summary>
        void Open(string url);

        /// <summary>Sends one text frame. Only valid after <see cref="Opened"/>.</summary>
        void Send(string text);

        /// <summary>Closes (or abandons the handshake of) the socket.</summary>
        void Close(int code, string reason);

        event Action Opened;
        event Action<string> Message;
        event Action<int, string> Closed;
    }
}
