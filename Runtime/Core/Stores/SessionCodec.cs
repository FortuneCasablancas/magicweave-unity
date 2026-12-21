using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>
    /// The text a durable store keeps for one session: the snake_case JSON of <see cref="StoredSession"/> (the form the
    /// Godot SDK's stores keep too). A stored value that does not decode is a storage failure, marked corrupt: it is reported and treated as empty, so a guest signs in again and the new session
    /// is saved over it; there is no older copy to fall back to, because its refresh token was already rotated.
    /// </summary>
    internal static class SessionCodec
    {
        public static string Encode(StoredSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            return MwJson.Serialize(session);
        }

        /// <exception cref="TokenStoreException">The text is not a session this SDK wrote. The message names no content.</exception>
        public static StoredSession Decode(string text)
        {
            JObject o;
            try { o = MwJson.ParseObject(text); }
            catch (JsonException) { throw Corrupt(); }
            // A wrong type for any field is corruption, not a value to coerce: a refresh token read as a number is a refresh
            // token the server never issued.
            if (!IsString(o["access_token"], false) || !IsString(o["refresh_token"], true)
                || !IsString(o["player_id"], true) || !IsString(o["environment_id"], true)) throw Corrupt();
            var expires = o["expires_at"];
            if (expires == null || expires.Type != JTokenType.Integer) throw Corrupt();
            try { return MwJson.ToModel<StoredSession>(o); }
            catch (JsonException) { throw Corrupt(); }
        }

        private static bool IsString(JToken t, bool optional)
        {
            if (t == null || t.Type == JTokenType.Null) return optional;
            return t.Type == JTokenType.String && (optional || !string.IsNullOrEmpty((string)t));
        }

        private static TokenStoreException Corrupt()
        {
            return TokenStoreException.Corrupt("The stored session is corrupt; it is treated as empty and the player signs in again.");
        }
    }
}
