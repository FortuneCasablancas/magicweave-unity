using Newtonsoft.Json;

namespace Magicweave
{
    /// <summary>What a token store holds. Wire names are snake_case (the same form the Godot SDK stores). The SDK never mutates an instance it handed to a store; a store should not alias one either.</summary>
    [Preserve]
    public sealed class StoredSession
    {
        [Preserve]
        public StoredSession() { }

        [Preserve]
        [JsonProperty("access_token", NullValueHandling = NullValueHandling.Ignore)]
        public string AccessToken { get; set; }

        /// <summary>Null for a session that cannot be refreshed; such a session ends when its token is refused.</summary>
        [Preserve]
        [JsonProperty("refresh_token", NullValueHandling = NullValueHandling.Ignore)]
        public string RefreshToken { get; set; }

        /// <summary>Epoch milliseconds: the local clock at receipt plus <c>expires_in</c> x 1000.</summary>
        [Preserve]
        [JsonProperty("expires_at")]
        public long ExpiresAt { get; set; }

        [Preserve]
        [JsonProperty("player_id", NullValueHandling = NullValueHandling.Ignore)]
        public string PlayerId { get; set; }

        [Preserve]
        [JsonProperty("environment_id", NullValueHandling = NullValueHandling.Ignore)]
        public string EnvironmentId { get; set; }

        public StoredSession Clone()
        {
            return new StoredSession
            {
                AccessToken = AccessToken,
                RefreshToken = RefreshToken,
                ExpiresAt = ExpiresAt,
                PlayerId = PlayerId,
                EnvironmentId = EnvironmentId,
            };
        }
    }
}
