using System;
using System.Text;

namespace Magicweave
{
    /// <summary>
    /// How the native realtime socket reaches the network (non-WebGL players and the editor; the browser owns the socket on
    /// WebGL and this does nothing there).
    /// <para><see cref="ProxyUrl"/> is an explicit opt-in: <c>http://host:port</c> (the port is required), optionally with basic-auth
    /// credentials in the userinfo (<c>http://user:pass@host:port</c>, percent-encoded). Empty (the default) means a direct connection. The SDK never
    /// reads the system or environment proxy. With a proxy the socket opens TCP to the proxy, asks it for a tunnel
    /// (<c>CONNECT host:port</c>, which must be answered 200), then runs TLS and the WebSocket upgrade through the tunnel.
    /// A proxy that refuses, or an unusable value, fails the dial like any failed handshake (<c>Closed(1006)</c>, then the
    /// engine's resume). The credentials are never logged, shown in an error or sent anywhere but the proxy. Set them here, in
    /// code, at runtime: the settings asset's proxy field refuses credentials because the asset ships with the game.</para>
    /// <para>Set it once, before <c>MagicweaveClient.Connect</c>; a socket already dialling keeps the value it started with.
    /// It applies to realtime only: HTTP calls go through <c>UnityWebRequest</c>, which has its own proxy handling.</para>
    /// </summary>
    public static class MagicweaveSocketOptions
    {
        private static string _proxyUrl;

        /// <summary>The CONNECT proxy for the realtime socket, or null/empty for a direct connection.</summary>
        public static string ProxyUrl
        {
            get { return _proxyUrl; }
            set { _proxyUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }
        }

        internal static void Reset() { _proxyUrl = null; }
    }

#if !UNITY_WEBGL || UNITY_EDITOR
    /// <summary>A parsed proxy address. <see cref="Authorization"/> is the <c>Proxy-Authorization</c> header value, or null.
    /// Its <c>ToString</c> never includes the credentials.</summary>
    internal sealed class ProxyEndpoint
    {
        public string Host;
        public int Port;
        public string Authorization;

        /// <summary><c>host:port</c> for a log line (an IPv6 address in brackets). Never the credentials.</summary>
        public override string ToString() { return Authority(Host, Port); }

        /// <summary><c>host:port</c> as an HTTP authority: a host with a colon is an IPv6 address and gets brackets.</summary>
        public static string Authority(string host, int port)
        {
            bool v6 = host.IndexOf(':') >= 0 && !host.StartsWith("[", StringComparison.Ordinal);
            return (v6 ? "[" + host + "]" : host) + ":" + port;
        }

        /// <summary>A host as <c>Dns</c> and <c>Socket</c> want it: no brackets around an IPv6 address.</summary>
        public static string Bare(string host)
        {
            return host.Length > 1 && host[0] == '[' && host[host.Length - 1] == ']' ? host.Substring(1, host.Length - 2) : host;
        }

        /// <summary>Parses <c>http://[user[:pass]@]host:port</c>. The port is required: <c>Uri</c> cannot tell an explicit
        /// <c>:80</c> from none, and a guessed default would send the dial somewhere the game did not say. Throws
        /// <see cref="FormatException"/> with a message that never holds the value.</summary>
        public static ProxyEndpoint Parse(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "http" || string.IsNullOrEmpty(uri.Host)
                || (uri.AbsolutePath != "/" && uri.AbsolutePath != "") || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new FormatException("the proxy URL must look like http://host:port");
            if (!HasExplicitPort(url))
                throw new FormatException("the proxy URL needs an explicit port (http://host:port)");
            var p = new ProxyEndpoint { Host = Bare(uri.IdnHost), Port = uri.Port };
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                string info = uri.UserInfo;
                int colon = info.IndexOf(':');
                string user = Uri.UnescapeDataString(colon < 0 ? info : info.Substring(0, colon));
                string pass = colon < 0 ? "" : Uri.UnescapeDataString(info.Substring(colon + 1));
                if (user.IndexOf(':') >= 0 || HasControl(user) || HasControl(pass))
                    throw new FormatException("the proxy credentials hold a character a header cannot carry");
                p.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
            }
            return p;
        }

        /// <summary>True when the authority of <paramref name="url"/> (after any userinfo) ends in <c>:digits</c>.</summary>
        private static bool HasExplicitPort(string url)
        {
            int scheme = url.IndexOf("://", StringComparison.Ordinal);
            if (scheme < 0) return false;
            var authority = url.Substring(scheme + 3);
            int end = authority.IndexOfAny(new[] { '/', '?', '#' });
            if (end >= 0) authority = authority.Substring(0, end);
            int at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority.Substring(at + 1);
            int colon = authority.LastIndexOf(':');
            if (colon < 0 || colon < authority.LastIndexOf(']') || colon == authority.Length - 1) return false;
            for (int i = colon + 1; i < authority.Length; i++)
                if (authority[i] < '0' || authority[i] > '9') return false;
            return true;
        }

        private static bool HasControl(string s)
        {
            foreach (var c in s) if (c < 0x20 || c == 0x7f) return true;
            return false;
        }
    }
#endif
}
