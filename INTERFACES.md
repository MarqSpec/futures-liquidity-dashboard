# Interfaces

Every interface the system consumes or exposes, and the contract each side may rely on. Section IDs (`A.5`, `D.2`)
are cited from the code.

Interfaces C, D and E are built and tested in process (E against a stubbed transport; the live Messages API is
unconfirmed). Interfaces A and B are built against the documented interface
of the `MarqSpec.Client.ProjectX` client library (3.0.0) and have **not** run against the TopstepX gateway: every
mapping in A and B is an assumption until a check against a real account replaces it with evidence
([`ARCHITECTURE.md`](ARCHITECTURE.md) D-1, D-15). The open questions are at the end.

## 0. Summary

| ID | Interface | Direction | Protocol | Auth |
|---|---|---|---|---|
| A | Market data: the ProjectX market hub, or the synthetic or replay feed in its place | consumed | SignalR (WebSocket) through the client library; in process for Synthetic; a JSON Lines file for Replay | ProjectX credentials, server-side only; none for Synthetic and Replay |
| B | ProjectX contract metadata and historical bars | consumed | REST through the client library | the same credentials |
| C | Agent context and overlay | exposed | HTTPS (JSON) | API key with `read-context` / `publish-overlay` (D-16) |
| D | Browser surface: REST, the SignalR stream, layouts, plan metrics and feedback, health and metrics | exposed | HTTPS + SignalR | API key with `view-dashboard` / `configure-layout` / `request-feedback` (D-16); `/health/live` open |
| E | Claude Messages API, for position feedback (FR-74, D-61) | consumed | HTTPS (JSON) through the official Anthropic C# SDK | The Claude API key, server-side only (`Feedback__ApiKey` or `ANTHROPIC_API_KEY`) |

Every caller-facing payload is JSON with camelCase names and enums as strings. Prices on the wire are integer
**tick keys** (price ÷ the contract's tick size) unless a field says it is in price units; times are Unix
milliseconds UTC unless written as ISO-8601.

## Interface A: market data

### A.1 Base URLs

The gateway and market-hub URLs are the client library's settings `ProjectX:BaseUrl` (default
`https://api.topstepx.com`) and `ProjectX:WebSocket:MarketHubUrl` (default the TopstepX market hub); this
repository sets neither. `Feed:Provider` chooses the source: `ProjectX` (the `appsettings.json` default),
`Synthetic` (the Development and compose default) or `Replay` ([`DEPLOYMENT.md`](DEPLOYMENT.md) §3). One process
holds one feed for every configured instrument (D-11, D-26).

### A.2 Calls and events

| Call or event | Purpose | Requirement |
|---|---|---|
| `ConnectMarketHubAsync`, then per contract quote and trade subscriptions, and an order-book subscription only when `DepthDemand` wants that product | Quotes and trades for every bound contract; depth only for pinned and watched products. The user hub is never opened | FR-10, FR-11, FR-54 |
| `OrderBookUpdate`: contract, `Type`, `Price`, `Volume`, `Timestamp` | Depth rows, mapped as in A.5 | FR-11, FR-12, FR-36–FR-40 |
| `TradeUpdate`: `Type` (Buy / Sell / none), `Price`, `Volume`, `Timestamp` | Executions for bars, VWAP, profile, delta and order flow | FR-13, FR-14, FR-18, FR-23, FR-39, FR-41 |
| `ConnectionStatusChanged` | Connected or disconnected; each reconnect starts a new epoch | FR-4, FR-11 |
| `PriceUpdate`: last, best bid, best ask, timestamp | Top of book for every contract, as a `quote` event; never a trade or a depth row | FR-54 |

### A.3 Flow

```mermaid
sequenceDiagram
  participant I as IngestionService
  participant F as ProjectXMarketFeed
  participant H as Market hub
  participant E as InstrumentEngine
  I->>F: resolve contracts (Interface B)
  I->>F: history window (Interface B)
  F-->>I: warmup trades
  I->>E: history trades
  I->>F: stream
  F->>H: connect, subscribe per contract
  F-->>E: status (connected) + book reset (new epoch)
  Note over F: collect depth rows for SnapshotSettleMs (1,500 ms)
  F-->>E: snapshot of LevelsPerSide (50) per side: book known
  loop until disconnect
    H-->>F: depth rows, trades, quotes
    F-->>E: depth updates, trades, quotes
  end
  Note over F,E: disconnect: RECOVERING. Reconnect: new epoch, reset, settle, snapshot.
  Note over I: stream failure: mark disconnected, restart with backoff 1 s to 30 s
```

### A.4 Permissions requested

