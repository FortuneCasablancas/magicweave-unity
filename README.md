# Magicweave SDK for Unity

The Magicweave game backend for Unity 2022.3 and later: sign-in, wallet, stats, items, shops, leaderboards, saves, rooms and realtime. Package `xyz.magicweave.sdk`, namespace `Magicweave`. Tested in the Unity editor and in a WebGL player. Android compiles, but has not been tested on a device yet.

Version 2.3.0. It is tested against the same API contract as the TypeScript SDK. Licence: Apache-2.0.

## Install

Add this line to your project's `Packages/manifest.json`, under `dependencies`:

```json
"xyz.magicweave.sdk": "https://github.com/FortuneCasablancas/magicweave-unity.git#v2.3.0"
```

Or in Unity: **Window > Package Manager > + > Add package from git URL**, and paste `https://github.com/FortuneCasablancas/magicweave-unity.git#v2.3.0`. To update, change the tag after `#`. The package needs `com.unity.nuget.newtonsoft-json`; Unity installs it for you.

`AGENTS.md` inside the package holds the short rules for a coding agent that writes game code with the SDK. Point your agent at it.

## Keys

The **client key** (a client id and secret) goes in the game. It is made for that. A **server key never goes in a game**: anyone can read it out of the build. If a build is signed in with a server key, `Report` throws `server_credential_in_game_build`. Issue a client key on the Connect & SDKs screen and rotate the server key.

## Define things beforehand

The game only reads and reports. It never creates currencies, stats, items, leaderboards, shops or any other definition at runtime. Define them before you ship, in the Magicweave console or with the Magicweave MCP tools. Then the game reads the wallet, reports events, and the rules you defined pay out.

## Quick start

Create a settings asset: **Assets > Create > Magicweave > Settings**. Fill in the base URL, the client id and the client secret (a client key). Put the asset where your game can load it (a field on a MonoBehaviour is enough).

```csharp
using System;
using System.Threading.Tasks;
using Magicweave;
using Newtonsoft.Json.Linq;
using UnityEngine;

public class Backend : MonoBehaviour
{
    [SerializeField] MagicweaveSettings settings;
    MagicweaveClient client;

    async void Start()
    {
        try
        {
            // The identifier is a stable per-install id that your game makes and saves. Keep it, so the player keeps the same account.
            var options = MagicweaveOptions.FromSettings(settings, new SignIn { Provider = "guest", Identifier = InstallId() });
            options.TokenStore = TokenStores.Platform("my-game"); // keeps the player signed in between runs
            client = await MagicweaveClient.Connect(options);
            Debug.Log("player " + client.PlayerId);

            // Read the wallet.
            var wallet = await client.Wallet();
            foreach (var b in wallet) Debug.Log(b.CurrencyKey + ": " + b.Balance);

            // Report an event. Make the id, save it, then send (see "Ids" below).
            var eventId = Guid.NewGuid().ToString("N");
            PlayerPrefs.SetString("pending-event", eventId); PlayerPrefs.Save();
            var claimed = await client.Report(new ClaimedEventRequest
            {
                EventId = eventId,
                Type = "level_completed",
                Data = new JObject { ["level"] = 3 },
            });
            PlayerPrefs.DeleteKey("pending-event");
            foreach (var effect in claimed.Effects) Debug.Log("a rule paid out: " + effect.Rule);

            // Buy a listing. The purchase id is made once per intended purchase, saved first, and reused on a retry.
            var purchaseId = Guid.NewGuid().ToString("N");
            PlayerPrefs.SetString("pending-purchase", purchaseId); PlayerPrefs.Save();
            var purchase = await client.Buy("main-shop", "starter-pack", purchaseId);
            PlayerPrefs.DeleteKey("pending-purchase");
            Debug.Log("purchase " + purchase.State);
        }
        catch (MagicweaveException e)
        {
            Handle(e);
        }
    }

    static string InstallId()
    {
        var id = PlayerPrefs.GetString("install-id", "");
        if (id == "") { id = Guid.NewGuid().ToString("N"); PlayerPrefs.SetString("install-id", id); PlayerPrefs.Save(); }
        return id;
    }

    void Handle(MagicweaveException e) { /* see "Errors" below */ }
}
```

`MagicweaveClient.Connect` is the only way to get a client. A stored session wins over `SignIn`: to sign in as someone else, call `client.SignOut()` first. Without the settings asset, fill `MagicweaveOptions` yourself: `BaseUrl`, `ClientId`, `ClientSecret`, `SignIn`.

## Errors

Every failed call throws one type, `MagicweaveException`. Branch on `Code`, never on `Message`:

```csharp
try
{
    await client.Buy("main-shop", "starter-pack", purchaseId);
}
catch (MagicweaveException e)
{
    if (e.Is(ErrorCodes.InsufficientBalance)) ShowNotEnough();
    else if (e.IsSessionEnded) ShowSignIn();       // the refresh was refused; the session is over
    else if (e.IsRetryable) ShowTryAgain();        // the SDK already retried what is safe to retry
    else Debug.LogWarning(e.Code + ": " + e.Hint);
}
```

`ErrorCodes` holds the code constants. `Status`, `Code`, `Hint`, `DocsUrl`, `RequestId` and `RetryAfter` (seconds, or null) are on the exception. `IsRetryable`, `IsAuthFailure`, `IsPermissionFailure` and `IsSessionEnded` answer the usual questions. Pass `OnSessionEnded` in the options to hear about a refused refresh. Options are checked before anything is sent: a bad one throws `invalid_configuration` and never repeats a secret.

