# Rules for a coding agent using the Magicweave Unity SDK

Read `README.md` (in this folder, the package root) first. These rules are the short list.

## Use the real names

- The package is `xyz.magicweave.sdk`, for Unity 2022.3 and later. The namespace is `Magicweave`. The client is a `MagicweaveClient`.
- Open a session with `await MagicweaveClient.Connect(options)`. It returns the client, or throws a `MagicweaveException`.
- Do not invent a name. Look it up in `Runtime/Core/Client/MagicweaveClient*.cs`, `Runtime/Core/Client/RoomHandle.cs`, `Runtime/Core/Realtime/` or `Runtime/Unity/Stores/TokenStores.cs` in this package. If it is not a public member there, it does not exist.
- The models are in `Runtime/Core/Models/Models.g.cs` and `Runtime/Core/Client/CallTypes.cs`. Two names differ from older notes: the wallet rows are `CurrencyBalance` (field `Balance`) and a board is a `LeaderboardStanding`.
- Method names are the TypeScript names in PascalCase: `StartSession`, `WalletHistory`, `OpenBox`, `UseCharge`.

## Never `@magicweave/sdk` here

`@magicweave/sdk` is the web (TypeScript) SDK. Do not import it, install it, or copy its code into a Unity project. Do not call Magicweave yourself with `UnityWebRequest`, `HttpClient`, `ClientWebSocket` or a browser `fetch`. The package does that, and it is the only code that handles the session, the retries and the web build.

## Errors are exceptions

- Every failed call throws one type, `MagicweaveException`. Wrap the calls and `catch (MagicweaveException e)`.
- Branch on `e.Code` or `e.Is(ErrorCodes.InsufficientBalance)` and on `IsRetryable`, `IsAuthFailure`, `IsPermissionFailure`, `IsSessionEnded`. Never branch on `e.Message`.
- The SDK already retries what is safe to retry. A retryable error you see has used the retries up.
- Never swallow an exception silently. Show the player something, or log `e.Code` and `e.Hint`.
- Never log or print a secret. The exception text does not hold one.

## Never provision at runtime

Currencies, stats, items, leaderboards, shops, wheels, boxes, streaks, entry costs and rules are defined beforehand, in the Magicweave console or with the Magicweave MCP tools. The game only reads and reports. Do not write code that creates or edits a definition. If something is missing, say so and ask the user to define it.

Do not put rules, prices, limits or rewards in game code. Report what happened (`Report`) and read what comes back.

## Ids the game saves before a write

A write that pays out or changes something takes an id the game chooses:

| Call | Id |
|---|---|
| `Report` | `ClaimedEventRequest.EventId` (1 to 255 characters) |
| `StartSession` | `sessionKey` |
| `Charge` | `EntryChargeRequest.EntryId` |
| `Consume` | `consumeId` |
| `UseCharge` | `useId` |
| `Spin` | `spinId` |
| `OpenBox` | `drawId` |
| `Buy` | `purchaseId` |

- Make the id yourself (`Guid.NewGuid().ToString("N")`). The SDK never makes one and never changes yours.
- **Save the id (PlayerPrefs, a file, the player's save) before the call.** After a crash, call again with the same id. A repeated answer is a success. Charges, item movements, spins and draws carry `Replayed`. `Report` and `StartSession` do not (the `Effects` of `Report` can have their own `Replayed`, but a missing one does not prove a first delivery): a replayed `Report` is the same `EventId` answered again, so never use it to dedupe or count.
- A new action gets a new id. A retry of the same action gets the same id.
- `WriteSave`, `PutDocument`, `PatchDocument` and `room.Set` take an expected version: `SaveVersion.Empty` (0) creates, the version you read updates, `SaveVersion.Replace` (-1) replaces. That is a version check, not an id.
- Never retry `CreateDocument` by hand after a retryable error: the server picks the id, so a second call can create a second document. The same goes for `AdIntent`. Sign-in is also sent once.
- A game never sends a player id. `Report` has no such field.

## Keys

- The **client key** (client id and secret) goes in the game, in the `MagicweaveSettings` asset or in code.
- A **server key never goes in a game**: not in code, the settings asset, a scene, a prefab or a build setting. If `Report` throws `server_credential_in_game_build`, the build holds a server key: stop, and tell the user to issue a client key and rotate the server key.
- The PostHog key is the public project key (`phc_...`). A personal API key (`phx_...`) never goes in a game.
- Never print, log or commit a secret.

## Threads

- The SDK is single-threaded, because a WebGL player has no threads. Call `Connect` and every other method from Unity's main thread.
- Always `await`. Never `.Result`, `.Wait()`, `.GetAwaiter().GetResult()`, `Task.Run`, `Thread` or `ConfigureAwait(false)` around an SDK call: they hang or break in WebGL.
- SDK callbacks (`OnSessionEnded`, `OnStoreError`, realtime listeners) run on the main thread. Keep them short.
- Make one client and keep it. Do not call `Connect` on every scene load.

## Other things to get right

- The token store defaults to memory. For players who stay signed in, set `TokenStore = TokenStores.Platform("<game>")`. It is not a vault: PlayerPrefs and the browser store keep the tokens as readable text. Do not describe it as secure.
- A guest signs in with a stable per-install `SignIn.Identifier` that the game makes and saves. A different identifier is a different player.
- A stored session wins over `SignIn`. To sign in as someone else, call `client.SignOut()` first.
- A WebGL game works only from a web address listed on the environment (Connect & SDKs > Web addresses, or the MCP tool `set_allowed_origins`). If every call fails in the browser and works in the editor, check that first.
- Realtime is read-only: `client.Room("name").Watch()` or `.Join()` returns a `RealtimeConnection`; listen with `OnEvent`, `OnPresence`, `OnStatus` and keep the returned `IDisposable`. Writes go over HTTP (`room.Set`). A status of `Live` with `Resumed == false` means the stream restarted and events may be missed: re-read your state.
- Call `await client.Analytics.Flush()` before you quit if the last events matter.
- A player who is on a realtime proxy sets it in code (`MagicweaveSocketOptions.ProxyUrl`), never with credentials in the settings asset.
- The installed package is read-only, and `Runtime/Core/Models/*.g.cs` is generated. Do not edit the package: write your own scripts that call it.
- Write the brand as "Magicweave", only the M in capitals.
