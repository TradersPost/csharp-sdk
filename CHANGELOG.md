# Changelog

What changed in this SDK, newest first.

## Unreleased

### 2026-12-24 (API description 0cbb87a8ad0e)

**Breaking changes**

- An async response callback is awaited or refused, never ignored: TypeScript and Python's `AsyncClient` now await it, and its failure fails the call. Python's `Client` refuses a coroutine function, and C# refuses an `async void` lambda for `OnResponse`, `ConfigureWebSocket` and `AddTradersPost` with an `ArgumentException`.
- A base URL with credentials, a query or a fragment is refused: The client, and the OAuth helpers for a query or a fragment, raise a configuration error instead of using such an address. Use an `http` or `https` address with a host; the token is the only credential sent.
- Closing the client ends the streams it opened: Keep the client open for as long as you read a stream from it.
- A 409 with no readable code leaves a write of unknown outcome: Such an answer may mean that the first call with this key is still running or was applied. Read the state, or repeat the call with the same idempotency key, never a new one.
- A write the API calls unknown or kept is unknown on any status, 429 too: A write whose answer says `outcome_unknown: true` or carries `Idempotency-Key-Kept: true` is now of unknown outcome and not retryable on any status, a 429 included. Read the state, or repeat the call with the same idempotency key.
- The SDK no longer follows a redirect: An order, its idempotency key, the token and a stream ticket are never sent to another address: a 3xx is an error, on a REST call or a stream handshake. Turn redirects off in an HTTP client you pass yourself.
- A write your own HTTP client fails without an answer is of unknown outcome: Your HTTP client may have sent the request more than once, so the SDK no longer takes its error as proof that nothing was sent, and does not advise a retry. Read the state, or repeat the call with the same idempotency key, never a new one.
- A webhook rotation answered without the new URL raises secret_not_replayed: A repeated idempotency key leaves the new URL out of the answer, which could come back as a blank address or a decoding error. Read the URL with the get-webhook call and do not rotate again; in Swift, a `switch` over every `TradersPostError.Kind` needs `.secretNotReplayed`.
- A response callback that throws after a write raises an SDK error: The error keeps the idempotency key and says whether the write may have been applied; Ruby raises `CallbackError`. What the callback threw is the cause, except where the answer holds a secret, so catch the SDK's error rather than your own exception.
- Serialized sign-in values no longer hold the secrets: JSON of a token set, registered app or authorization request (Go: exchange and refresh params, also when printed) leaves out tokens, client secret and code verifier, and PHP hides them from `get_object_vars` too. Store these values yourself by reading each property.
- A token or header outside printable ASCII is refused before anything is sent: A token or user agent suffix with such a character is refused when the client is built, and an idempotency key or per-call header when the call is made, so a header is never dropped or cut and no error quotes the token.

**Fixed**

- A stream account id in upper case is accepted: The server compares ids exactly and answered `not_found`. The SDK now sends them in lower case.
- A stream waits as long as the server asks before it reconnects: The back-off no longer restarts at once when a server accepts and drops connections, and a `Retry-After` on a refused handshake or a short `goodbye` wait no longer shortens it.
- Closing a stream no longer hangs on a slow server or token provider: Closing drops the socket or cancels the session request that is under way instead of waiting for it.
- A connection that never opens is not an unknown outcome: A write that timed out before its connection was open is reported as not sent, with the client the SDK builds. In Swift this is so on Apple platforms only.
- C#: a new field in a write answer no longer makes the outcome unknown: An answer of a write or a dry run with a field this version does not know is read, where a done write was reported as of unknown outcome.
- An id that is empty, "." or ".." is refused before anything is sent: Such an id would have made the call reach another route. The call now raises the invalid-argument error and sends nothing.
- Drop-oldest drops only quotes, never orders or positions: With no quote waiting the stream stops reading until there is room.
- Errors no longer carry an answer that holds a secret: An error about a success answer with a webhook URL, stream tickets or OAuth tokens has no body, and no message quotes the text of a successful answer. A refused gateway, proxy or redirect address is not repeated where it may hold a password.
- A session end that is past or unreadable schedules no renewal: The stream connects and reads, where it could ask for one new session after another or fail to connect.
- An idle close reconnects while something is subscribed: A stream closed with 4410 ended even though it still had a subscription, so its updates stopped. It now reconnects, and ends only when nothing is subscribed.
- Joining a connected stream no longer takes the whole stream down: A later subscribe to an endpoint the session has no address for ends only that subscription while another is live. A token provider that fails for a joining endpoint is asked again.
- A null you set to clear a setting is sent: An explicit null was dropped in some cases, such as a nullable enum in C# or a change read from JSON in Go and Java.
- An error answer of an unexpected shape raises the SDK's own error: Valid JSON with a field of the wrong type, as a proxy might send, or JSON nested very deeply could raise a raw language error without the idempotency key. It is now an ordinary SDK error that says whether the outcome is unknown.
- A private CA file is read in full, or refused: Rust streams trust every certificate of the file, not only the first, and C# trusts a server that sends intermediate certificates. PHP refuses a `caFile` that holds no certificate when the client is built.
- Field errors of a refusal are no longer lost: The field errors of a problem are kept where the SDK could not read all of it, and C# keeps the errors of a refused signal payload on `Problem.Errors`.
- A quotes subscription without symbols is refused at once: The server refuses it, with or without `sources`. The SDK now says so when the subscription is made or added.
- A stream stops asking for an account whose access was removed: After `access.changed`, or a `hello` that no longer lists an account, the account is taken out of the subscriptions that are sent again. Subscribe it again if it comes back.
- Many subscriptions are no longer refused for arriving too fast: A stream sends 15 commands at once, then one every 125 ms, the pace the server accepts. A hundred subscriptions take about 11 seconds to start, and again after a reconnect.
- A stream survives a session answer or message it cannot read: A session call answered 408, cut off or unreadable is asked again or fails with the SDK's own error. A session answer, and in Ruby, TypeScript, C# and Java a message, over 1 MiB is no longer read into memory.
- A subscription the server ends is not sent again: It was subscribed again after the next reconnect.
- A refused symbol change is not asked for again: A change of symbols the server refuses is undone, so a reconnect subscribes to the symbols that were in force before it.
- New tokens are kept when the connection breaks after the answer: A token answer that arrived whole is used, so a rotated refresh token is not lost and you do not have to sign in again.
- The call's timeout covers the token provider: A token provider that hangs no longer holds a call for ever: the call fails with a timeout and nothing is sent.
- An error answer that cannot be unpacked keeps its status: A compressed error body that cannot be unpacked no longer hides the status of the answer behind a connection or decoding failure. After a 5xx of that kind a write is of unknown outcome and not retryable, also with `Retry-After`.
- Printing a model no longer shows a webhook URL or a stream ticket: Debug and string output masks both. The properties, and in most languages their JSON, still hold the values, so do not log those.

