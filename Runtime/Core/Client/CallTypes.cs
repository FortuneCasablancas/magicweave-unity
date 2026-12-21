using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>Which slice of a board <c>Leaderboard</c> reads. Null members are left off the request.</summary>
    public sealed class LeaderboardOptions
    {
        /// <summary>How many ranked players, 1-100. The server's default is 20.</summary>
        public long? Limit { get; set; }

        /// <summary>A tier, on a board with leagues. Left out, the player's own.</summary>
        public string League { get; set; }
    }

    /// <summary>The two <c>expected_version</c> values that are not a version you read.</summary>
    public static class SaveVersion
    {
        /// <summary>I believe this slot is empty. Refused with 409 if it is not.</summary>
        public const long Empty = 0;

        /// <summary>Replace whatever is there. Last write wins, because you asked for it.</summary>
        public const long Replace = -1;
    }

    /// <summary>A save with its bytes: the summary fields plus what was written, decoded.</summary>
    [Preserve]
    public sealed class SaveContents
    {
        [Preserve] public SaveContents() { }

        [Preserve][JsonProperty("slot")] public string Slot { get; set; }
        [Preserve][JsonProperty("version")] public long Version { get; set; }
        [Preserve][JsonProperty("size")] public long Size { get; set; }
        [Preserve][JsonProperty("created_at")] public string CreatedAt { get; set; }
        [Preserve][JsonProperty("updated_at")] public string UpdatedAt { get; set; }

        /// <summary>What was written, decoded from the wire's base64.</summary>
        [JsonIgnore] public byte[] Bytes { get; set; }

        /// <summary>The same bytes read as UTF-8: what a game storing JSON wants.</summary>
        [Preserve][JsonProperty("text")] public string Text { get; set; }

        /// <summary>The wire form of <see cref="Bytes"/> (standard base64 with padding), for re-serialising.</summary>
        [Preserve][JsonProperty("data")]
        internal string DataBase64
        {
            get { return Bytes == null ? null : Convert.ToBase64String(Bytes); }
            set { Bytes = value == null ? null : Convert.FromBase64String(value); }
        }
    }

    /// <summary>What <c>ShopListings</c> returns: the shelf and the player's MagicCoin balance, or null
    /// when the player has no coin wallet.</summary>
    public sealed class ShopShelf
    {
        public IReadOnlyList<ShopListing> Listings { get; set; }
        public long? Coins { get; set; }
    }

    /// <summary>The operators of a document filter.</summary>
    public static class DocumentFilterOperator
    {
        public const string Eq = "eq";
        public const string Ne = "ne";
        public const string Gt = "gt";
        public const string Gte = "gte";
        public const string Lt = "lt";
        public const string Lte = "lte";
        public const string Exists = "exists";
    }

    /// <summary>One document filter. <see cref="Value"/> may be a string, bool, any number, null or a JToken;
    /// it is ignored for <c>exists</c>.</summary>
    public sealed class DocumentFilter
    {
        public string Field { get; set; }
        public string Op { get; set; }
        public object Value { get; set; }
    }

    public sealed class QueryDocumentsOptions
    {
        public IReadOnlyList<DocumentFilter> Filters { get; set; }
        public string After { get; set; }
        public long? Limit { get; set; }
    }

    /// <summary>An event a game reports: there is no player id on it.</summary>
    public sealed class ClaimedEventRequest
    {
        /// <summary>Yours, 1-255 characters. Generate it before sending and reuse it on every retry.</summary>
        public string EventId { get; set; }
        public string Type { get; set; }
        public string OccurredAt { get; set; }
        public JObject Data { get; set; }
        public Dictionary<string, string> Stage { get; set; }
        public EventSignature Signature { get; set; }
    }

    /// <summary>What <c>Report</c> returns: the answer of a call the server marked <c>reported</c>.</summary>
    [Preserve]
    public sealed class ClaimedEvent
    {
        [Preserve] public ClaimedEvent() { }

        [Preserve][JsonProperty("event_id", NullValueHandling = NullValueHandling.Include)] public string EventId { get; set; }
        [Preserve][JsonProperty("received_at", NullValueHandling = NullValueHandling.Include)] public string ReceivedAt { get; set; }
        [Preserve][JsonProperty("trust", NullValueHandling = NullValueHandling.Include)] public string Trust { get; set; }
        [Preserve][JsonProperty("effects", NullValueHandling = NullValueHandling.Include)] public List<EventEffect> Effects { get; set; }

        /// <summary>Every synchronous rule that matched and was not applied. Empty, never null.</summary>
        [Preserve][JsonProperty("refused", NullValueHandling = NullValueHandling.Include)] public List<EventRefusal> Refused { get; set; }
    }

    /// <summary>What <see cref="ShopHelpers.DeliveredOf"/> returns for a completed purchase.</summary>
    [Preserve]
    public sealed class Delivered
    {
        [Preserve] public Delivered() { }

        [Preserve][JsonProperty("grants", NullValueHandling = NullValueHandling.Include)] public List<ListingGrant> Grants { get; set; }
        [Preserve][JsonProperty("code")] public string Code { get; set; }
        [Preserve][JsonProperty("pin")] public string Pin { get; set; }
    }

    /// <summary>The reasons <see cref="BuyBlocker.Reason"/> takes.</summary>
    public static class BuyBlockReason
    {
        public const string OutOfStock = "out_of_stock";
        public const string LimitReached = "limit_reached";
        public const string NotOnSaleYet = "not_on_sale_yet";
        public const string NoLongerOnSale = "no_longer_on_sale";
        public const string NoCoinWallet = "no_coin_wallet";
        public const string NotEnoughCoins = "not_enough_coins";
    }

    /// <summary>Why a listing cannot be bought right now. Only the members its reason names are set.</summary>
    [Preserve]
    public sealed class BuyBlocker
    {
        [Preserve] public BuyBlocker() { }

        [Preserve][JsonProperty("reason", NullValueHandling = NullValueHandling.Include)] public string Reason { get; set; }
        [Preserve][JsonProperty("limit")] public long? Limit { get; set; }
        [Preserve][JsonProperty("bought")] public long? Bought { get; set; }
        [Preserve][JsonProperty("from")] public string From { get; set; }
        [Preserve][JsonProperty("until")] public string Until { get; set; }
        [Preserve][JsonProperty("coin_price")] public long? CoinPrice { get; set; }
        [Preserve][JsonProperty("coins")] public long? Coins { get; set; }
    }
}
