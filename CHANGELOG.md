# Changelog

## [2.3.0] - 2026-12-22

- Event effects have `Replayed` (that rule had already applied this event) and `StatDelta` (how far the rule moved a stat).
- A refused reward with reason `reward_limit_reached` has `ResetAt`: when the limit opens again.
- A leaderboard has `PeriodEndsAt`: when this period closes.
- The README says what has been tested (the Unity editor and WebGL) and that Android has not run on a device yet.
- `package.json` links to the docs, this changelog, the licence and the public repository.

## [2.2.0] - 2026-12-21

First public release of the Magicweave SDK for Unity (2022.3 and later). It is numbered 2.2.0 to match the TypeScript SDK and the API contract it is tested against. The licence is Apache-2.0. Install it by git URL (see the README).

What is in it:

- Sign in (guest and the other providers), a session that refreshes itself, and every call of the game API: wallet, stats, events, shops, items, wheels, boxes, streaks, leaderboards, saves, documents, consents and account deletion.
- Realtime rooms with reconnect, a PostHog mirror with consent, and token stores for PlayerPrefs, the browser and the Android Keystore.
- Works in WebGL, desktop and Android. A WebGL game must list its web address on the environment.
- `AGENTS.md` in the package: the short rules for a coding agent that writes game code with the SDK.

In detail:

- A saved player is protected: if the token store's `Load` fails, the SDK reports it and signs in, but writes nothing to the store for the life of that client, so the saved player is still there next launch. A store marks an entry that can never be read with `TokenStoreException.Corrupt(...)`; then the new session is saved over it. A Keystore failure that could be a busy Keystore is treated as corrupt only after the same load has failed that way on 3 launches in a row.
- A native realtime socket (`Socket`, `SslStream` and the HTTP/1.1 upgrade), so `Close()`, the handshake timeout and a host destroy always end a stalled connection. The upgrade answer is checked strictly.
- An optional realtime proxy (non-WebGL): `MagicweaveSocketOptions.ProxyUrl`, or the `Realtime Proxy URL` field of the settings asset plus `settings.ApplyProxy()`. Nothing is auto-detected and credentials are never logged.
- Model names match the TypeScript and Godot SDKs: `Wallet()` returns `CurrencyBalance` (with `Balance`) and `Leaderboard()` returns `LeaderboardStanding`.
- WebGL realtime over the browser's `WebSocket`.
- A `MagicweaveSettings` asset (Assets > Create > Magicweave > Settings) with an inspector, and `MagicweaveOptions.FromSettings(settings, signIn)`. A PostHog personal API key (phx_) is refused, and a Magicweave server key is caught on the first `Report`.
- Token stores: `TokenStores.PlayerPrefs`, `Browser`, `AndroidKeystore` (AES-GCM, API 23+) and `Platform`. A corrupt or undecryptable stored session is reported and treated as empty.
- Depends only on the built-in `com.unity.modules.unitywebrequest` and `com.unity.nuget.newtonsoft-json`.
