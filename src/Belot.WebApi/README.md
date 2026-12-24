# Belot Web API

An ASP.NET Core API for one human playing South against the repository's original bots. It uses
`Belot.Engine.GameMechanics.BelotMatch` for all game state and rules, and keeps each bot's original
decision implementation. Normal gameplay responses expose only South's hand and public game data.

## Run locally

From the repository root:

```sh
ASPNETCORE_URLS=http://0.0.0.0:10000 dotnet run --no-launch-profile \
  --project src/Belot.WebApi/Belot.WebApi.csproj
```

This listens on port 10000 on all interfaces (including Codespaces port forwarding). To use the
`http` launch profile instead, run `dotnet run --project src/Belot.WebApi/Belot.WebApi.csproj`;
it listens on `http://localhost:5266`.

## Endpoints

- `GET /api/health` — returns `{"status":"ok"}`.
- `GET /api/bots` — returns profile IDs and display names.
- `POST /api/games` — starts a match. North, East and West independently accept `random`,
  `beginner`, `skilled`, `expert` or `master`; all default to `skilled`.
- `GET /api/games/{gameId}` — current South-seat view.
- `POST /api/games/{gameId}/actions` — submits South's current bid, declarations or card.
- `GET /api/games/{gameId}/debug/hands` — developer-only live hands, disabled by default and
  omitted from the public OpenAPI document. Requires `X-Belot-Debug-Key`.
- `GET /openapi/v1.json` — public OpenAPI 3.0 specification for the endpoints and JSON contract.

The profiles match the app: Random is `RandomPlayer`, Beginner `DummyPlayer`, Skilled
`SmartPlayer`, Expert `ClaudePlayerProfiles.CreateExpert()`, and Master
`ClaudePlayerProfiles.CreateHeuristic()`.

### Version-2 multiplayer invitations

These endpoints are separate from the legacy lobby API and disabled unless
`Multiplayer:V2:Enabled` is true. Enabling them requires `Multiplayer:Maintenance:Enabled=true`
and valid `LobbyInvitations:CurrentKeyId` and `LobbyInvitations:Keys:<id>` (base64 HMAC keys of
at least 32 bytes). Keep old keys while their codes remain reserved or quarantined. Apply all
multiplayer migrations when using PostgreSQL. Never put keys in source control or logs.

All endpoints require a validated Supabase bearer token and send `Cache-Control: no-store`.
`POST /api/multiplayer/v2/lobbies` creates a four-human lobby and returns `{ lobby, pin, linkToken }`
with 201 and a member-only Location. The credentials are shown only on issuance; share them privately.
`POST /api/multiplayer/v2/lobbies/redeem` accepts exactly one of `{"pin":"123456"}` or
`{"linkToken":"..."}` and returns the lobby, including on repeated admission. It never accepts a
room or seat selection. Invalid, expired and wrong-mode credentials return the same 404; a full
lobby returns 409. `GET /api/multiplayer/v2/lobbies/{roomId}` returns 404 for nonmembers or missing
lobbies. The lobby contains status, caller's host role, human display names (nullable), `isYou`,
`isHost`, nullable absolute `seat`, `isReady`, bot seat/profile assignments, and the 24-hour
waiting admission deadline `expiresAt`, and `isGameAvailable` (the game is in this process).
It contains no account IDs or invitation credentials. Host role is independent of seat.

Authenticated members poll the v2 GET while waiting; no waiting-lobby SignalR subscription is
provided. The following POSTs under `/api/multiplayer/v2/lobbies/{roomId}` change the lobby:

- `/seat`: `{"seat":"North"}` selects an absolute seat; `{"seat":null}` vacates it.
- `/ready`: `{"isReady":true}` or `false`. A seated member must unready before changing seats.
- `/bot`: host supplies `{"seat":"East","profileId":"random"}`; null removes the bot.
- `/leave`: a guest leaves (204); the host must cancel instead.
- `/cancel`: host cancels and revokes admission.
- `/rotate`: host receives `{pin, linkToken}` only on successful invitation regeneration; old
  credentials immediately stop working.