## Ids

A write that pays out or changes something takes an id your game makes: `Report` takes `EventId`, `Buy` takes `purchaseId`, and so on for charges, item use, spins and box draws. **Save the id before the call.** After a crash, call again with the same id: a repeated answer is a success. A new action gets a new id; a retry of the same action gets the same id.

Each entry of `Report`'s `Effects` has `Replayed` (`true`: that rule had already applied this event and nothing moved now; missing does not prove a first delivery) and `StatDelta` (how far the rule moved a stat; on a replay, the first answer's amount). Both are `null` when the server leaves them out. A `Refused` entry with reason `reward_limit_reached` has `ResetAt`: when the limit opens again. `Leaderboard()` returns `PeriodEndsAt`: when this period closes, `null` on a board with no end, and in the past once a board has finished. The two times are strings in RFC 3339 form.

## Web games (WebGL)

A WebGL build can call Magicweave only from a web address listed on your environment. Add the exact address (for example `https://my-game.example.com`, no path) on **Connect & SDKs > Web addresses**, or with the MCP tool `set_allowed_origins`. Native builds send no web address and need none. In a WebGL player the token store is the browser's `localStorage` and the realtime socket is the browser's `WebSocket`.

## Threads

The SDK is single-threaded, because a WebGL player has no threads. Call `Connect` and every other method from Unity's main thread, and `await` them: never `.Result`, `.Wait()` or `Task.Run` around them. Its callbacks (`OnSessionEnded`, `OnStoreError`, realtime listeners) run on the main thread too.

## Realtime behind a proxy

On Windows, macOS, Linux and Android players (and the editor) the realtime socket can go through an HTTP proxy. It is
explicit: the SDK never reads the system or environment proxy. Set it once, before `MagicweaveClient.Connect`:

```csharp
MagicweaveSocketOptions.ProxyUrl = "http://proxy.example.com:3128";          // no credentials
MagicweaveSocketOptions.ProxyUrl = "http://user:p%40ss@proxy.example.com:3128"; // basic auth, percent-encoded, in code only
// or put http://host:port in the settings asset ("Realtime Proxy URL") and call settings.ApplyProxy() once.
```

The port is required (`http://host:3128`; a URL with no port is refused, never guessed). The settings asset ships inside the
game, so its proxy field takes **no credentials**: `user:pass@` there is flagged in the inspector and refused by
`ApplyProxy()` and `MagicweaveOptions.FromSettings` (`invalid_configuration`). Set credentials in code at runtime, as above.
If the asset has a proxy but `ApplyProxy()` was never called by the time the first socket dials, one warning is logged and
the dial goes direct.

The socket opens TCP to the proxy, sends `CONNECT host:port`, requires `200`, then runs TLS and the WebSocket upgrade through
the tunnel. A proxy that refuses (407, 403, 502...), or an unusable URL, fails the dial like any failed handshake (the engine
retries); it never falls back to a direct connection. The proxy's address and the HTTP status are logged once (not on every
retry), its credentials never. Only `http://` proxies and basic auth are supported. HTTP calls go through `UnityWebRequest` and
are not affected. The TLS check on the realtime socket is strict (a clean chain and the right name, nothing less) and ignores
`ServicePointManager.ServerCertificateValidationCallback`, so a game's accept-all for its own HTTP does not weaken it.
In a WebGL player the browser owns the socket and its proxy; this setting does nothing there.

## Token stores

`MagicweaveOptions.TokenStore` defaults to `TokenStores.Memory()`: the session lives as long as the process. To keep players signed in between runs:

```csharp
var client = await MagicweaveClient.Connect(new MagicweaveOptions
{
    // ...
    TokenStore = TokenStores.Platform("my-game"),
    OnStoreError = e => Debug.LogWarning(e.Message),
});
```

`TokenStores.Platform(key)` is the Android Keystore store on Android (API 23+), `localStorage` on WebGL, and PlayerPrefs everywhere else.

**None of these is a vault.**

- **PlayerPrefs** is plain, unencrypted storage, with no obfuscation: the access and refresh tokens sit in it as readable text (`magicweave:<key>`). Anyone with the device can copy them.
- **Browser** (`localStorage`, `magicweave:<key>`) is readable by every script on the page. Keep the game's page free of scripts you do not trust.
- **Android Keystore** encrypts the session with an AES-GCM key that never leaves the Keystore; the ciphertext is in `SharedPreferences("magicweave")`. A backup restored on a new device, a key the Keystore has dropped or a corrupted ciphertext make it unreadable for good: the SDK deletes it, reports it to `OnStoreError`, and a guest signs in again (a new guest, unless you pass a stable `SignIn.Identifier`). A decrypt that fails is tried once more first. Pass a stable `SignIn.Identifier` if the player's identity must survive that, and call every store member from Unity's main thread.

A store that cannot read, write or decode the session never fails a call: the error goes to `OnStoreError` (or the log), the session carries on in memory, and a stored session that is corrupt counts as no session. If the store cannot *read* the saved session at launch (Keystore busy, a locked file), the SDK signs in but writes nothing to that store for the life of that client, so the saved player is still there next launch. After a protected load failure the player plays as a temporary session that is not saved: any progress made in that run may not come back, and calling `MagicweaveClient.Connect` again retries the load. A custom `ITokenStore` marks "this entry can never be read" by throwing `TokenStoreException.Corrupt(...)` (`IsCorrupt`); then the new session is saved over it. Leave it unmarked when unsure. Tokens are never written to a log or an error message.