Market data and contract and history reads only. No order, position or account method of the client is called
anywhere, and no route or hub method can reach one (FR-6, T-1). Credentials come from configuration: set exactly
one pair, `PROJECTX_USERNAME` + `PROJECTX_API_KEY` (preferred, and it wins when both are set), or the older
`PROJECTX_API_KEY` (user name) + `PROJECTX_API_SECRET` (key). The host copies the preferred pair into the shape the
client library expects before it is built, and never logs either value. Startup fails, naming the variables, when
`Feed:Provider` is `ProjectX` and neither pair is set. One upstream session in total (D-11). A
`StoppedForSessionConflict` close stops ingestion without reconnecting (D-29), and so does a refused login (HTTP
400, 401 or 403, or a refusing `errorCode`; D-37).

### A.5 Data and error semantics

**Normalized events.** Every source (live, replay or synthetic) produces the same `MarketEvent`s. Each carries
`root`, `contractId`, `sourceTimeMs`, `receivedTimeMs`, `epoch` and a per-contract `sequence` (NFR-5), and one of
six kinds, discriminated by `kind`:

| `kind` | Fields | Meaning |
|---|---|---|
| `snapshot` | `bids`, `asks` (each `[{priceTicks, quantity}]`), `levelsPerSide` | Replaces the book; the book is known over the snapshot's range |
| `depth` | `side` (`Bid` / `Ask`), `priceTicks`, `quantity` | Absolute resting size at a price; 0 removes the level |
| `reset` | `reason` | The book is unknown until the next snapshot |
| `trade` | `priceTicks`, `quantity`, `aggressor` (`Bid` = buyer lifted the offer, `Ask` = seller hit the bid), `tradeId` | One execution; duplicates by `tradeId` are dropped and counted |
| `quote` | `bidTicks`, `askTicks` (either may be null) | Top of book for a product without depth; never makes the book known or moves a heat cell. A crossed or locked quote is ignored |
| `status` | `connected`, `provenance` (`Live` / `Replay` / `Simulated`), `depthSubscribed` (default true) | Feed health and provenance (D-14). `depthSubscribed: false` means depth is off on purpose: the book is unknown, but the status is not RECOVERING |

**Acceptance.** The engine refuses, and counts in `rejectedEvents`, an event for another root or contract, a price
off the tick grid, and an event whose `sourceTimeMs` is more than 60 s after its `receivedTimeMs`. The last are also
counted in `clockAheadRejectedEvents`, with a warning at most once a minute per root, so a slow host clock can be
told apart from bad data (FR-5).

**ProjectX mapping (unverified, D-15).**

- Prices become tick keys with the bound contract's tick size.
- Depth types `Bid`, `BestBid`, `NewBestBid` become bid `depth` events and `Ask`, `BestAsk`, `NewBestAsk` ask
  events, with `Volume` read as the absolute size. `Reset` becomes `reset` followed by a fresh settle window. Other
  types are ignored.
- A trade typed Buy is a buy aggressor and Sell a sell aggressor; untyped, the tick rule decides. Trade IDs are
  synthesized per epoch, and epochs are unique for the life of the process.
- After every (re)subscribe the feed emits a status and a reset, collects depth rows for `SnapshotSettleMs`, and
  emits one snapshot of the best `LevelsPerSide` (default 50, allowed 5–200) per side. A price outside the snapshot is
  unknown, never zero, and a side the gateway fills with fewer prices is kept at that length, never padded. The feed also
  counts the distinct bid and ask prices it receives before that trim, for `GET /api/diagnostics/depth-width` (D.1).
- Contracts (D-26): with `Engine:Instruments` `*`, the gateway's available contracts, one per root. The root is the
  month-code name (`^ROOT[FGHJKMNQUVXZ][0-9]{1,2}$`, so ES never matches MES) or the symbol id `F.US.{root}`. A
  configured id wins, then the active contract. The gateway's tick size and value win over the catalog.
- Subscriptions: trades for every contract, quotes when `Feed:ProjectX:Quotes` is on, and depth only for the
  products `DepthDemand` wants, re-matched every 250 ms.
- History requests are spaced at least `Feed:ProjectX:HistoryMinIntervalMs` (650 ms) apart.
- Callbacks enter a bounded buffer (D-32, T-6). Each contract has its own trade queue; a trade that does not fit is
  counted and the contract is DEGRADED from that trade's exchange time. Closed one-minute bars later fill the gap
  approximately (D-33); the contract stays DEGRADED until a fresh post-subscribe book or the next session. Quotes
  and depth keep only the latest value per price, up to `DepthLevelsPerContract`; past that, the rows are discarded
  and the settle window starts again.

**Replay file format.** One JSON object per line, as in the table above; blank lines are skipped; the file is
loaded whole and sorted by `sourceTimeMs`. Times are rebased so the first event plays now, gaps are divided by
`Feed:Replay:Speed`, every event is relabelled `Replay` and its `contractId` rewritten to the configured contract.
With `Feed:Replay:Loop`, each pass starts with a reset in a new epoch. A file must contain synthetic or licensed
data only (NFR-7).