- `/start`: host starts a complete, ready lobby with at least two humans. Returns
  `{lobby, automationPending}`; retries return the already-started lobby. If automation is pending,
  the start is committed and a member can call the existing gameplay automation resume endpoint.

Nonmembers receive 404; non-host members receive 403 on host-only controls. Invalid inputs return
400 and rule conflicts return 409. A started game's ID is the lobby ID; its existing seat-scoped
game snapshot, action and game SignalR subscription endpoints are used unchanged. Games remain
in-memory and can become unavailable after a restart.

Mandatory process-local fixed-window limits apply before parsing/looking up credentials and are
independent of the existing global limiter. Under `Multiplayer:V2`, defaults are
`RedemptionUserPerMinute=5`, `RedemptionUserPerHour=30`, `RedemptionIpPerMinute=30`,
`RedemptionIpPerHour=120`, with the same defaults for `CreationUserPerMinute`,
`CreationUserPerHour`, `CreationIpPerMinute` and `CreationIpPerHour`. PIN and link requests share
redemption budgets. All lobby controls share bounded mutation budgets
`MutationUserPerMinute=60`, `MutationUserPerHour=600`, `MutationIpPerMinute=120`, and
`MutationIpPerHour=1200`, including rotation. Each limit must be 1–10000; `MaximumPartitions` defaults to 10000 and must
be 2–100000. At capacity, new partitions fail closed with 429 and `Retry-After`; idle partitions
are removed at most once per minute after an hour of inactivity. Limits reset on
restart and are not shared across instances; use a trusted shared edge/distributed limiter for
multi-instance deployments. IP is the connection remote address, not client-supplied forwarding
headers: configure trusted proxy handling at the deployment boundary or clients behind a proxy
may share one budget. Avoid logging request bodies and response bodies at proxies and telemetry.

Team Match V2 has a separate aggregate ingress guard before authentication and
separate authenticated gameplay budgets. The ingress policy is bounded at 600
requests per IP minute, 30000 requests per IP hour and 32 concurrent requests.
After verified JWT
authentication, lobby, organizer, results and private game reads share a
60-request user minute / 3600-request user hour budget. Gameplay actions have a
120-request user minute / 7200-request user hour budget. The finite defaults
cover the frontend's 2.5-second game polling (24/minute), 8-second lobby polling
(8/minute), 12-second results polling (5/minute) and 12-second host organizer
polling (5/minute), with headroom in the 60-read user budget. The scoped ingress
IP budget supports eight users issuing those reads and a four-deal burst of
legal actions from one address. Invitation creation, redemption and guessing
retain their stricter `Multiplayer:V2` budgets, while prestart and live host
controls retain the existing mutation budget.

When a Team Match V2 policy rejects a request, gameplay state is not entered and
the response retains the normal application `Retry-After` diagnostics, CORS
exposure and `Cache-Control: no-store` behavior. Solo, Classic Multiplayer and
Classic V2 multiplayer continue to use their existing policies.

### Team Match public-event playback

Authenticated Team Match members can fetch their current private seat snapshot and replay the
public gameplay events for their table:

- `GET /api/team-matches/{matchId}/game?afterSequence={cursor}`
- `POST /api/team-matches/{matchId}/game/actions`

Each table has its own monotonically increasing integer event cursor, beginning at `-1`. A GET
without `afterSequence` remains a snapshot-only read and includes the current `lastEventSequence`
with an empty `events` array. Use `afterSequence=-1` after an initial snapshot to replay all
retained events; use the last observed `sequence` to continue. Cursors from one table must not be
used for the other table.

The action body retains `expectedTableRevision`, `commandId`, and `action`, and accepts optional
`afterSequence`. A successful POST returns the events available when that accepted action
commits. Bot decisions are processed asynchronously, so subsequent bot events may not be
included in that response and clients must continue polling the cursor/snapshot GET. If
`afterSequence` is supplied, the response returns events available after that cursor. Retries
of an accepted `commandId` remain conflicts and do not apply or publish the action again.