### 2026-12-22 (API description 0cbb87a8ad0e)

**Breaking changes**

- C#: a stream whose only subscription is refused now ends with an error: When the server refuses a subscribe and no other subscription is accepted or waiting, `ReadAllAsync` throws `TradersPostStreamException` with `Reason` `SubscriptionRefused`. `StreamErrorMessage.Subscription` names a refused one.
- C#: a replaced stream now throws TradersPostStreamException: A stream closed with 4409 (replaced by a newer connection) used to end quietly. `ReadAllAsync` now throws `TradersPostStreamException` with `StreamEndReason.Replaced`, and both endpoints end; `ReconnectWhenReplaced` still reconnects.

**New**

- A cancelled write says which idempotency key it was sent with: Cancelling a write that may have been sent throws TradersPostCanceledException, an OperationCanceledException with IdempotencyKey and OutcomeUnknown. A write cancelled before it is sent throws the plain one.
- C#: a token provider for access tokens that change while the client lives: `TradersPostClientOptions.TokenProvider` takes the place of `Token`: the client calls it before every request and every streaming session. A provider that fails or returns nothing throws `TradersPostConfigurationException` before anything is sent. A stream that never connected ends with the error; a connected one asks again.
- Sign in with OAuth: the helpers for every step: Every SDK now has the OAuth authorization code flow with PKCE that the API supports: build the authorization request, read the redirect (state and issuer checked), trade the code for tokens, renew them, read the server's settings and register an app. Public apps and apps with a secret both work, scopes are typed, a refusal is an `OAuthError` with its code, status and wait, and every address must be `https`. The helpers need no token or client, and the SDK does not store or renew tokens for you.
- Positions have a current price; option positions and orders name their contract: A position now has `current_price`, null when the broker gives none. An option position has `underlying_symbol`, `strike_price`, `option_type` and `expiration_date`, and an option order and its legs add `underlying_symbol` and `strike_price`. All are null for anything that is not an option, and streamed orders and positions carry them too.

**Fixed**