**Synthetic feed.** The same events, in process, from a seeded simulator (D-12, D-25), labelled `Simulated`, for
every catalog product.

**Timeouts and heartbeats.** The client library's defaults apply: REST retries (3, backoff 1–30 s), hub
auto-reconnect (1–5 s), a 15 s keep-alive and a 30 s server timeout. Each reported reconnect starts a new epoch.

## Interface B: contract metadata and historical bars

| Call | Purpose | Requirement |
|---|---|---|
| `GetContractByIdAsync(id)` when `Feed:ProjectX:ContractIds:{root}` is set, otherwise a contract search by root | Bind each root to one contract | FR-5, FR-10 |
| `GetHistoricalBarsAsync(contract, from, to, Minute, 1, limit 20000, includePartialBar false)` | Warmup for indicators, bars and the session profile; the same call repairs a dropped-trade gap (D-33) | FR-17, FR-25 |

- **History window.** From the earlier of now − `Feed:MinHistoryHours` and the session open, never more than 24 h
  back. With `Feed:WarmRegimes` true it also reaches back at least the 7 h the regime needs (FR-56) and far enough to
  hold 1,005 open-market minutes, which seeds EMA 200 on five-minute bars (D-68), still inside 24 h. It is one request
  per product either way: 1,005 one-minute bars is well under `limit` 20,000.
- **Bars to prints.** Each one-minute bar becomes up to eight prints at four points 15 s apart, ordered by the bar's
  direction, with its volume split as evenly as whole contracts allow, so the rebuilt bar keeps its OHLC. Warmup
  therefore fills bars, indicators and the session profile approximately, never depth; CVD and the delta detectors
  count from live collection. The profile marks the warmup part as partial (FR-25).
- **Errors.** A root with no contract, a tick-size mismatch or an unreachable gateway at start is logged and
  retried with backoff (1 s doubling to 30 s), with readiness Unhealthy meanwhile. A refused login or an unknown
  configured contract id is not retried (D-37). A history failure is logged and that instrument starts with no
  warmup.

## Interface C: agent context and overlay (exposed)

| Method | Path | Grant | Purpose | Responses | Requirement |
|---|---|---|---|---|---|
| GET | `/api/context/{instrument}` | `read-context` | Read-only analytics snapshot | 200 `AgentContext`; 403; 404 | UC-5, FR-8 |
| GET | `/api/overlays/{instrument}` | `view-dashboard` | The current overlay | 200 `OverlayRequest`; 204 none; 403; 404 | FR-8 |
| POST | `/api/overlays/{instrument}` | `publish-overlay` | Publish an overlay version | 200 `{root, version, publisher, availableAt}`; 422 `{reason, message}`; 403; 404 | FR-8 |

**`AgentContext`.** The instrument (root, name, exchange, contract, expiry, tick size and value, price decimals),
`asOfMs`, `status`, last price, session high and low, `vwap`, the latest one-minute `indicators`, `profiles`,
`liquidity` (with `endedWalls`, as in D.2), the last 30 minute bars, the last 25 signals (each an
`orderFlow.signals[]` item as in D.2, so an `Iceberg` carries `hiddenEstimate`), `icebergs`, `keyLevels` and `cvd`.
It contains no account data.

**`OverlayRequest` (schema version 1).**

| Field | Type | Rule (failure `reason`) |
|---|---|---|
| `schemaVersion` | int | Must be 1 (`UnsupportedSchema`) |
| `contractId` | string | Must equal the bound contract (`WrongContract`) |
| `version` | long | Newer than the current one; the same version again is accepted unchanged; an older one is `StaleVersion` |
| `generatedAt`, `asOf` | ISO-8601 | Neither more than 5 s in the future (`NotYetValid`) |
| `expiresAt` | ISO-8601 | After now (`Expired`) |
| `sourceCoverage` | number | 0–1, default 1 (`InvalidLevel`) |
| `levels` | `[{price, label, kind}]` | At most 50 (`TooLarge`); each price on the tick grid, label 1–80 characters, `kind` at most 80, default `reference` (`InvalidLevel`) |
| `rationale` | string | Plain text, at most 2,000 characters (`TooLarge`); rendered as text, never markup (T-3) |
| `qualityFlags` | string[] | At most 10, each at most 80 characters (`TooLarge`) |

The checks run in the order `UnsupportedSchema`, `WrongContract`, `Expired`, `NotYetValid`, `InvalidLevel` (for a
JSON `null` list), `TooLarge`, `InvalidLevel`, `StaleVersion`, and the first failure is returned. An accepted
overlay becomes visible at the server's receive time and reaches viewers in the next delta. The publisher recorded
is the key's `Name`. The reference agent (D-17) uses exactly this interface.