Both endpoints return the existing seat snapshot fields plus `lastEventSequence`,
`snapshotRequired`, and `events`. If a cursor is ahead of the journal or its history has expired,
the response sets `snapshotRequired` to `true` and returns an empty `events` array; the included
`state` is the authoritative current view for that authenticated seat. Replace the client state
and resume from `lastEventSequence`; do not attempt to animate a partial replay. A cursor less
than `-1` is invalid.

The event list contains only public bids/contracts, declarations, played cards, completed tricks,
deal results, deal starts, and match completion, ordered by `sequence`. It never contains private
hands, legal actions, account IDs, authentication tokens, or invitation secrets. The snapshot's
`state` continues to contain only the requesting member's private hand and legal actions. Example
request and abridged response:

```http
GET /api/team-matches/match-id/game?afterSequence=8
Authorization: Bearer <access-token>
```

```json
{
  "matchId": "match-id",
  "table": 2,
  "yourSeat": "South",
  "revision": 4,
  "isPaused": false,
  "automationPending": false,
  "lastEventSequence": 10,
  "snapshotRequired": false,
  "events": [
    { "sequence": 9, "type": "bid", "roundNumber": 1, "seat": "South", "bid": "Pass", "automatic": false },
    { "sequence": 10, "type": "bid", "roundNumber": 1, "seat": "East", "bid": "Pass", "automatic": true }
  ],
  "state": {
    "gameId": "match-id",
    "bots": { "East": "skilled", "North": "skilled", "West": "skilled" },
    "isFinished": false,
    "winner": null,
    "toMove": "North",
    "decision": "Bid",
    "roundNumber": 1,
    "firstToPlay": "South",
    "southNorthPoints": 0,
    "eastWestPoints": 0,
    "hangingPoints": 0,
    "contract": { "seat": "Unknown", "type": "Pass" },
    "bids": [
      { "seat": "South", "type": "Pass" },
      { "seat": "East", "type": "Pass" }
    ],
    "announces": [],
    "tricks": [],
    "currentTrick": [],
    "cardCounts": [5, 5, 5, 5],
    "hand": [
      { "suit": "Club", "type": "Ace" },
      { "suit": "Club", "type": "Seven" },
      { "suit": "Diamond", "type": "Jack" },
      { "suit": "Heart", "type": "Ten" },
      { "suit": "Spade", "type": "King" }
    ],
    "availableBids": ["Clubs", "Diamonds", "Hearts", "Spades", "NoTrumps", "AllTrumps"],
    "availableAnnounces": [],
    "playableCards": [],
    "beloteCards": [],
    "previousRounds": []
  }
}
```

For an action, include the last processed sequence when you want the response to replay from it:

```json
{
  "expectedTableRevision": 4,
  "commandId": "client-generated-retry-key",
  "afterSequence": 8,
  "action": { "bid": "Pass" }
}
```

History is bounded per table to 512 events by default. `TeamMatch:PublicEventsPerTable` may be
configured from 1 to 4096; changing retention affects only how far back clients can replay, not
the current game state.

### Autonomous Team Match tables

A Team Match can start with one authenticated organizer and seven assigned bots. If either
table has four bots, the server's single hosted automation pump advances that table without a
client action or browser bot engine. Bot work is serialized with human actions, revisions and
seat ownership; the worker calculates one decision from a seat-scoped view outside the state
locks and commits only while the captured turn, profile, seat version and revision still match.

The bounded defaults are explicit under `TeamMatch:Automation`:

| Setting | Default | Purpose |
| --- | ---: | --- |
| `MaximumActiveMatches` | 20 | Rejects additional starts while this many process-local matches are active. |
| `WakeupQueueCapacity` | 64 | Bounds/coalesces automation wake signals; periodic scanning recovers dropped signals. |
| `ActionsPerCycle` | 8 | Maximum decisions processed before the worker yields. |
| `IdleScanMilliseconds` | 250 | Lost-wakeup guard and retry interval scan. |
| `InterActionDelayMilliseconds` | 1 | Yields request-service capacity between accepted bot decisions. |
| `MaximumDecisionRetries` | 3 | Failed decisions before the table requires explicit resume. |
| `RetryDelayMilliseconds` | 250 | Initial retry delay, increased for subsequent retries. |

