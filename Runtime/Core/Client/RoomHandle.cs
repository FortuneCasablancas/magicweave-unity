using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>
    /// One room's shared state over HTTP, and its realtime connection: <see cref="Watch"/> as a spectator,
    /// <see cref="Join"/> holding a presence lease.
    /// </summary>
    public sealed class RoomHandle
    {
        /// <summary><c>expected_version</c> meaning "write whatever is there" (0 creates).</summary>
        public const long Overwrite = -1;

        private readonly MagicweaveClient _client;

        internal RoomHandle(MagicweaveClient client, string name)
        {
            _client = client;
            Name = name;
        }

        public string Name { get; private set; }

        /// <summary>A connection for this room that watches the roster without being on it (<c>Join</c> false).</summary>
        public RealtimeConnection Watch(RealtimeOptions options = null)
        {
            return _client.Realtime(For(options, false));
        }

        /// <summary>A connection for this room that holds a presence lease (<c>Join</c> true).</summary>
        public RealtimeConnection Join(RealtimeOptions options = null)
        {
            return _client.Realtime(For(options, true));
        }

        private RealtimeOptions For(RealtimeOptions o, bool join)
        {
            return new RealtimeOptions
            {
                Room = Name,
                Types = o == null ? null : o.Types,
                From = o == null ? null : o.From,
                Url = o == null ? null : o.Url,
                Join = join,
            };
        }

        /// <summary>Every key in the room (an absent list is empty).</summary>
        public async Task<IReadOnlyList<RoomStateEntry>> State()
        {
            return Wire.ReadList<RoomStateEntry>(await _client.Send(MagicweaveClient.Req("GET", "/v1/rooms/{0}/state", ("name", Name))), "entries");
        }

        /// <summary>One key, or null when it does not exist.</summary>
        public async Task<RoomStateEntry> Get(string key)
        {
            return await _client.OrNull<RoomStateEntry>(MagicweaveClient.Req("GET", "/v1/rooms/{0}/state/{1}", ("name", Name), ("key", key)));
        }

        /// <summary>Writes a key. <paramref name="expectedVersion"/> is required: 0 creates, the version you read
        /// is conditional, <see cref="Overwrite"/> replaces. A 409 is thrown, never retried.</summary>
        public async Task<RoomStateEntry> Set(string key, JToken value, long expectedVersion)
        {
            var request = MagicweaveClient.Req("PUT", "/v1/rooms/{0}/state/{1}", ("name", Name), ("key", key));
            var body = new JObject();
            body["value"] = value == null ? JValue.CreateNull() : value.DeepClone();
            body["expected_version"] = expectedVersion;
            request.JsonBody = MwJson.Serialize(body);
            return await _client.Call<RoomStateEntry>(request);
        }

        /// <summary>Deletes a key (204).</summary>
        public async Task Remove(string key)
        {
            await _client.Send(MagicweaveClient.Req("DELETE", "/v1/rooms/{0}/state/{1}", ("name", Name), ("key", key)));
        }
    }
}
