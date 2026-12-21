using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    // Every call of the game API except realtime. A method named after its return type makes the
    // bare type name mean the method group inside this class, so those types are written global::Magicweave.X.
    public sealed partial class MagicweaveClient
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        // ---- plumbing ----

        /// <summary>Event properties from name, value pairs (the mirror's shapes).</summary>
        private static JObject Props(params object[] pairs)
        {
            var o = new JObject();
            for (int i = 0; i + 1 < pairs.Length; i += 2) o[(string)pairs[i]] = new JValue(pairs[i + 1]); // not FromObject: the game's global JsonConvert.DefaultSettings must not reach it
            return o;
        }

        internal Task<HttpAnswer> Send(ApiRequest request)
        {
            return _session.Send(request);
        }

        /// <summary>A request for a path template, every argument one percent-encoded segment, each given with
        /// the name of the public parameter it came from. A missing id is a bug in the game: an ArgumentException
        /// naming that parameter. Every Task-returning public method is <c>async</c>, so it reaches the game as a
        /// faulted task with nothing sent, as the TypeScript SDK does.</summary>
        internal static ApiRequest Req(string method, string template, params (string name, string value)[] segments)
        {
            var values = new string[segments.Length];
            for (int i = 0; i < segments.Length; i++)
                values[i] = Required(segments[i].value, segments[i].name);
            return ApiRequest.Create(method, template, values);
        }

        /// <summary>A required id or name: non-empty, else an ArgumentException naming <paramref name="param"/>
        /// (and <paramref name="member"/> when the id is a field of that argument).</summary>
        internal static string Required(string value, string param, string member = null)
        {
            if (string.IsNullOrEmpty(value))
                throw new ArgumentException((member == null ? param : param + "." + member) + " is required", param);
            return value;
        }

        /// <summary>A 404 is an answer, null, on the calls that name it. Anything else is thrown.</summary>
        internal async Task<T> OrNull<T>(ApiRequest request) where T : class
        {
            try
            {
                return await Call<T>(request);
            }
            catch (MagicweaveException e) when (e.Status == 404 && !e.IsSessionEnded)
            {
                return null;
            }
        }

        private async Task<IReadOnlyList<T>> ListOf<T>(ApiRequest request, string key)
        {
            return Wire.ReadList<T>(await Send(request), key);
        }

        // A null value is an optional key left out; a required id goes through Required first.
        private static string Body(params object[] pairs)
        {
            var o = new JObject();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                var value = pairs[i + 1];
                if (value == null) continue;
                o[(string)pairs[i]] = value is JToken ? ((JToken)value).DeepClone() : JToken.FromObject(value);
            }
            return MwJson.Serialize(o);
        }

        // ---- the player ----

        /// <summary>Who is signed in.</summary>
        public Task<Player> Me()
        {
            return Call<Player>(Req("GET", "/v1/me"));
        }

        /// <summary>The player's name and avatar, or null before they set one.</summary>
        public Task<PlayerProfile> Profile()
        {
            return OrNull<PlayerProfile>(Req("GET", "/v1/me/profile"));
        }

        /// <summary>Writes the whole profile: an avatar left out is cleared.</summary>
        public async Task<PlayerProfile> SetProfile(PlayerProfileWrite profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            var request = Req("PUT", "/v1/me/profile");
            request.JsonBody = MwJson.Serialize(profile);
            return await Call<PlayerProfile>(request);
        }

        /// <summary>Back to anonymous. A missing profile is not an error.</summary>
        public async Task DeleteProfile()
        {
            await Send(Req("DELETE", "/v1/me/profile"));
        }

        /// <summary>A custom token for the studio's own Firebase project. Called once after sign-in.</summary>
        public Task<global::Magicweave.FirebaseToken> FirebaseToken()
        {
            return Call<global::Magicweave.FirebaseToken>(Req("POST", "/v1/me/firebase-token"));
        }

        // ---- wallet, stats, events ----

        public Task<IReadOnlyList<Currency>> Currencies()
        {
            return ListOf<Currency>(Req("GET", "/v1/currencies"), "currencies");
        }

        public Task<IReadOnlyList<CurrencyBalance>> Wallet()
        {
            return ListOf<CurrencyBalance>(Req("GET", "/v1/wallet"), "balances");
        }

        /// <summary>Recent movements, newest first. <paramref name="limit"/> is 1-500 (default 100).</summary>
        public Task<IReadOnlyList<LedgerEntry>> WalletHistory(long? limit = null)
        {
            return ListOf<LedgerEntry>(Req("GET", "/v1/wallet/history").With("limit", limit), "entries");
        }

        public Task<IReadOnlyList<Stat>> Stats()
        {
            return ListOf<Stat>(Req("GET", "/v1/stats"), "stats");
        }

        /// <summary>Tells the platform something happened. The event id is the caller's and goes
        /// out unchanged on every send. A server key compiled into the game is refused after the send.</summary>
        public async Task<ClaimedEvent> Report(ClaimedEventRequest e)
        {
            if (e == null) throw new ArgumentNullException("e");
            var request = Req("POST", "/v1/events");
            var eventId = Required(e.EventId, "e", "EventId");
            var eventType = Required(e.Type, "e", "Type");
            request.JsonBody = MwJson.Serialize(new EventRequest
            {
                EventId = eventId,
                Type = eventType,
                OccurredAt = e.OccurredAt,
                Data = e.Data,
                Stage = e.Stage,
                Signature = e.Signature,
            });
            var accepted = await Call<EventAccepted>(request);
            if (accepted == null)
                throw new MagicweaveException(0, ErrorCodes.ServerError, "The server's answer could not be read as EventAccepted.",
                    "The response body was empty.");
            if (accepted.Trust != EventAcceptedTrust.Reported)
                throw new MagicweaveException(0, ErrorCodes.ServerCredentialInGameBuild,
                    "This build authenticated with a server key, so its events were confirmed rather than reported.",
                    "A server key must not ship inside a game: anyone can read it out of the binary and confirm anything. Issue a client key on the Connect & SDKs screen, and rotate this one.");
            _analytics.Mirror(Analytics.EventReported, eventId, Props("event_type", eventType, "event_id", eventId)); // the values validated before the send, not re-read from the caller's object
            return new ClaimedEvent
            {
                EventId = accepted.EventId,
                ReceivedAt = accepted.ReceivedAt,
                Trust = accepted.Trust,
                Effects = accepted.Effects ?? new List<EventEffect>(),
                Refused = accepted.Refused ?? new List<EventRefusal>(),
            };
        }

        // ---- sessions ----

        /// <summary>Starts a run. <paramref name="sessionKey"/> is sent as the Idempotency-Key, the one call
        /// that does. <paramref name="data"/> null sends no data key; an empty object sends <c>data: {}</c>.</summary>
        public async Task<GameSession> StartSession(string game, string sessionKey, JObject data = null)
        {
            Required(game, "game");
            Required(sessionKey, "sessionKey");
            var request = Req("POST", "/v1/sessions");
            request.IdempotencyKey = sessionKey;
            request.JsonBody = Body("game", game, "data", data);
            return await Call<GameSession>(request);
        }

        /// <summary>The run the player is in, or null on 204.</summary>
        public Task<GameSession> ActiveSession()
        {
            return Call<GameSession>(Req("GET", "/v1/sessions/active"));
        }

        public async Task<GameSession> FinishSession(string sessionId, JObject outcome = null)
        {
            var request = Req("POST", "/v1/sessions/{0}/finish", ("sessionId", sessionId));
            request.JsonBody = Body("outcome", outcome);
            return await Call<GameSession>(request);
        }

        public async Task<GameSession> AbandonSession(string sessionId)
        {
            return await Call<GameSession>(Req("POST", "/v1/sessions/{0}/abandon", ("sessionId", sessionId)));
        }

        public async Task<LeaderboardStanding> Leaderboard(string leaderboard, LeaderboardOptions o = null)
        {
            var request = Req("GET", "/v1/leaderboards/{0}", ("leaderboard", leaderboard));
            if (o != null) request.With("limit", o.Limit).With("league", o.League);
            return await Call<LeaderboardStanding>(request);
        }

        // ---- ads and entries ----

        /// <summary>A ticket before a rewarded ad. Sent once: a second send mints a second ticket.</summary>
        public async Task<global::Magicweave.AdIntent> AdIntent(AdIntentRequest r)
        {
            if (r == null) throw new ArgumentNullException("r");
            var request = Req("POST", "/v1/ads/intent");
            request.JsonBody = MwJson.Serialize(r);
            request.Retryable = false;
            return await Call<global::Magicweave.AdIntent>(request);
        }

        public async Task<global::Magicweave.AdEligibility> AdEligibility(string placement)
        {
            Required(placement, "placement");
            return await Call<global::Magicweave.AdEligibility>(Req("GET", "/v1/ads/eligibility").With("placement", placement));
        }

        public Task<IReadOnlyList<EntryCost>> EntryCosts()
        {
            return ListOf<EntryCost>(Req("GET", "/v1/entries/costs"), "entry_costs");
        }

        public async Task<global::Magicweave.EntryCost> EntryCost(string cost)
        {
            return await Call<global::Magicweave.EntryCost>(Req("GET", "/v1/entries/costs/{0}", ("cost", cost)));
        }

        /// <summary>Pays to enter: the entry id is the caller's and is what a refund names.</summary>
        public async Task<EntryCharge> Charge(EntryChargeRequest r)
        {
            if (r == null) throw new ArgumentNullException("r");
            Required(r.EntryId, "r", "EntryId");
            var request = Req("POST", "/v1/entries");
            request.JsonBody = MwJson.Serialize(r);
            return await Call<EntryCharge>(request);
        }

        public async Task<EntryCharge> Refund(string entryId)
        {
            return await Call<EntryCharge>(Req("POST", "/v1/entries/{0}/refund", ("entryId", entryId)));
        }

        // ---- items ----

        public Task<IReadOnlyList<ItemHolding>> Items()
        {
            return ListOf<ItemHolding>(Req("GET", "/v1/items"), "holdings");
        }

        public async Task<ItemHolding> Item(string item)
        {
            return await Call<ItemHolding>(Req("GET", "/v1/items/{0}", ("item", item)));
        }

        /// <summary>Movements of one item, newest first. <paramref name="limit"/> is 1-200 (default 50).</summary>
        public async Task<IReadOnlyList<ItemMovement>> ItemHistory(string item, long? limit = null)
        {
            return await ListOf<ItemMovement>(Req("GET", "/v1/items/{0}/history", ("item", item)).With("limit", limit), "movements");
        }

        public async Task<ItemMovement> Consume(string item, string consumeId, long quantity = 1)
        {
            var request = Req("POST", "/v1/items/{0}/consume", ("item", item));
            request.JsonBody = Body("consume_id", Required(consumeId, "consumeId"), "quantity", quantity);
            return await Call<ItemMovement>(request);
        }

        public async Task<ItemInstance> Equip(string item, string instance)
        {
            return await Call<ItemInstance>(Req("POST", "/v1/items/{0}/instances/{1}/equip", ("item", item), ("instance", instance)));
        }

        public async Task<ItemInstance> Unequip(string item, string instance)
        {
            return await Call<ItemInstance>(Req("POST", "/v1/items/{0}/instances/{1}/unequip", ("item", item), ("instance", instance)));
        }

        public async Task<ItemMovement> UseCharge(string item, string instance, string useId, long quantity = 1)
        {
            var request = Req("POST", "/v1/items/{0}/instances/{1}/use-charge", ("item", item), ("instance", instance));
            request.JsonBody = Body("use_id", Required(useId, "useId"), "quantity", quantity);
            return await Call<ItemMovement>(request);
        }

        // ---- wheels, boxes, streaks ----

        public Task<IReadOnlyList<Wheel>> Wheels()
        {
            return ListOf<Wheel>(Req("GET", "/v1/wheels"), "wheels");
        }

        public async Task<global::Magicweave.Wheel> Wheel(string w)
        {
            return await Call<global::Magicweave.Wheel>(Req("GET", "/v1/wheels/{0}", ("w", w)));
        }

        public async Task<global::Magicweave.Spin> Spin(string w, string spinId)
        {
            var request = Req("POST", "/v1/wheels/{0}/spin", ("w", w));
            request.JsonBody = Body("spin_id", Required(spinId, "spinId"));
            var spin = await Call<global::Magicweave.Spin>(request);
            if (spin != null && !spin.Replayed)
                _analytics.Mirror(Analytics.WheelSpun, null, Props("wheel", spin.Wheel ?? w, "spin_id", spin.SpinId ?? spinId, "segment_index", spin.SegmentIndex));
            return spin;
        }

        public Task<IReadOnlyList<global::Magicweave.Spin>> WheelSpins(long? limit = null)
        {
            return ListOf<global::Magicweave.Spin>(Req("GET", "/v1/wheels/spins").With("limit", limit), "spins");
        }

        public Task<IReadOnlyList<global::Magicweave.Box>> Boxes()
        {
            return ListOf<global::Magicweave.Box>(Req("GET", "/v1/boxes"), "boxes");
        }

        public async Task<global::Magicweave.Box> Box(string b)
        {
            return await Call<global::Magicweave.Box>(Req("GET", "/v1/boxes/{0}", ("b", b)));
        }

        /// <summary><paramref name="pulls"/> null sends no pulls key.</summary>
        public async Task<BoxDraw> OpenBox(string box, string drawId, long? pulls = null)
        {
            var request = Req("POST", "/v1/boxes/{0}/draws", ("box", box));
            request.JsonBody = Body("draw_id", Required(drawId, "drawId"), "pulls", pulls);
            var draw = await Call<BoxDraw>(request);
            if (draw != null && !draw.Replayed)
                _analytics.Mirror(Analytics.BoxOpened, null,
                    Props("box", draw.Box ?? box, "draw_id", draw.DrawId ?? drawId, "pulls", (long)(draw.Pulls == null ? 0 : draw.Pulls.Count)));
            return draw;
        }

        public async Task<IReadOnlyList<BoxDraw>> BoxDraws(string box, long? limit = null)
        {
            return await ListOf<BoxDraw>(Req("GET", "/v1/boxes/{0}/draws", ("box", box)).With("limit", limit), "draws");
        }

        public Task<IReadOnlyList<global::Magicweave.Streak>> Streaks()
        {
            return ListOf<global::Magicweave.Streak>(Req("GET", "/v1/streaks"), "streaks");
        }

        public async Task<global::Magicweave.Streak> Streak(string rule)
        {
            return await Call<global::Magicweave.Streak>(Req("GET", "/v1/streaks/{0}", ("rule", rule)));
        }

        public async Task<IReadOnlyList<StreakCheckIn>> StreakCheckIns(string rule, long? limit = null)
        {
            return await ListOf<StreakCheckIn>(Req("GET", "/v1/streaks/{0}/history", ("rule", rule)).With("limit", limit), "check_ins");
        }

        // ---- coins and shops ----

        public Task<CoinWallet> Coins()
        {
            return Call<CoinWallet>(Req("GET", "/v1/coins"));
        }

        /// <summary>Opens the player's coin wallet. Sends no body.</summary>
        public Task<CoinWallet> JoinCoins()
        {
            return Call<CoinWallet>(Req("POST", "/v1/coins/join"));
        }

        public Task<IReadOnlyList<Shop>> Shops()
        {
            return ListOf<Shop>(Req("GET", "/v1/shops"), "shops");
        }

        /// <summary>The shelf and the player's coins (null when the answer carries none or not a whole number).</summary>
        public async Task<ShopShelf> ShopListings(string shop)
        {
            var answer = await Send(Req("GET", "/v1/shops/{0}/listings", ("shop", shop)));
            var shelf = new ShopShelf { Listings = new List<ShopListing>() };
            if (string.IsNullOrWhiteSpace(answer.Body)) return shelf;
            try
            {
                var body = MwJson.ParseObject(answer.Body); // once: the list and the coins come from the same parse
                shelf.Listings = Wire.ListIn<ShopListing>(body, "listings");
                var coins = body["coins"];
                if (coins != null && coins.Type == JTokenType.Integer) shelf.Coins = (long)coins;
                else if (coins != null && coins.Type == JTokenType.Float && Math.Floor((double)coins) == (double)coins
                    && Math.Abs((double)coins) < 9007199254740992d) shelf.Coins = (long)(double)coins;
            }
            catch (Exception e)
            {
                throw Wire.Unreadable(answer, e);
            }
            return shelf;
        }

        public async Task<global::Magicweave.ShopListing> ShopListing(string shop, string listing)
        {
            return await Call<global::Magicweave.ShopListing>(Req("GET", "/v1/shops/{0}/listings/{1}", ("shop", shop), ("listing", listing)));
        }

        /// <summary>Buys a listing; the body is exactly <c>{purchase_id}</c>. A 200 is not always a delivery:
        /// read it with <see cref="ShopHelpers.DeliveredOf"/>.</summary>
        public async Task<ShopPurchase> Buy(string shop, string listing, string purchaseId)
        {
            var request = Req("POST", "/v1/shops/{0}/listings/{1}/purchases", ("shop", shop), ("listing", listing));
            request.JsonBody = Body("purchase_id", Required(purchaseId, "purchaseId"));
            var purchase = await Call<ShopPurchase>(request);
            // Any answer that says completed, replayed or not; the once-key keeps a repeat out.
            if (purchase != null && purchase.State == PurchaseState.Completed)
            {
                var id = purchase.PurchaseId ?? purchaseId;
                _analytics.Mirror(Analytics.PurchaseCompleted, id, Props("shop", purchase.Shop ?? shop, "listing", purchase.Listing ?? listing, "purchase_id", id));
            }
            return purchase;
        }

        public async Task<IReadOnlyList<ShopPurchase>> Purchases(string shop, string listing, long? limit = null)
        {
            return await ListOf<ShopPurchase>(Req("GET", "/v1/shops/{0}/listings/{1}/purchases", ("shop", shop), ("listing", listing)).With("limit", limit), "purchases");
        }

        // ---- saves ----

        public Task<IReadOnlyList<SaveSummary>> ListSaves()
        {
            return ListOf<SaveSummary>(Req("GET", "/v1/saves"), "saves");
        }

        /// <summary>The save with its bytes and text, or null on 404.</summary>
        public async Task<SaveContents> ReadSave(string slot)
        {
            HttpAnswer answer;
            try
            {
                answer = await Send(Req("GET", "/v1/saves/{0}", ("slot", slot)));
            }
            catch (MagicweaveException e) when (e.Status == 404 && !e.IsSessionEnded)
            {
                return null;
            }
            var save = MwTransport.Read<Save>(answer);
            if (save == null) return null;
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(save.Data ?? string.Empty);
            }
            catch (FormatException e)
            {
                throw new MagicweaveException(0, ErrorCodes.ServerError, "The save's data was not valid base64.",
                    "The response body was not the JSON this call returns.", null, answer.Header("X-Request-Id"), null, false, e);
            }
            var text = Utf8.GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1); // TS's TextDecoder drops a leading BOM
            return new SaveContents
            {
                Slot = save.Slot,
                Version = save.Version,
                Size = save.Size,
                CreatedAt = save.CreatedAt,
                UpdatedAt = save.UpdatedAt,
                Bytes = bytes,
                Text = text,
            };
        }

        /// <summary>Writes a save: standard base64 with padding, <paramref name="expectedVersion"/> required
        /// (<see cref="SaveVersion.Empty"/>, a version you read, or <see cref="SaveVersion.Replace"/>).</summary>
        public async Task<SaveSummary> WriteSave(string slot, byte[] data, long expectedVersion)
        {
            if (data == null) throw new ArgumentNullException("data");
            var request = Req("PUT", "/v1/saves/{0}", ("slot", slot));
            request.JsonBody = MwJson.Serialize(new SaveWrite { Data = Convert.ToBase64String(data), ExpectedVersion = expectedVersion });
            return await Call<SaveSummary>(request);
        }

        /// <summary>As the byte overload; the text is encoded as UTF-8.</summary>
        public async Task<SaveSummary> WriteSave(string slot, string data, long expectedVersion)
        {
            if (data == null) throw new ArgumentNullException("data");
            return await WriteSave(slot, Utf8.GetBytes(data), expectedVersion);
        }

        public async Task DeleteSave(string slot)
        {
            await Send(Req("DELETE", "/v1/saves/{0}", ("slot", slot)));
        }

        // ---- documents ----

        public Task<IReadOnlyList<DocumentCollection>> Collections()
        {
            return ListOf<DocumentCollection>(Req("GET", "/v1/documents"), "collections");
        }

        /// <summary>One page. Each filter is its own <c>filter</c> value; order filter, after, limit; no filters,
        /// no parameter.</summary>
        public async Task<DocumentPage> Documents(string collection, QueryDocumentsOptions o = null)
        {
            var request = Req("GET", "/v1/documents/{0}", ("collection", collection));
            if (o != null)
            {
                foreach (var f in FilterJson.Serialize(o.Filters)) request.With("filter", f);
                request.With("after", o.After).With("limit", o.Limit);
            }
            var page = await Call<DocumentPage>(request) ?? new DocumentPage(); // Absent is empty
            if (page.Documents == null) page.Documents = new List<global::Magicweave.Document>();
            return page;
        }

        /// <summary>The document, or null on 404.</summary>
        public async Task<global::Magicweave.Document> Document(string collection, string documentId)
        {
            return await OrNull<global::Magicweave.Document>(Req("GET", "/v1/documents/{0}/{1}", ("collection", collection), ("documentId", documentId)));
        }

        /// <summary>Creates a document; the server picks the id. Sent once: it has no id to make a resend safe.</summary>
        public async Task<global::Magicweave.Document> CreateDocument(string collection, JObject data)
        {
            var request = Req("POST", "/v1/documents/{0}", ("collection", collection));
            if (data == null) throw new ArgumentNullException("data");
            request.JsonBody = Body("data", data);
            request.Retryable = false;
            return await Call<global::Magicweave.Document>(request);
        }

        /// <summary>Replaces a document: 0 creates, a version you read is conditional, -1 replaces.</summary>
        public async Task<global::Magicweave.Document> PutDocument(string collection, string id, JObject data, long expectedVersion)
        {
            return await WriteDocument("PUT", collection, id, data, expectedVersion);
        }

        /// <summary>Merges into a document. A missing document is a thrown 404.</summary>
        public async Task<global::Magicweave.Document> PatchDocument(string collection, string id, JObject data, long expectedVersion)
        {
            return await WriteDocument("PATCH", collection, id, data, expectedVersion);
        }

        private async Task<global::Magicweave.Document> WriteDocument(string method, string collection, string id, JObject data, long expectedVersion)
        {
            var request = Req(method, "/v1/documents/{0}/{1}", ("collection", collection), ("id", id));
            if (data == null) throw new ArgumentNullException("data");
            request.JsonBody = Body("data", data, "expected_version", expectedVersion);
            return await Call<global::Magicweave.Document>(request);
        }

        public async Task DeleteDocument(string collection, string id)
        {
            await Send(Req("DELETE", "/v1/documents/{0}/{1}", ("collection", collection), ("id", id)));
        }

        // ---- rooms ----

        public RoomHandle Room(string name)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("a room name is required", "name");
            return new RoomHandle(this, name);
        }

        // ---- consent, deletion ----

        public Task<IReadOnlyList<Consent>> Consents()
        {
            return ListOf<Consent>(Req("GET", "/v1/me/consent"), "consents");
        }

        /// <summary>Records a decision for any purpose slug the server accepts. <paramref name="policyVersion"/>
        /// null sends no policy_version.</summary>
        public async Task<Consent> SetConsent(string purpose, bool granted, string policyVersion = null)
        {
            var request = Req("PUT", "/v1/me/consent/{0}", ("purpose", purpose));
            request.JsonBody = Body("granted", granted, "policy_version", policyVersion);
            return await Call<Consent>(request);
        }

        public Task<global::Magicweave.AccountDeletion> RequestAccountDeletion()
        {
            return Call<global::Magicweave.AccountDeletion>(Req("POST", "/v1/account/deletion"));
        }

        /// <summary>The pending deletion, or null on 404.</summary>
        public Task<global::Magicweave.AccountDeletion> AccountDeletion()
        {
            return OrNull<global::Magicweave.AccountDeletion>(Req("GET", "/v1/account/deletion"));
        }

        public Task<global::Magicweave.AccountDeletion> CancelAccountDeletion()
        {
            return Call<global::Magicweave.AccountDeletion>(Req("DELETE", "/v1/account/deletion"));
        }
    }
}