These are server-resource controls, not game rules. Invalid values fail startup rather than
silently changing bounds. A cancellation between bot calculation and commit discards the
uncommitted decision; an accepted action and its revision/events remain committed together.
The `/game/bots/resume` mutation remains authenticated and only reschedules pending automation.

### Lobby invitation storage and HMAC keys

The invitation registry follows the existing Multiplayer persistence selection: without
`ConnectionStrings:Multiplayer` or `Multiplayer:PostgresConnectionString`, it uses process-local
memory; when either connection string is configured, it uses the PostgreSQL registry and the same
`NpgsqlDataSource` as Multiplayer. PostgreSQL deployments must have migration
[`003_lobby_invitations.sql`](./Migrations/003_lobby_invitations.sql) applied manually to that
database, after the `anon` and `authenticated` roles exist. Apply
[`006_invitation_quarantine.sql`](./Migrations/006_invitation_quarantine.sql),
[`007_prestart_start_attempt.sql`](./Migrations/007_prestart_start_attempt.sql),
[`008_prestart_terminal_states.sql`](./Migrations/008_prestart_terminal_states.sql) and
[`009_multiplayer_completion.sql`](./Migrations/009_multiplayer_completion.sql) before deploying
this version as well. The application does not run or apply migrations automatically.
All registry writers sharing a database must run a version that honors this migration's per-row
quarantine before coordinated invitations are used; older writers do not enforce it.

Configure `LobbyInvitations:CurrentKeyId` and a matching
`LobbyInvitations:Keys:<key-id>` entry before resolving the registry. Each key value is base64
encoding of at least 32 cryptographically random bytes; keep key material only in protected
configuration or a secret manager, never in source control or logs. For example, the environment
variable names are `LobbyInvitations__CurrentKeyId` and
`LobbyInvitations__Keys__<key-id>`. Key IDs are immutable identifiers: never reuse an ID for
different key material. All instances sharing the registry must have the same current key ID and
the complete set of accepted keys. Coordinate rotation across instances: distribute the new key
under a new ID to every instance, switch the current ID in a coordinated rollout, and retain every
old key until no invitation issued under it is reserved or within its code-reuse quarantine.
Removing a still-required key makes code resolution fail closed and blocks allocation. Missing
invitation keys do not prevent the existing API from starting, but requesting the registry without
valid keys fails closed; no default cryptographic key is supplied.

Orphan cleanup is explicit through the registry and is not run automatically. Only call it after
verifying that the specified process generation's process-local targets are truly gone; it releases
only matching-mode invitations tagged with a different owner generation and never guesses that
another live process is orphaned.

### Classic Multiplayer prestart membership foundation

Migration [`004_multiplayer_prestart_members.sql`](./Migrations/004_multiplayer_prestart_members.sql)
adds version-2 prestart rooms and independent members with optional seats. Existing rooms remain
version 1 and continue using their existing membership, invitation and start behavior. Version-2
admission and seat changes are internal repository operations only: callers must validate identity
and invitation authorization before admission. No public admission, bot-management, version-2
start endpoint or invitation-redemption endpoint is provided yet. Migration
[`005_multiplayer_prestart_bots.sql`](./Migrations/005_multiplayer_prestart_bots.sql) adds explicit
bot assignment for every seat, including South. Only the host can manage bots or start; every seat
must be occupied, at least two humans must be present, and every admitted human must be seated and
ready. Version-1 automatic bot filling is unchanged. Apply migrations manually in order only to an
authorized database; the API does not run them. Game state remains in-memory and is lost on restart.
An interrupted version-2 start may leave the persisted lobby in `Starting`; do not automatically
reopen it while another process could still be starting the game.
Both providers have an internal credential-redemption primitive for authenticated server callers.
PostgreSQL takes the invitation advisory lock before the room lock and commits membership in the
same transaction; the in-memory provider takes the registry lock before the room lock and holds
both through membership publication. Both revalidate the credential after waiting for the room.
This is not a public endpoint or complete invitation lifecycle integration; callers must not use a
separately resolved credential as admission authorization.
Authenticated server callers may explicitly remove their own guest membership from a waiting
version-2 room, whether seated or ready. The host must cancel instead. Departure frees the seat
and membership capacity without adding a bot or changing the invitation; a guest may rejoin using
the same valid invitation. Callers must supply the verified caller's identity, never a target
chosen by the client. Refresh and disconnect do not remove membership. This operation is internal;
there is no public departure endpoint.
Internal coordinated creation publishes a version-2 room and its invitation together; host-only
rotation requires the room to remain waiting. Admission ends 24 hours after room creation, including
after rotation. The code remains reserved until released, with a 10-minute quarantine after release.
This per-invitation policy is independent of the standalone registry's configured lifetimes and
quarantine. PostgreSQL uses one transaction with the invitation advisory lock before the room lock;
in-memory operations hold the registry lock before the room lock. Coordinated start validates the
host, admission deadline, reservation, readiness and seats before marking the room `Starting` with
an attempt token. Engine initialization occurs outside storage locks. On success a second coordinated
transition closes admission and marks the room `Started` together; on failure only the owning attempt
may restore `WaitingForPlayers`. The code stays reserved during gameplay. An interrupted attempt is
not reopened automatically. Seat, readiness, bot and departure mutations are rejected at the
24-hour deadline even before cleanup. Internal host cancellation and expiration cleanup close
only waiting version-2 lobbies and release their invitations with the 10-minute quarantine starting
at release. Starting and started lobbies are never expired by cleanup.
When the engine finishes a version-2 match, reservation release and its idempotency marker are
coordinated under the same lock order. A failed release is logged and retried on subsequent
authenticated game requests; accepted actions and final snapshots remain available, and unresolved
games are not evicted.

