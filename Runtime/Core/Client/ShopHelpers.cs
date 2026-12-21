using System;
using System.Collections.Generic;

namespace Magicweave
{
    /// <summary>The pure shop helpers. Nothing here reads the network or the device clock.</summary>
    public static class ShopHelpers
    {
        /// <summary>The magic shop's key.</summary>
        public const string MagicweaveShop = "magicweave";

        // The clock <c>now == null</c> reads. Set by Connect; Core never reads the wall clock itself.
        // Process-wide static state, reset to null when the domain reload is disabled.
        internal static IMwRuntime Clock;

        /// <summary>What a completed purchase delivered, or null for any other state (processing, held,
        /// failed, refunded, or a value this SDK does not know).</summary>
        public static Delivered DeliveredOf(ShopPurchase purchase)
        {
            if (purchase == null || purchase.State != PurchaseState.Completed) return null;
            return new Delivered
            {
                Grants = purchase.Grants ?? new List<ListingGrant>(),
                Code = purchase.Code,
                Pin = purchase.Pin,
            };
        }

        /// <summary>True for <c>processing</c> only.</summary>
        public static bool IsPurchasePending(ShopPurchase purchase)
        {
            return purchase != null && purchase.State == PurchaseState.Processing;
        }

        /// <summary>The negation of <see cref="IsPurchasePending"/>; <c>held</c> and unknown states are settled.</summary>
        public static bool IsPurchaseSettled(ShopPurchase purchase)
        {
            return !IsPurchasePending(purchase);
        }

        /// <summary>With the shelf <c>ShopListings</c> returned. <paramref name="now"/> is an RFC 3339 time with
        /// an offset; null reads the SDK's clock, and a <paramref name="now"/> that does not parse (or no clock
        /// yet) skips the two date checks: the server's clock decides.</summary>
        public static BuyBlocker WhyNotBuyable(ShopListing listing, ShopShelf shelf, string now = null)
        {
            return WhyNotBuyable(listing, shelf == null ? (long?)null : shelf.Coins, now);
        }

        /// <summary>With the shelf's coins already unpacked: null means no coin wallet.</summary>
        public static BuyBlocker WhyNotBuyable(ShopListing listing, long? coins, string now = null)
        {
            if (listing == null) throw new ArgumentNullException("listing");
            if (listing.Stock.HasValue && listing.Stock.Value <= 0)
                return new BuyBlocker { Reason = BuyBlockReason.OutOfStock };
            if (listing.Limit.HasValue && listing.Bought >= listing.Limit.Value)
                return new BuyBlocker { Reason = BuyBlockReason.LimitReached, Limit = listing.Limit.Value, Bought = listing.Bought };

            long nowTicks;
            if (NowTicks(now, out nowTicks))
            {
                long from;
                if (!string.IsNullOrEmpty(listing.AvailableFrom) && Rfc3339.TryParse(listing.AvailableFrom, out from) && nowTicks < from)
                    return new BuyBlocker { Reason = BuyBlockReason.NotOnSaleYet, From = listing.AvailableFrom };
                long until;
                if (!string.IsNullOrEmpty(listing.AvailableUntil) && Rfc3339.TryParse(listing.AvailableUntil, out until) && nowTicks >= until)
                    return new BuyBlocker { Reason = BuyBlockReason.NoLongerOnSale, Until = listing.AvailableUntil };
            }

            if (listing.CoinPrice == null) return null; // a currency price is never judged here
            long price = listing.CoinPrice.Coins;
            if (!coins.HasValue) return new BuyBlocker { Reason = BuyBlockReason.NoCoinWallet, CoinPrice = price };
            if (coins.Value < price)
                return new BuyBlocker { Reason = BuyBlockReason.NotEnoughCoins, CoinPrice = price, Coins = coins.Value };
            return null;
        }

        private static bool NowTicks(string now, out long ticks)
        {
            if (now != null) return Rfc3339.TryParse(now, out ticks);
            var clock = Clock;
            if (clock == null) { ticks = 0; return false; }
            ticks = clock.Now() * Rfc3339.TicksPerMs;
            return true;
        }
    }
}