- C#: why a stream could not connect, and indented JSON of the models: `ClosedMessage.Error` holds what failed when a session or socket could not be opened. `System.Text.Json` with `WriteIndented` now indents the SDK's models.
- C#: a write the API calls unknown is an unknown outcome on any status: `OutcomeUnknown` is true when the answer to a write says `outcome_unknown: true`, on any status, and `Retryable` is then false. A preview (dry run) is never of unknown outcome.
- A stream change made before the subscribe is answered is not lost: UnsubscribeAsync and ModifyAsync called before the gateway answered the subscribe are now sent when the answer arrives.
- A stream message whose data cannot be read no longer ends the stream: A quote, order, position or snapshot whose data had a shape the SDK could not read ended the whole stream with a serializer error. It now arrives as an `UnknownMessage` that says what was wrong, and the stream goes on.
- A subscription made while the stream connects is sent once: `SubscribeAsync` called after the socket opened and before the server's `hello` sent the subscription twice, so its messages could arrive twice. It is now sent once, after `hello`.
- C#: a cancel or a close is never sent twice by the HTTP library: .NET sends a request with no body again when a reused connection closes before the answer, so one call could send a cancel or a close twice. One call is now one request. A token with a line break around it is trimmed, and one that cannot be a header value is refused without showing it.
- A 409 idempotency_in_progress on a write is an unknown outcome: That answer does not say whether the first call was applied, so the error now reports outcome unknown and carries the key. Do not place the order again under a new key: with Retry-After, wait and repeat with the same key, otherwise read the state first.
- A null member of an order is left out of the request: A member set to null (`stopPrice: null`, `stop_price=None`, `SetStopPriceNull()`) was sent as null, so repeating an order with its idempotency key could be refused as a different request. Null members of order and position requests are no longer sent.
- A huge or negative Retry-After is read safely: A `Retry-After` is read as at most ten years, so a hostile number can no longer overflow a duration or fail the call, and a negative value is no advice at all. The error still carries the wait for you to read.
- A slow reader no longer makes a live stream reconnect: Time spent waiting for your code to take a message no longer counts towards the silence timeout, so a reader that is behind for more than a minute keeps its connection.
- A stream waits at most an hour because a server asked: A stream that is refused with a `Retry-After` waits the time the server asked for, but never more than one hour, so a wrong or hostile value cannot park the stream for years. The other SDKs already did this.
- The token provider examples never send a spent refresh token again: They forget the refresh token before they send it and keep the new tokens in memory before they store them, so a failed refresh or store never revokes the sign-in.
- An unreadable answer to a write leaves its outcome unknown: A success answer to a write that cannot be read (an HTML page, cut off JSON) now says the outcome is unknown and keeps the idempotency key: read the state, or repeat the call with that key.

### 2026-12-21 (API description e01f41e68979)

**Breaking changes**

- A stream waits at least a second before every reconnect: StreamOptions.BaseBackoff under one second is refused with a TradersPostConfigurationException, so no reconnect ever waits less than a second.
- A preview takes no idempotency key: A preview is sent without an Idempotency-Key header, and a key given in its per-call options is refused with a TradersPostInvalidArgumentException before anything is sent. A preview method never had an idempotencyKey parameter.
- Five headers are the SDK's; Content-Length and Host are no longer refused: Per-call headers named Authorization, Content-Type, Accept, User-Agent or Idempotency-Key (any case) are refused with a TradersPostInvalidArgumentException. Content-Length and Host are passed to HttpClient like any other header; use TradersPostClientOptions.UserAgentSuffix to add to the User-Agent.
- Configuration and argument mistakes are TradersPostException errors: A client or stream that cannot be made as configured throws TradersPostConfigurationException, and an argument or per-call option the SDK refuses (an id that is not a UUID, a missing required argument, a header the SDK owns, an idempotency key on a read) throws TradersPostInvalidArgumentException. Both derive from TradersPostException instead of ArgumentException, so one catch handles every SDK error, and a TradersPostStreamException is one too.

**New**

- Five runnable examples: The repository has the quickstart, dry-run-order, another-environment, stream-orders and stream-quotes examples, each built by CI, and the Quick start handles TradersPostApiException and TradersPostException.
- A gateway URL with a path keeps the path as a prefix: StreamOptions.GatewayUri and TradersPostClientOptions.GatewayUrl may carry a path, such as https://proxy.example/tp: it goes in front of the stream path, as the path of BaseUrl does for the REST calls, and a trailing slash adds no second one. A gateway address with a query, fragment or credentials is a TradersPostConfigurationException.
- Install the SDK from its package registry: The README and the documentation now install the SDK from its registry (`pip install traderspost`, `npm install @traderspost/sdk`, `composer require traderspost/sdk`, `gem install traderspost`, `cargo add traderspost`, a Maven dependency on `io.traderspost:traderspost-sdk`, `dotnet add package TradersPost`, and `go get` for Go), instead of from a checkout of the repository.

**Fixed**

- The stream socket reuses its receive buffer: A message that arrives in one frame is read straight from a buffer the socket keeps for its life, instead of a new 16 KB buffer and a stream for every message, which cuts the allocation of each quote from about 19 KB to under 2 KB.
- The description says a preview takes no Idempotency-Key: The description of the `dry_run` parameter and of the `Idempotency-Key` header now say that a preview changes nothing and reserves no key, so there is no key to send with it. The behaviour of the API and the SDK methods is unchanged.

### 2026-12-21 (API description 9b82f676c0e3)

**Breaking changes**

- A required decimal property refuses null: Setting a required decimal property of a request to null now throws an ArgumentNullException instead of storing null. Optional decimal properties still accept null.

**New**

- TradersPost Paper accounts stream quotes: A TradersPost Paper account now streams quotes like any other account: it is listed in the session's accounts with the quotes channel, and its quotes arrive tagged with its id. With the market scope a session opens even when no account carries orders or positions, with only the market endpoint. Orders and positions still need a broker account that streams.

**Fixed**

- A missing trading endpoint is explained: Asking for orders or positions when the session has no trading endpoint now says why: the token lacks the trading scope or no account carries orders and positions. It used to blame only the scope.
- The READMEs match the code: The README of each SDK is corrected where it described something the code no longer does: supported versions, error classes, streaming helpers and links to the documentation.