Automatic maintenance is opt-in via `Multiplayer:Maintenance:Enabled` (default `false`).
`Multiplayer:Maintenance:Interval` defaults to `00:01:00` and must be between one second and one day;
`Multiplayer:Maintenance:BatchSize` defaults to 32 and must be between 1 and 1000. Each non-overlapping
cycle expires up to that many waiting lobbies and considers up to that many pending game releases,
rotating through candidates even when a release fails or a game is busy. When disabled, the worker
does not resolve invitation credentials or access storage. The worker cannot recover in-memory matches
lost across process restarts. Active-game cancellation remains unimplemented.

### Example requests

```sh
curl -s http://localhost:5266/api/bots

curl -s -X POST http://localhost:5266/api/games \
  -H 'Content-Type: application/json' \
  -d '{"north":"beginner","east":"expert","west":"master"}'
```

The create response includes an unpredictable `gameId` and the initial South view. Treat the ID
as a bearer token: anyone who knows it can inspect and play that game. The initial view is in the
auction phase, after the first five cards have been dealt:

```json
{
  "gameId": "unpredictable-game-token",
  "bots": { "North": "beginner", "East": "expert", "West": "master" },
  "isFinished": false,
  "toMove": "South",
  "decision": "Bid",
  "cardCounts": [5, 5, 5, 5],
  "hand": [
    { "suit": "Club", "type": "Ace" },
    { "suit": "Club", "type": "Seven" },
    { "suit": "Diamond", "type": "Jack" },
    { "suit": "Heart", "type": "Ten" },
    { "suit": "Spade", "type": "King" }
  ],
  "availableBids": ["Clubs", "Diamonds", "Hearts", "Spades", "NoTrumps", "AllTrumps"]
}
```

The actual hand and available bids depend on the shuffled deal. Use only a bid in
`availableBids`:

```sh
curl -s -X POST http://localhost:5266/api/games/<gameId>/actions \
  -H 'Content-Type: application/json' \
  -d '{"bid":"Clubs"}'
```

For an `Announce` decision, post `{"announces":[]}` to declare none, or supply entries copied from
`availableAnnounces`, for example `{"announces":[{"type":"SequenceOf3","card":{"suit":"Heart","type":"Jack"}}]}`.
For a `PlayCard` decision, choose from `playableCards`; announce a belote when appropriate by
setting `belote` true:

```json
{"card":{"suit":"Heart","type":"Ace"},"belote":false}
```

Each successful action response contains the updated South-visible `state` and ordered `events`
for bids, declarations, played cards, completed tricks and deals. Bots act automatically until
South must decide again or the match ends. Invalid actions return HTTP 400; unknown game IDs
return 404 and actions after match completion return 409.

