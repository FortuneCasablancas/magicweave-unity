namespace Magicweave
{
    /// <summary>
    /// Reads what <c>MagicweaveStorage.jslib</c> answers. Every jslib function wraps <c>localStorage</c> in try/catch (the property getter
    /// throws in a third-party iframe and in some private modes; the methods throw on quota; it can be undefined) and returns text instead
    /// of throwing: a <c>get</c> answers <c>v&lt;value&gt;</c>, <c>n</c> (nothing stored) or <c>e&lt;message&gt;</c>; a <c>set</c> or <c>remove</c> answers
    /// null on success or the message. Pure. The message is the browser's error name and text, never the value.
    /// </summary>
    internal static class BrowserReply
    {
        /// <summary>The stored value, or null for nothing stored.</summary>
        /// <exception cref="TokenStoreException">The jslib reported a failure, or answered something it never does.</exception>
        public static string ReadGet(string reply)
        {
            if (string.IsNullOrEmpty(reply)) throw new TokenStoreException("Browser storage gave no answer.");
            switch (reply[0])
            {
                case 'v': return reply.Substring(1);
                case 'n': return null;
                case 'e': throw Failed(reply.Substring(1));
                default: throw new TokenStoreException("Browser storage gave an answer this SDK does not know.");
            }
        }

        /// <exception cref="TokenStoreException">The jslib reported a failure.</exception>
        public static void ReadWrite(string reply)
        {
            if (!string.IsNullOrEmpty(reply)) throw Failed(reply);
        }

        private static TokenStoreException Failed(string message)
        {
            return new TokenStoreException("Browser storage failed: " + (string.IsNullOrEmpty(message) ? "unknown error" : message));
        }
    }
}
