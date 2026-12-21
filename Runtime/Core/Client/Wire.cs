using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>Reads for the answers that are not one plain model.</summary>
    internal static class Wire
    {
        /// <summary>The list under <paramref name="key"/>; an absent list or an empty body is empty. Anything
        /// else under the key is not the JSON this call returns: status 0 <c>server_error</c>.</summary>
        public static List<T> ReadList<T>(HttpAnswer answer, string key)
        {
            if (string.IsNullOrWhiteSpace(answer.Body)) return new List<T>();
            try
            {
                return ListIn<T>(MwJson.ParseObject(answer.Body), key);
            }
            catch (Exception e)
            {
                throw Unreadable(answer, e);
            }
        }

        /// <summary>The list under <paramref name="key"/> of an already-parsed body: absent or null is empty, a
        /// non-array is a <see cref="FormatException"/> for the caller to wrap with <see cref="Unreadable"/>.</summary>
        public static List<T> ListIn<T>(JObject body, string key)
        {
            var token = body[key];
            if (token == null || token.Type == JTokenType.Null) return new List<T>();
            var array = token as JArray;
            if (array == null) throw new FormatException("\"" + key + "\" is not a list.");
            return MwJson.ToModel<List<T>>(array) ?? new List<T>();
        }

        public static MagicweaveException Unreadable(HttpAnswer answer, Exception inner)
        {
            return new MagicweaveException(0, ErrorCodes.ServerError, "The server's answer could not be read.",
                "The response body was not the JSON this call returns.", null, answer.Header("X-Request-Id"), null, false, inner);
        }
    }
}