## Configuration and deployment

The default allowed origin is `https://preview--belote-bridge-battle.lovable.app`. In Render, set
the environment variable `Cors__AllowedOrigins__0` to that exact origin (scheme and host, with a
port only when applicable; no path or trailing slash). This is the ASP.NET Core environment-variable
form of `Cors:AllowedOrigins:0`. Additional trusted origins can be configured as
`Cors__AllowedOrigins__1`, `Cors__AllowedOrigins__2`, and so on. Only configured origins are
allowed; wildcard origins are rejected. The CORS policy permits GET, POST, DELETE and OPTIONS,
and the Authorization, Content-Type, Accept and X-Belot-Debug-Key request headers. Credentials
are enabled for these explicitly configured origins, including SignalR negotiation requests.

The public API contract is available at `https://belotgameengine.onrender.com/openapi/v1.json`.
The default global IP-based rate limit remains 120 requests per 60 seconds; tune it with
`RateLimit__PermitLimit` and `RateLimit__WindowSeconds`. The default is active unless the
hybrid Team Match policy is explicitly enabled. When hybrid limiting is enabled, the default
IP limit remains active for Solo and ordinary multiplayer endpoints; only Team Match endpoints
use the hybrid IP and authenticated-user policies. `Games__MaximumActive` limits stored games
(default 500).

### Opt-in Team Match hybrid rate limiting

`RateLimit__Hybrid__Enabled=true` replaces the default global limiter for that process with
two layers:

- a pre-authentication IP aggregate request budget and aggregate zero-queue concurrency cap;
- validated-JWT `sub`-partitioned, zero-queue read and mutation budgets for authenticated Team
  Match endpoints, plus a per-user concurrency cap.

The per-user identity is read only from the already validated authorization principal. Multiple
tabs using the same account share its budgets. Authentication, membership, seat ownership,
revision checks and private-hand projection still run as before. Rejected requests stop before
Team Match endpoint handlers and therefore cannot mutate game state.

Application-generated 429 responses include `X-Belot-RateLimit-Source: application`,
`X-Belot-RateLimit-Policy` and `Retry-After`. These response headers are exposed to trusted CORS
origins for browser inspection. Diagnostic logs contain only the policy, route template, trace
ID and a truncated SHA-256 partition hash; bearer tokens, raw user IDs and private state are
not logged.

Hybrid-policy settings (disabled by default):

| Environment variable | Disabled-path default | Hybrid default candidate |
| --- | --- | --- |
| `RateLimit__Hybrid__Enabled` | `false` | `true` only for staging evaluation |
| `RateLimit__Hybrid__IpPermitLimit` | unused | `600` requests/window |
| `RateLimit__Hybrid__WindowSeconds` | unused | `60` |
| `RateLimit__Hybrid__TeamMatchReadPermitLimit` | unused | `90` requests/window/user |
| `RateLimit__Hybrid__TeamMatchMutationPermitLimit` | unused | `20` requests/window/user |
| `RateLimit__Hybrid__PerUserConcurrencyLimit` | unused | `4` |
| `RateLimit__Hybrid__AggregateConcurrencyLimit` | unused | `32` |

These higher-capacity values are **staging candidates only**, not approved production quotas.
Do not enable the hybrid policy or alter production Render settings without Product Owner
approval and a measured staging load test. The disabled path preserves the existing 120 requests
per minute IP policy.

The API intentionally uses only ASP.NET Core's `Connection.RemoteIpAddress`. It does not trust a
client-provided `X-Forwarded-For`. Before staging activation on Render, confirm from controlled
tests and app logs whether the effective value is the actual client address or a shared Render
proxy address. Configuring forwarded headers requires known, Render-controlled proxy addresses
and the live hop topology; do not invent or trust all proxies. If the client IP cannot be safely
recovered, the aggregate IP guard may become a shared-proxy service guard while the validated-user
limits remain independently enforced.

### Multiplayer seat display names

