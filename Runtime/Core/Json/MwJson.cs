using System;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>
    /// The one place the SDK configures Json.NET. Every JObject, JToken or model the SDK
    /// reads goes through <see cref="Parse"/> or <see cref="Deserialize{T}"/>; every body it writes goes
    /// through <see cref="Serialize"/>. Nothing else builds a reader.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>DateParseHandling.None</c>: Json.NET would otherwise turn any date-looking string inside a
    /// JObject into a DateTime and write it back in another format, so a document field
    /// <c>"at": "2026-12-06T10:00:00Z"</c> would come back changed.</item>
    /// <item><c>FloatParseHandling.Double</c> and <c>InvariantCulture</c>: a German phone must not write <c>2,5</c>.</item>
    /// <item><c>MissingMemberHandling.Ignore</c>: a field the server adds later is ignored on read.</item>
    /// <item><c>NullValueHandling.Ignore</c>: an optional field that is null is left out on write. A required
    /// field carries <c>NullValueHandling.Include</c> on its property, so it is always written (the write rule).</item>
    /// </list>
    /// </remarks>
    public static class MwJson
    {
        // Settings objects are cheap but not free; one is built and shared. Json.NET serialisers are
        // safe to share once configured and never mutated.
        private static readonly JsonSerializerSettings SettingsInstance = Build();
        private static readonly JsonSerializer SerializerInstance = JsonSerializer.Create(SettingsInstance);

        private static JsonSerializerSettings Build()
        {
            return new JsonSerializerSettings
            {
                DateParseHandling = DateParseHandling.None,
                DateFormatHandling = DateFormatHandling.IsoDateFormat,
                FloatParseHandling = FloatParseHandling.Double,
                Culture = CultureInfo.InvariantCulture,
                MissingMemberHandling = MissingMemberHandling.Ignore,
                NullValueHandling = NullValueHandling.Ignore,
                DefaultValueHandling = DefaultValueHandling.Include,
                TypeNameHandling = TypeNameHandling.None,
                MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
                Formatting = Formatting.None,
            };
        }

        // Tests read the settings through this; nothing outside the assembly (and its tests) can reach them.
        internal static JsonSerializerSettings Settings
        {
            get { return SettingsInstance; }
        }

        private static JsonTextReader Reader(string json)
        {
            var reader = new JsonTextReader(new StringReader(json))
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Double,
                Culture = CultureInfo.InvariantCulture,
            };
            return reader;
        }

        /// <summary>Parses any JSON value. Date-looking strings stay strings; whole numbers stay integers.</summary>
        /// <exception cref="JsonException">The text is not one JSON value.</exception>
        public static JToken Parse(string json)
        {
            if (json == null) throw new ArgumentNullException("json");
            using (var reader = Reader(json))
            {
                var token = JToken.ReadFrom(reader);
                // Json.NET stops after the first value; trailing text is a malformed body, not a body.
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.Comment)
                        throw new JsonReaderException("Additional text found after the JSON value.");
                }
                return token;
            }
        }

        /// <summary>Parses a JSON object. A body that is another kind of value throws.</summary>
        public static JObject ParseObject(string json)
        {
            var token = Parse(json);
            var obj = token as JObject;
            if (obj == null) throw new JsonReaderException("Expected a JSON object, got " + token.Type + ".");
            return obj;
        }

        /// <summary>Parses a body into a model. The model's properties carry their wire names.</summary>
        public static T Deserialize<T>(string json)
        {
            return Parse(json).ToObject<T>(SerializerInstance);
        }

        /// <summary>Converts an already-parsed token into a model, with the SDK's settings.</summary>
        public static T ToModel<T>(JToken token)
        {
            if (token == null) return default(T);
            return token.ToObject<T>(SerializerInstance);
        }

        /// <summary>Converts an already-parsed token into the given type, with the SDK's settings.</summary>
        internal static object ToModel(JToken token, Type type)
        {
            if (type == null) throw new ArgumentNullException("type");
            if (token == null) return null;
            return token.ToObject(type, SerializerInstance);
        }

        /// <summary>Writes a model or token as compact JSON by the write rule. A null value is <c>null</c>.</summary>
        /// <exception cref="ArgumentException">A double is NaN or Infinity, which JSON cannot carry.</exception>
        public static string Serialize(object value)
        {
            return ToToken(value).ToString(Formatting.None);
        }

        /// <summary>Converts a model to a token with the SDK's settings.</summary>
        /// <exception cref="ArgumentException">A double is NaN or Infinity, which JSON cannot carry.</exception>
        public static JToken ToToken(object value)
        {
            if (value == null) return JValue.CreateNull();
            // JToken.FromObject writes through a JTokenWriter, which keeps NaN/Infinity as plain floats
            // whatever FloatFormatHandling says; the failure would only come later, as text. Check here so
            // it is at the call, naming the field.
            var token = JToken.FromObject(value, SerializerInstance);
            CheckFinite(token);
            return token;
        }

        private static void CheckFinite(JToken token)
        {
            var all = token is JContainer c ? c.DescendantsAndSelf() : new[] { token };
            foreach (var t in all)
            {
                if (t.Type != JTokenType.Float) continue;
                var d = (double)t;
                if (double.IsNaN(d) || double.IsInfinity(d))
                    throw new ArgumentException("A number is NaN or Infinity and cannot be written as JSON (at " + t.Path + ").", "value");
            }
        }
    }
}
