using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>What <see cref="MagicweaveClient.Realtime"/> opens.</summary>
    public sealed class RealtimeOptions
    {
        /// <summary>One room to watch, or null. Naming a room is also what admits that room's state events.</summary>
        public string Room { get; set; }

        /// <summary>Exact event type names (at most 16), or null for every type the scope admits.</summary>
        public IReadOnlyList<string> Types { get; set; }

        /// <summary>The last <c>seq</c> the game saw: the first subscribe resumes after it.</summary>
        public long? From { get; set; }

        /// <summary>Hold a presence lease on <see cref="Room"/>. Null means true when a room is named.</summary>
        public bool? Join { get; set; }

        /// <summary>The socket address, before the ticket's own and the client's configured one.</summary>
        public string Url { get; set; }
    }

    /// <summary>One event, as the server sent it. Unknown fields are ignored.</summary>
    [Preserve]
    public sealed class RealtimeEvent
    {
        [Preserve] public RealtimeEvent() { }
        [Preserve] [JsonProperty("id")] public string Id { get; set; }
        [Preserve] [JsonProperty("event_id")] public string EventId { get; set; }
        [Preserve] [JsonProperty("type")] public string Type { get; set; }
        [Preserve] [JsonProperty("tier")] public string Tier { get; set; }
        [Preserve] [JsonProperty("project_id")] public string ProjectId { get; set; }
        [Preserve] [JsonProperty("environment_id")] public string EnvironmentId { get; set; }
        [Preserve] [JsonProperty("player_id")] public string PlayerId { get; set; }
        [Preserve] [JsonProperty("room")] public string Room { get; set; }
        [Preserve] [JsonProperty("declared")] public bool? Declared { get; set; }
        [Preserve] [JsonProperty("occurred_at")] public string OccurredAt { get; set; }
        [Preserve] [JsonProperty("received_at")] public string ReceivedAt { get; set; }
        [Preserve] [JsonProperty("data")] public JObject Data { get; set; }
        [Preserve] [JsonProperty("stage")] public JObject Stage { get; set; }
        [Preserve] [JsonProperty("trace_id")] public string TraceId { get; set; }
        [Preserve] [JsonProperty("is_preview")] public bool? IsPreview { get; set; }
    }

    public enum ConnectionState { Connecting, Live, Reconnecting, Closed }

    /// <summary>What the game sees of a connection. <see cref="Resumed"/> is false only on the <c>Live</c> that
    /// follows a restart (events were lost: read the state over HTTP) and null otherwise.</summary>
    public sealed class ConnectionStatus
    {
        internal ConnectionStatus(ConnectionState state, bool? resumed, string reason)
        {
            State = state;
            Resumed = resumed;
            Reason = reason;
        }

        public ConnectionState State { get; private set; }
        public bool? Resumed { get; private set; }

        /// <summary>Why the connection is reconnecting or closed; null while connecting or live.</summary>
        public string Reason { get; private set; }
    }

    public enum PresenceChangeType { Sync, Join, Leave }

    /// <summary>One presence frame. <see cref="Players"/> is set on a sync, <see cref="Player"/> on a join or leave.</summary>
    public sealed class PresenceChange
    {
        internal PresenceChange(PresenceChangeType type, string room, IReadOnlyList<string> players, string player)
        {
            Type = type;
            Room = room;
            Players = players;
            Player = player;
        }

        public PresenceChangeType Type { get; private set; }
        public string Room { get; private set; }
        public IReadOnlyList<string> Players { get; private set; }
        public string Player { get; private set; }
    }
}