Member-only lobby REST responses and `LobbyEvent` seat projections include an optional nullable
`displayName`. Names are looked up using the room repository's authenticated seat owner IDs, never
client-submitted IDs. The Render API calls Lovable Cloud's server-to-server profile lookup endpoint
with at most four UUIDs per request. It receives only each matching ID and public `displayName`;
login usernames, emails, and other profile fields are never read or returned to the C# backend.
Bot and vacant seats, missing profiles, lookup failures, and missing configuration produce
`displayName: null` so the frontend can retain its role-based fallback. Names are trimmed,
whitespace is collapsed, control characters removed, and length is limited to 40 Unicode
characters. Lookup results are server-side cached by user ID for at most five minutes and failures
briefly cached; played-card events do not trigger profile requests.

Configure these variables on the **Render staging API service**:

- `Multiplayer__ProfileLookup__Url` — full HTTPS lookup URL. The current staging preview is
  `https://project--ad084d7c-ff0d-4db3-aa3d-63b4a7bc4884-dev.lovable.app/api/public/multiplayer-profile-lookup`.
- `MULTIPLAYER_PROFILE_LOOKUP_SECRET` — the same strong shared secret configured in Lovable Cloud,
  stored only in Render's protected environment settings.

Both settings are optional at startup; if either is missing or lookup fails, multiplayer continues
with null display names. Never put the shared secret in logs, response bodies, browser/frontend
configuration, source control, or documentation examples. The `-dev.lovable.app` preview endpoint
may change or become unavailable; configure a stable published Lovable endpoint before production.
The Render API does not connect directly to the Lovable Cloud profiles database and does not
require `Supabase__ServiceRoleKey`.

### Developer-only hand inspection

The debug route is unavailable unless both settings are configured. For temporary bot testing in
Render, set:

- `Debug__RevealHandsEnabled=true`
- `Debug__AccessKey` to a long, randomly generated secret stored only in Render's environment
  settings (never in source control or frontend code)

Disable the feature again by setting `Debug__RevealHandsEnabled=false` or removing the key. An
enabled endpoint rejects requests without the exact key. It returns:

```json
{
  "gameId": "game-id",
  "hands": [
    { "seat": "South", "role": "Human", "cards": [{ "suit": "Club", "type": "Ace" }] },
    { "seat": "North", "role": "Partner bot", "cards": [{ "suit": "Heart", "type": "Seven" }] },
    { "seat": "East", "role": "Opponent bot", "cards": [{ "suit": "Spade", "type": "Queen" }] },
    { "seat": "West", "role": "Opponent bot", "cards": [{ "suit": "Diamond", "type": "Ten" }] }
  ]
}
```

Each `cards` array contains all cards currently held by that seat, in the same format as normal
game responses. The example is abbreviated; real hands contain the current cards remaining. Reads
are synchronized with actions and do not change game state. Only the already configured trusted
origins receive the CORS permission for this header.

An authenticated developer request can be made from a secure terminal:

```sh
curl -s 'https://belotgameengine.onrender.com/api/games/<gameId>/debug/hands' \
  -H 'X-Belot-Debug-Key: <your-secret>'
```

Lovable should call this through a server-side function or private development proxy that stores
the Render key in its server environment, then return the result only to authorized testers.
Do not place the key in browser JavaScript, frontend environment variables, or local storage:
browser-held keys are visible to users and defeat the developer-only protection. CORS is not an
authorization boundary; the server-side key check is.

Build and run the root Dockerfile:

```sh
docker build -t belot-web-api .
docker run --rm -p 10000:10000 \
  -e 'Cors__AllowedOrigins__0=https://your-app.lovable.app' \
  belot-web-api
```

The image uses the .NET 10 SDK to publish and the .NET 10 ASP.NET runtime to serve on
`0.0.0.0:10000`, the Render web-service port. On Render, create a Docker web service from this
repository and use the root `Dockerfile`. The service stores games only in process memory;
**all active games are lost when the service restarts or a Render Free instance sleeps/restarts**.
Autonomous Team Match processing does not add persistence or a separate worker. Do not treat
the capacity defaults as Render Free capacity proof. Use a persistent/shared store and
single-writer coordination before scaling to multiple instances or requiring games to survive
restarts.