## Interface D: the browser surface (exposed)

### D.1 HTTP endpoints

The OpenAPI document is generated at runtime: in Development the API serves it at `/openapi/v1.json`.

| Method | Path | Grant | Purpose | Responses | Requirement |
|---|---|---|---|---|---|
| GET | `/api/auth/config` | none | How the page signs in: `{ oidc: { authority, clientId, scope } }`, or `{ oidc: null }` when sign-in is off, and the page then asks for an API key. Never a grant or a secret | 200 | NFR-6, D-77 |
| GET | `/api/instruments` | any key | The instruments the caller may view, in picker order, each with its info, `status`, `summary` and tab quote (last, open, change, VWAP, nearest level and its touches, and `levels`, each shaped as `levelTouches[]` in D.2 with `held` and `broke`) | 200 | FR-10, FR-55, FR-57, FR-79, FR-83 |
| GET | `/api/snapshot/{instrument}?historyMinutes=&indicatorMinutes=` | `view-dashboard` | A full `DashboardSnapshot`; `indicatorMinutes` (1, 5 or 15) keeps one timeframe | 200; 403; 404 | FR-1, FR-4 |
| GET | `/api/layouts/me` | `view-dashboard` | `{saved, revision, layout}`; `saved` false and `revision` 0 when the store holds nothing for the caller, with the defaults | 200; 403 | FR-9 |
| PUT | `/api/layouts/me` | `configure-layout` for the layout's instrument | Save `{revision, layout}`; stored only when `revision` matches the stored counter | 200; 409 with the stored document; 503 ProblemDetails with `reason: "layout-store-unavailable"` when the layout file cannot be written, and nothing is saved; 400 `ValidationProblem`; 403 | FR-9 |
| POST | `/api/plans/metrics/{instrument}` | `view-dashboard` | The FR-73 metrics of a simulated position. The body is one FR-72 position; nothing is stored | 200 `PlanMetrics`; 400 `ValidationProblem` naming the field; 403; 404 unknown or disabled instrument | FR-73, D-60 |
| GET | `/api/plans/feedback/status` | `request-feedback` on any instrument | Whether feedback is available, and the month's spend against the cap. Never holds the key | 200 `FeedbackStatus`; 403 | FR-74, D-61 |
| POST | `/api/plans/feedback/{instrument}` | `request-feedback` **and** `view-dashboard` | Feedback on a simulated position, on request, beside its FR-73 metrics. The body is one FR-72 position; nothing is stored | 200 `PlanFeedbackReply` (feedback, or `feedback: null` with a `reason`); 400; 403; 404; 429 `FeedbackStatus` (`budget-exhausted`) or `FeedbackRefusal` (`rate-limited`, `request-in-flight`), with `Retry-After`; 503 `FeedbackStatus` (`disabled`, `no-key`) | FR-74, D-61 |
| GET | `/health/live` | none | The process is up | 200 | NFR-3 |
| GET | `/health/ready` | a caller outside Development (D-30) | Ingestion state per instrument ([`OBSERVABILITY.md`](OBSERVABILITY.md) §3) | 200 Healthy / Degraded; 503 Unhealthy; 401 | NFR-3, FR-4 |
| GET | `/metrics` | as `/health/ready` | Prometheus exposition ([`OBSERVABILITY.md`](OBSERVABILITY.md) §2) | 200; 401 | — |
| GET | `/api/diagnostics/depth-width` | as `/health/ready` | How many bid and ask prices the market hub sent per instrument, before the `LevelsPerSide` trim. No prices, contract ids or credentials | 200 `DepthWidthReport`; 401 | FR-11, FR-6 |

**Authentication (D-16, D-30).** `X-Api-Key: <key>` on every request. On `/hubs` paths only, SignalR may pass the
key as `access_token` in the query string or as `Authorization: Bearer`. No key gets the configured anonymous
grants (all five in Development, none in production, so 401). An unknown key is always 401. A grant is
`permission:scope`, with scope an instrument root or `*`. With `Auth:Oidc:Enabled` true (D-77), `Authorization: Bearer
<access token>` from the configured provider is accepted as well, on `/hubs` also as `access_token`; a valid token gets
`Auth:Oidc:Grants`. An `X-Api-Key` header always wins.

