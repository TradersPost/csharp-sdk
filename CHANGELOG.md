# Changelog

What changed in this SDK, newest first.

## Unreleased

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