**`LayoutSettings`.** `instrument` (a root, default `MES`); `watchlist` (up to `Api:MaxWatchlist` distinct roots,
default `MES`, `MCL`, `MGC`); `sliceSeconds` (1 or 5); `chartMinutes` (1, 2, 5 or 15, default 1);
`indicatorMinutes` (1, 5 or 15, default 1); `heatMode` (`intensity` or `flow`); `historyMinutes` (5–4,320, default
240); `heatContrast` (0.1–5.0); `eventDotSize` (`small`, `medium`, `large`); `centerPrice` (boolean; Order Flow
and Detail keep the last price in the middle of the plot, D-54); `detailChart` (`footprint` or `price`, default
`footprint`: Detail's main chart, the footprint or the heatmap and candle price chart, D-55);
`indicatorPane` (`volume`, `cvd`, `rsi14`, `macd`, `atr14` or `tpo`, default `volume`: the tab the indicator dock
shows on Detail and Order Flow; a `footprint` sent by an older client is stored as `volume`);
`indicatorDockCollapsed` (boolean, default false; collapses the dock on both tabs); `sideSectionsCollapsed` (any of `ladder`, `conditions`, `liquidity`, `signals`,
`levels`, `profile`, `layers`; default none); `positions` (a map from product root to one simulated position, default empty, FR-72, D-57); `rangeZoneTimeframe` (`300`, the default, `900` or `off`: the bars whose range zones Detail and Order Flow shade, FR-75; any other value is refused with 400); `icebergMinStrengthPercent` and `icebergMinHiddenSize` (integers, 0–100 and 0–100,000, default 0 each: the Detail
Signals panel lists an iceberg only at or above that strength, in the whole percent the row shows, and with a
`hiddenEstimate` of at least that many contracts; 0 hides none; display only, so detection, the chart and the Overview
are not filtered; a value out of range is refused with 400, FR-80); `showPriceLine` (boolean, default true); `panes`
(which includes `range-zones`, the Layers toggle "Range zones", and `line-tags`, the Layers toggle "Line tags on the
price axis", each on unless set false; `overlay`, the agent Levels, is on unless set false too, FR-77) and `signals`
(the pane and signal ids the client knows). For the optional fields, a PUT that omits one keeps the stored value, and
an explicit null or an unknown value is refused with 400 (FR-9). Layouts and their revisions are kept per key name
across restarts, in one JSON file at `Layouts:StorePath` (on a volume in a container, D-18): after a restart GET
returns the last saved document with `saved: true` and its revision, and a PUT must cite that revision. `saved: false`
with `revision` 0 means the caller never saved, or the file was missing, unreadable or corrupt when the API started;
the dashboard then re-sends its local copy when it matches the schema. A PUT whose revision matches but which the file
cannot take answers 503 (`layout-store-unavailable`, no path or error text) and changes nothing; the dashboard keeps
that write pending and sends it again on the next edit or load.

**`positions`** (FR-72). A position is `side` (`long` or `short`), `entryType` (`limit` or `market`), `entryTicks` (a whole number of ticks; required for a limit), `quantity` (1 to 100), `stopTicks`, `targets` (at most three `{ priceTicks, quantity }`, quantities summing to no more than `quantity`), `contractId` and `createdMs`, plus the tracking fields the dashboard writes as it paper-tracks the position (D-59): `state` (`planned`, `working`, `filled` or `closed`), `fill` (`{ timeMs, priceTicks, riskTicks }` or null) and `exits` (`{ timeMs, priceTicks, quantity, kind }`, `kind` `stop` or `target`). For a long the stop is below the entry and the targets above; a short is the mirror image; every price is a whole number of ticks within 1,000,000,000 of zero. An invalid position in a layout PUT is a 400 that names the field by its path (for example `Positions[MES].StopTicks`); the `/api/plans/*` routes name it as `Position.StopTicks`. A position whose `contractId` is not the root's active contract is dropped on read. A PUT that omits `positions` keeps the stored ones.

**`POST /api/plans/metrics/{instrument}`** (FR-73, D-60). The grant is checked before the body. The response, `PlanMetrics`, carries `definitionsVersion` (1), `instrument`, `contractId`, `asOfMs`, `statusCode`, `lastTicks` and `atrTicks`; `legs[]` (the entry, the stop and each target, in that order), each with its distance from the last price, the resting size ahead, how often recent bars traded strictly through the price, when the price was last reached, what lies in the way, the key levels within 2 ATR and the order flow at the price; the plan's reward to risk, stop distance in ATR, stop placement and, for a market entry, slippage; the two regimes; and the coverage. A value the inputs cannot support is null beside a reason, never zero. Enumerated values are lowercase kebab-case, except `regimes`, which keeps the `summary.regimes` shape: its `trend` and `basis` keep their PascalCase names and its `thresholds` its camelCase keys, here, in `PlanFeedbackReply.metrics` and in the metrics sent to Claude.

**`POST /api/plans/feedback/{instrument}` and `GET /api/plans/feedback/status`** (FR-74, D-61). Checked in this order: the instrument (404), both grants (403), availability (503 with the status body when feedback is disabled or Claude has no key), the body (400), the month's budget (429 with the status body, and no call), then the viewer's limits (429 `{reason, retryAfterSeconds}`: `rate-limited` after six starts in a minute, `request-in-flight` while that viewer's previous request runs). `PlanFeedbackReply` is `{metrics, feedback, reason, provider, model}`: `provider` is `claude` or `mock`; `reason` is null when `feedback` is set and otherwise one of `refusal`, `truncated`, `invalid-response`, `timeout`, `upstream-rate-limited`, `upstream-error`, `connection-error` or `api-error`. `feedback` is `{summary, legs, risks, asOfMs, definitionsVersion, droppedCites}`: each leg has a `fillLikelihood` (`low`, `medium`, `high`, `unknown`), an `assessment`, a `suggestion` (`{priceTicks, why}` or null) and `cites`, the metric names it rests on; each risk has `text` and `cites`; `droppedCites` counts the claims the server removed. `FeedbackStatus` is `{available, reason, provider, model, spentUsd, budgetUsd, month, resetsAtMs}` and never holds the key.

**`GET /api/diagnostics/depth-width`.** The caller rule is the same as `/metrics`. The body is `levelsPerSide` and `ladderLevels` (the configured values; defaults 50 and 40), `maxPricesPerSide` (256) and `instruments[]`, each `{instrument, maxBidLevels, typicalBidLevels, maxAskLevels, typicalAskLevels, currentBidLevels, currentAskLevels, samples, capped}`. The counts are distinct prices the market hub sent before the trim; a zero size drops a price; a reset clears the current count and keeps the maximum; `typical` is the lower median of one sample a second over the last 256; `capped` is true once a side hit the 256-price store, and the maximum is then a lower bound.

**`summary`** (FR-55, FR-57; built from trades and quotes only, so cheap for every product): `last`, `bid`, `ask`,
session open, high and low, `sessionVolume`, `cumulativeDelta`, `delta60s`, `tradeRate`, `lastTradeMs`,
`latestSignal`, `signals15m`, `regimes` (one per regime timeframe: trend, readiness and every input, FR-56) and
`tape` (FR-83, as `liquidity.tape` in D.2). Each regime also carries `basis`, the test of the rule that decided the
trend (`Warmup`, `TrendMet`, `DirectionDisagrees`, `RangeMet` or `Between`), and `thresholds`,
`{trendAdx, trendEfficiency, rangeAdx, rangeEfficiency}`, the limits it was judged against. `basis`, `thresholds` and
`tape` are additive: a client that reads none of them still reads `trend`.

### D.2 Streaming

**Hub:** `/hubs/market`, authenticated as in D.1; maximum client message 64 KB.

| Client method | Does |
|---|---|
| `Subscribe(instrument, historyMinutes)` | Returns a `DashboardSnapshot`; needs `view-dashboard` for that instrument |
| `SetIndicatorTimeframe(instrument, indicatorMinutes)` | 1, 5 or 15; remembered for that connection and instrument |
| `Unsubscribe(instrument)` | Stops that instrument's deltas |
| `SetWatchlist(instruments[])` | Returns `{depth, refused}`: the products this connection wants depth for besides the open one, up to `Api:MaxWatchlist` |

The server calls `delta` with one `DashboardDelta`. There is no other hub method, and none can trade (FR-6). A
connection holds depth for what it subscribed to and its watchlist until it unsubscribes, replaces the list or
disconnects (FR-54).

```mermaid
sequenceDiagram
  participant B as Browser
  participant H as MarketHub
  participant P as MarketPublisher
  B->>H: SetIndicatorTimeframe("MES", 1)
  B->>H: Subscribe("MES", 240)
  H->>H: join the instrument's group, then take the snapshot
  H-->>B: DashboardSnapshot (seq = N)
  loop every Api:PublishMs (250 ms)
    P-->>B: delta (seq N+1, N+2, …)
  end
  Note over B: drop deltas with seq ≤ N, and on a gap in seq take a new snapshot
```

**Ordering.** The connection joins the group before the snapshot is taken, so no later delta is missed; the client
drops any delta whose `seq` is at or below the snapshot's. `seq` rises by one per publication per instrument, and a
gap makes the client resubscribe. There is no resume token. A browser still taking the previous delta is skipped,
and one whose send exceeds `Api:PublishTimeoutMs` is disconnected (D-32).

**`DashboardSnapshot`** carries `root`, `seq`, `serverTimeMs`, `instrument`, `status`, `heat`, `bars`,
`developingBar`, `minuteBars`, `developingMinute`, `minuteHeat`, `developingMinuteHeat`, `levelTouches`,
`indicators`, `profiles`, `vwap`, `liquidity`, `ladder`, `overlay`, `sessionHigh`, `sessionLow`,
`historyWatermarkMs`, `prints`, `rangeZones` and `orderFlow`. **`DashboardDelta`** carries the same fields except `instrument` and
`historyWatermarkMs`. In a delta, the series (`heat`, `bars`, `minuteBars`, `minuteHeat`, `prints`, indicator
points, footprints, CVD points and signals) carry only what is new, and the client appends them; a gap repair may
repeat an older minute bar or footprint, which replaces that bin (D-33). Every other field is the full current
value. `rangeZones` is the full current list when any timeframe's zones changed since the previous publication, and
null otherwise; the client keeps the zones it holds on null.

| Field | Shape |
|---|---|
| `status` | `code` (LIVE / REPLAY / SIMULATED / DEGRADED / STALE / RECOVERING), `provenance`, `connected`, `bookKnown`, `depthSubscribed`, `epoch`, `lastEventAgeMs`, covered range, `sessionId`, `exchangeOpen`, `recentCoverage`, counters (`duplicateTrades`, `rejectedEvents`, `clockAheadRejectedEvents`, `bookResets`, …), `missingSinceMs`, `cvdKnown`, `approximate` |
| `heat[]` | `{t, d, c}`: slice start, duration and time-weighted size per tick over the covered range (FR-12) |
| `bars[]`, `minuteBars[]` | `{t, d, o, h, l, c, v, bv, sv, n}`; null prices for an empty bin |
| `indicators[]` | `{id, label, kind, tf, warmup, seen, ready, points, dev}`; a hub message carries only the connection's timeframe |
| `profiles[]` | `{window, bins, total, poc, vah, val, vaFraction, partialSinceMs, missingRanges, approximateRanges, hvn, lvn}` for `session`, `1h`, `4h`, `5d` |
| `levelTouches[]` | `{name, priceTicks, isHigh, touches, lastTouchMs, isThirdTouch, sessionId, asOfMs, held, broke}`. `held` and `broke` count the touches that held and that broke (a closed minute 2 ticks or more beyond the level, on the far side from the approach) and add up to `touches`; a reader that predates them may treat both as 0 (FR-79, D-65) |
| `prints[]` | `{sourceTimeMs, priceTicks, quantity, aggressor, sequence}`; live executions only, capped at `Engine:PrintCapacity` (D-34, FR-61) |
| `vwap` | `{vwap, stdDev, volume, partial, anchor}` |
| `liquidity` | FR-36–FR-40, with `quoteTimeMs` and `quoteStale`. The flow over 10 s and 60 s (`flow10s`, `flow60s`) is `bidAdded`, `bidPulled`, `bidFilled`, `askAdded`, `askPulled`, `askFilled`, FR-38's fill-adjusted `netBid` and `netAsk`, and `netFlowBid` and `netFlowAsk`, each added − pulled (FR-76). `endedWalls` is the last 5 reported walls that ended in the last 15 minutes, newest first, each `{side, priceTicks, peakQuantity, filled, pulled, stoodMs, endedMs, outcome}`, `outcome` being `Filled`, `Pulled` or `BelowThreshold`; it is never absent from this server, and a client reads a missing list as empty (FR-78). `tape` is `{state, rate, baselineRate, thinBelowRate, baselineMinutes}`: `state` is `Active`, `Thin` or `Unknown`, and `Unknown` whenever the status is RECOVERING or STALE or the exchange is closed; `rate` is FR-39's trade rate; `baselineRate` is the median 10 s rate over the last `baselineMinutes` and `thinBelowRate` that times `Engine:Tape:ThinRatio`, both null while `Unknown`. A reader that predates it reads no state (FR-83, D-70) |
| `ladder` | `{bids, asks}`, up to `Engine:LadderLevels` (default 40) per side; a shorter book is not padded |
| `overlay` | the current overlay with its times, `expired` flag, levels and rationale, or null |
| `rangeZones[]` | One entry per `Engine:Regime:TimeframesSeconds` value, `{timeframeSeconds, zones: [{startMs, endMs, lowTicks, highTicks}]}`, oldest zone first, empty when nothing has ranged. A zone is a maximal run of consecutive closed bars that FR-56's own classifier called Ranging, from the first bar's open to the last bar's close, between the lowest and highest trade in them. A bar of another class, or with no trades, ends it; the developing bar is never in one. A zone is dropped once its `endMs` is older than the retained minute bars. The client draws the zones of the layout's `rangeZoneTimeframe` and never classifies a regime (FR-75, D-62) |
| `orderFlow` | `cvd`, `cvdPoints`, `footprints[]` and `developingFootprint` (cells per tick with bid volume, ask volume and imbalance flag), `signals[]`, `lastSignalId`, `icebergs`, `zones`, `unfinishedAuctions`, `keyLevels`, `tpo`, `footprintSeconds`. An `Iceberg` signal also carries `hiddenEstimate`, the lower bound on its hidden size that its `detail` states as "hidden ≥" (FR-52), and a signal raised while the tape was thin carries `thinTape: true`; every other signal omits the field, so a reader that predates them reads every signal as untagged (FR-80, FR-83) |

The TypeScript client validates every message against its schemas (`src/dashboard/src/api/schemas.ts`) and refuses
one that does not match.

## Interface E: Claude Messages API (consumed)

`Api/Feedback/ClaudeFeedbackModel.cs` calls `POST {Feedback:BaseUrl}/v1/messages` through the official Anthropic C# SDK, once per feedback request and never on a timer (FR-74, D-61). The SDK sends the key from `Feedback:ApiKey` (or `ANTHROPIC_API_KEY`) as `Authorization: Bearer`.

- **Request.** The model (`Feedback:Model`, default `claude-opus-5-5`); an output cap (`Feedback:MaxTokens`, 8,000, thinking included); one system text block holding the fixed prompt, marked for caching; one user message holding the plan and its `PlanMetrics` as JSON inside a data block; a JSON-schema output format and an effort level (`Feedback:Effort`, `medium`); and, when `Feedback:ServerFallback` is true (the default), the API's server-side fallback on a refusal. No sampling parameter is sent.
- **Response.** `stop_reason` is checked before the content: a normal end is grounded (FR-74), a refusal or a truncation gives no feedback, and anything else is an invalid response. The reply's token use is counted against the monthly budget.
- **Errors.** The SDK retries a 408, 409, 429 or 5xx up to `Feedback:MaxRetries` (2) inside the `Feedback:TimeoutSeconds` (60) deadline. What remains maps to a typed failure that carries none of the provider's body, and the caller still gets the metrics, never a 500. The one log line for a failed call names the exception's type and the HTTP status, never its message or body.
- **Data sent.** The position's derived metrics only: no raw depth, no trades, no viewer, no key name. An overlay level's label is the one free text in it, and it reaches the model as a quoted string inside the data block (T-11).
- **Not yet confirmed against the live API** (open question 14 below).

## Non-functional contract

- **Upstream (A, B).** Each (re)connect is a new epoch with a reset; the book is unknown until the settle-window
  snapshot. A stream failure marks every instrument disconnected and restarts with backoff from 1 s to 30 s,
  unless the login was refused (D-37).
- **Browser (D).** Deltas every `Api:PublishMs` (250 ms, clamped 50–5,000); one send in flight per connection; a
  send still running after `Api:PublishTimeoutMs` (1,000 ms) aborts the connection (D-32). The payload has no
  per-message schema version: a breaking change to D.2 ships the dashboard and the API together.
- **Model (E).** One call per request, one request in flight per viewer, six a minute, a 60 s deadline and a monthly spend cap; a failed call degrades to metrics only and never touches ingestion (FR-74, FR-8).
- **Agent (C).** Overlays are idempotent by (instrument, version); the newest valid version wins; expired overlays
  are flagged until replaced.
- **Versioning.** The overlay body is versioned (`schemaVersion` 1); the hub and REST shapes are versioned with the
  release ([`CONVENTIONS.md`](CONVENTIONS.md) §14).

## Open questions about the live feed

| # | Question | Interface |
|---|---|---|
| 1 | Depth entitlement on the account for the CME, COMEX and NYMEX products | A |
| 2 | Whether depth `Volume` is absolute or incremental, and which depth types are actually sent | A |
| 3 | Whether a baseline arrives on subscribe and after reconnect, and whether 1,500 ms is enough to settle it | A |
| 4 | How many depth levels per side are delivered. A live run (`LevelsPerSide` 50) saw MES, MCL and MNQ reach the request (MES asks 49) and MGC and SIL capped at 10 by the gateway; no maximum is documented, and the allowed range is now 5–200 | A, recorded |
| 5 | Trade identifiers for de-duplication across reconnects | A |
| 6 | Heartbeats during quiet markets (affects STALE) | A |
| 7 | Concurrent-session limits on one account | A |
| 9 | Gateway rate limits for contract search and history | B |
| 10 | Executed-volume-at-price backfill instead of bars expanded to prints (FR-25) | B |
| 12 | Whether a traded-through depth decrement arrives before or after its trade print; the pulled-liquidity detector assumes after | A |
| 13 | Overlay `version` across several publishers: the reference agent publishes epoch-millisecond versions, so another publisher using small integers is refused as stale | C |
| 14 | Whether the live Messages API accepts the request as built: the server-side fallback with Claude Opus 5.5 and structured outputs, `Authorization: Bearer` for an API key, a system prompt long enough to cache, and the schema's `anyOf` with null | E |
