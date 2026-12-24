# Durable multiplayer game-state architecture

## Status and scope

This document is a technical discovery deliverable for durable SportBelot multiplayer and
Team Match state. It is based on the current `feature/a10-7-autonomous-bot-tables` branch at
`49e0845a85a890076eed11bd8cee3b403a2b55ea`.

This design does not implement production persistence, database migrations, or new gameplay
rules. In particular, no `BelotMatch` rule, card, score, bid, declaration, or Team Match boundary
policy is changed by this discovery.

## Executive recommendation

Use a **hybrid persistence model**:

1. Make PostgreSQL the commit point for every authoritative engine action.
2. Store every accepted command, including bot commands, in an append-only per-table journal.
3. Persist each canonical 32-card deal order before any action on that deal can be accepted.
4. Use replay of the canonical deals and accepted journal as the recovery oracle.
5. Add versioned engine checkpoints after a supported `BelotMatch` export/restore contract exists.
   Checkpoints accelerate recovery but never replace the authoritative journal or audit record.
6. Protect realtime delivery, idempotency and action commits with one PostgreSQL transaction plus a
   transactional outbox. Local in-memory state is a disposable cache after the transaction commits.

Snapshot-only persistence is rejected: it loses admin/audit replay, makes interrupted writes hard
to diagnose, and ties storage forever to one C# object graph. Pure replay is sufficient for
initial correctness but does not provide a bounded recovery time for long-running tournaments.
The hybrid model provides exact state, independently recoverable tables, efficient future
recovery, and a durable audit trail.

## Current implementation findings

### Authoritative engine

`Belot.Engine/GameMechanics/BelotMatch.cs` is the gameplay authority. It exposes one-decision-at-a-
time mutation through `Validate` and `Act`, a seat-scoped `GetView`, and accumulated score and deal
state. It is intentionally not thread-safe and has no supported snapshot export or constructor
that restores a live match.

The existing engine already provides the two replay prerequisites:

- `BelotMatchOptions.DealOrderProvider` can inject an exact 32-card order for each numbered deal.
- `BelotAction` has a closed representation for bid, declaration and card actions, including
  belote.

`RecordHistory` retains the complete deal, bids, tricks and scored result for completed deals.
The complete record is deliberately unavailable until the match finishes or is stopped, so it is
not a safe live checkpoint format. `PlayerViewExtensions.Decide` rebuilds a bot decision from
the seat view alone; existing production bots do not require durable callback or conversation
state between decisions.

### Ordinary multiplayer

Lobby membership, seat claims and invitation lifecycle can already be PostgreSQL-backed through
`IMultiplayerRoomRepository`, `IMultiplayerPrestartRepository`, and
`PostgresLobbyInvitationRegistry`.

Running `BelotMatch` instances, table revisions and `IdempotencyRecord` values are process-local in
`MultiplayerGameStore`. After a restart, PostgreSQL still says a room is `Started`, but
`MultiplayerGameService` correctly returns HTTP 410 because the corresponding engine is absent.
Automatic moves are executed in the action request and may stop before reaching a human decision;
the idempotency record remembers a pending automation continuation only in memory.

### Team Match

`TeamMatchCoreCoordinator` owns two independent `BelotMatch` tables. Both receive the same
numbered canonical board, but each table keeps separate hands, auction, tricks, scores and round
progress. A final shared boundary and hanging-point extension are resolved only when both tables
complete the allowed deal.

`TeamMatchLobbyService` and `TeamMatchSeatActionBoundary` hold all of the following in process
memory:

- lobby lifecycle, seat ownership, replacements, bot profile assignments and reports;
- the two engine instances and shared deal schedule;
- per-table revisions, public event journals and command IDs;
- bot players, pending/failed flags, retry times and decision leases.

`TeamMatchBotAutomationService` calculates a bot decision outside the lobby monitor and commits it
under a lease that verifies match, table, seat, profile, seat version, turn and table revision.
The lease model is a good basis for durable fencing, but the current lease itself is not durable.

`TeamMatchMaintenanceService` can reconcile lobby invitation and start workflows. It does not
reconstruct a running two-table game after process loss.

## Required invariants

The durable implementation must preserve these invariants before a multiplayer session is called
restart-safe:

1. Every accepted action gets one monotonically increasing table revision.
2. A revision identifies an exact engine state, including current turn, decision, deal, hands,
   bids, current trick, score, hanging points and round-boundary state.
3. An idempotency key is exactly-once for the authenticated actor/seat scope. The same payload
   returns the original result; a different payload with the same key returns a conflict.
4. A command is authorized from the trusted identity, a durable seat binding and a seat generation.
   A stale or replaced seat owner cannot act or read the private hand.
5. A canonical deal is committed once and never regenerated from a global random stream during
   recovery.
6. Replaying the journal against the canonical deals produces the same state digest and the same
   next decision as the committed revision.
7. The two Team Match tables can normally advance and persist independently.
8. Only the shared Team Match boundary changes the schedule, starts an extension on both tables,
   or completes the match; that transition is atomic.
9. A bot work item is fenced. A worker whose lease expired, whose seat changed, or whose expected
   revision became stale cannot commit.
10. Private hands exist only in backend-authorized storage and seat-scoped projections. Public
    events and all cross-table displays remain hand-free.

## Persistence model

### Authoritative records

The durable core should be represented by logical records equivalent to:

| Record | Purpose |
| --- | --- |
| Game session | Stable game/match ID, kind, status, engine/rule/schema versions, schedule and aggregate lifecycle revision. |
| Table state | One row for an ordinary game table or each of the two Team Match tables; durable table revision and recovery pointer. |
| Seat binding | Absolute table/seat, controller kind, immutable owner identity reference, bot profile/version and seat generation. |
| Canonical deal | Match/table-independent deal number, exact 32-card order, first bidder and board digest. A Team Match stores one canonical board shared by both tables. |
| Action journal | Immutable accepted action at a table revision, actor, action payload, actor kind, seat generation, prior/next digest and timestamp. |
| Idempotency receipt | Scoped command key, canonical request hash and authoritative response/revision or rejection identity. |
| Engine checkpoint | Versioned serialized engine state at a table revision and the corresponding canonical-deal/replay cursor. |
| Public event/outbox | Monotonically sequenced public events created in the same transaction as the action; delivery state is separate. |
| Bot work/lease | Durable eligibility, expected table revision/seat version, lease owner/fencing token and lease expiration. |
| Audit projection | Immutable system/action metadata, engine/rules/profile versions and authenticated/admin/lifecycle attribution. |

Existing lobby and invitation tables remain the admission authority. Durable gameplay records must
reference the admitted room/match without moving active-engine state into client-readable lobby
tables.

Canonical action payloads must be stored in a stable backend DTO, not by serializing a mutable
`BelotAction` object graph. A safe payload form is:

- action kind;
- bid enum value, or declaration type/card list, or card/qualifier and belote flag;
- engine seat and absolute table;
- normalized enum/schema version.

The action hash and request fingerprint must use canonical serialization so whitespace, JSON
property order, and transport representation cannot create false idempotency conflicts.

### Replay

Recovery for a table is:

1. Read the latest valid checkpoint whose schema/rule version is supported.
2. Otherwise create the engine at the table's genesis configuration.
3. Supply persisted canonical deal orders through `DealOrderProvider`; never call an ambient random
   shuffle.
4. Replay accepted actions in table revision order.
5. At each action, validate the stored actor/expected prior turn, then call `Validate` and `Act`.
6. Verify the resulting `next_state_digest`, score, round, turn and decision cursor.
7. At the journal tail, compare the computed table revision, schedule version and shared-boundary
   state with `table_state`.
8. Only then mark the aggregate recoverable and publish its stale/private snapshot as invalidated.

Before checkpoints exist, full replay begins at genesis. A checkpoint is an optimization: recovery
must still be able to replay from genesis for compatibility and forensic validation. Production
recovery should reject or quarantine a mismatch rather than silently accept the checkpoint or
continue from a plausible state.

### Checkpoints

Do not serialize private fields of `BelotMatch`, `Round`, `TrickPlay`, or bot objects.
Serialization of private implementation details would be fragile and unauditable.

Add a future engine export/restore contract with:

- explicit persistence format and engine schema version;
- current and finished deal state;
- exact remaining/played card ownership;
- auction, announcement, trick and current decision cursors;
- scores, hanging points, dealer/round progression and stop/completion state;
- canonical deal cursor and manual progression state;
- a deterministic integrity digest;
- tests that restore at every action kind and at every round boundary.

Store a checkpoint at bounded intervals, preferably at each completed deal for the first release
and optionally every N actions for long deals. The journal remains append-only. A recovery verifier
can periodically reconstruct from genesis in a background/administrative process and compare the
checkpoint digest.

## Alternative comparison

| Model | Restart behavior | Exactness | Recovery time | Audit | Compatibility cost | Decision |
| --- | --- | --- | --- | --- | --- | --- |
| Snapshot only | Fast if a crash-safe snapshot exists | High only with a complete engine restore contract | Fast | Weak | High and coupled to engine internals | Reject as sole design |
| Replay only | Exact from persisted boards and actions | High | Grows with game length | Strong | Low today; action/deal format must be versioned | Required oracle and first implementation |
| Hybrid | Exact replay with fast checkpoint start | High | Bounded by checkpoint interval | Strong | Moderate future engine work | Recommended |

## Atomic action protocol

For a human action:

1. Authenticate the caller and load the durable session, seat binding and table state.
2. Begin a transaction and lock only the required aggregate rows. For ordinary actions lock the
   table row. For a Team Match action that may resolve a shared boundary, lock the match row and
   then both table rows in fixed order to avoid deadlock.
3. Verify lifecycle, seat generation, owner identity, expected table revision and request
   idempotency scope.
4. Build a recovery candidate from cache or replay; the candidate must never mutate the currently
   committed cache directly.
5. Run the engine's `Validate`/`Act` validation on the candidate.
6. Insert the accepted action, idempotency receipt, updated table state/checkpoint, digest and
   public events/outbox in the same transaction.
7. Atomically advance the table revision. Any change to the other Team Match table's legal state
   also advances that table's schedule/boundary revision and writes a corresponding event.
8. Commit PostgreSQL.
9. Replace or evict the local cache only after commit, then allow the outbox worker to publish.

If a cancellation or process failure happens before commit, PostgreSQL leaves no action, receipt or
event. If it happens after commit but before the HTTP response, the client retries the same
idempotency key and receives the committed result. If it happens after commit but before realtime
publication, the outbox recovers and emits by durable sequence. SignalR, logging, and profile lookup
must never be required to make the engine commit.

The transaction intentionally avoids “mutate engine, then write database.” A database failure must
discard the candidate and retain the previous revision.

### Replay ordering and transaction lock protocol

Every Team Match journal entry has a match-global sequence, an absolute table, and the resulting
table revision. Replay consumes the global sequence, so the request that completes the shared
boundary has a deterministic position: its table action is applied first, the comparison and shared
transition are applied immediately after it, and no later action is replayed until that transition
is complete. Independent actions from another table remain accepted by table revision only when
they do not cross the shared boundary. A transition that extends or completes both tables is one
logical journal step; it advances both table projections atomically rather than replaying as two
unordered table-local actions.

Transactions use one uniform lock order. An ordinary action locks only its table row. A Team Match
transaction that can affect a shared boundary locks the match row first, then table 1, then table 2,
regardless of which table submitted the action. A normal Team Match action must lock and mutate only
its own table unless its resulting deal can resolve the shared boundary; this avoids making each
table depend on unrelated progress while still preventing boundary deadlocks.

Before returning any private seat projection, including the response stored for an idempotent
retry, the caller's current authenticated identity, seat binding, seat generation, lifecycle and
tenant/match scope are checked under the relevant aggregate lock. A receipt proves that the action
committed; it does not prove that its original actor still owns the seat. A revoked, replaced or
otherwise unauthorized caller receives only the normal authorization result, never a cached hand or
the original private action response.

### Ordinary multiplayer automation

An accepted human command and the immediately executed bot commands can be one action transaction
per engine step or a short bounded batch transaction. Per-step transactions are recommended:

- each bot action receives its own revision/journal row;
- a crash can resume at every durable decision point;
- idempotency receipts can associate the human response with a range of public event sequences;
- no external bot call holds a database transaction while making a decision.

The existing public response may still aggregate events from the human action and resumed bot
actions. The human request's idempotency receipt should point to the durable action range and the
latest seat-specific state, not retain that state only in memory.

## Revisions, seat ownership and idempotency

### Revision scopes

Use:

- `table_revision`: every accepted engine action on that table;
- `schedule_revision`: Team Match lifecycle/shared-boundary version;
- `seat_generation`: increments on ownership replacement, bot/human change or revocation;
- `event_sequence`: per-table public event stream, independent from action revision because one
  action may project multiple events.

Action requests should be checked against the table revision and seat generation. Team Match
requests should also carry or resolve the schedule revision so a boundary transition cannot race an
action from an old snapshot. A normal action on one Team Match table must not invalidate the other
table's unrelated engine action; only a shared legal-state transition does.

### Idempotency scopes

Recommended uniqueness is:

- human: `(match_id, table, actor_user_reference, command_id)`;
- bot: `(match_id, table, bot_work_id)` or a durable server-generated lease token;
- lifecycle/admin: a separate operation scope and idempotency key.

The receipt stores the canonical request hash, actor kind, expected revision, resulting revision,
seat generation and result status. A receipt is not evicted by local cache retention. Completed
games can retain receipts for a documented API retry window, then archive them with the audit
retention policy.

Rejected illegal or stale actions do not enter the accepted engine journal, but their idempotency
receipt/retry behavior should be defined explicitly:

- stale expected revision: conflict, return the current durable revision;
- exact retry of an already accepted action: original response;
- same key, different canonical payload: conflict, no mutation;
- legal validation failure: no engine mutation and, if desired, a short retention receipt to avoid
  ambiguity without treating it as a replayed engine action.

### Seat replacement

Seat ownership is a durable control-plane fact with an incrementing generation. The card hand
never moves with a user: a replacement receives the private view for the same absolute seat. The
old owner loses both snapshot access and action authority in the ownership/revision transaction.
Every replacement, bot assignment and revocation receives an audit record; no client-supplied
seat-owner identifier is trusted.

## Independent Team Match tables

Create two table aggregates under one Team Match aggregate:

- ordinary actions lock and persist only their table;
- a completed deal is recorded on its table immediately;
- the comparison tracker is persisted in deal-numbered form only after both table results exist;
- final boundary resolution and hanging extension use a match-level transaction and stable lock
  order;
- canonical Team Match deals are keyed by match ID plus deal number and shared by both tables.

The boundary algorithm must be restartable:

1. A table completing allowed deal `N` becomes `AwaitingSharedBoundary`.
2. Its completion is durable and automation stops for that table.
3. When both durable table results for `N` exist, one fenced transaction resolves `Waiting`,
   `Extend`, or `Complete`.
4. For `Extend`, the same newly committed canonical deal `N+1` is assigned to both tables and each
   table revision/schedule projection is advanced atomically.
5. For `Complete`, both tables become terminal atomically.

The schedule decision is based only on durable table scores and existing rule policy, never on
which request or table arrived first. A replay of the action journal must produce the same
`AllowedDeals`, paired totals and terminal result.

## Bot automation recovery

The durable bot state is derived, not a snapshot of an `IPlayer`.

On restart, rebuild the bot queue by scanning durable table heads:

1. Load the recovered exact seat view and ownership.
2. If the seat is human, wait for an authorized human action.
3. If the seat is bot, create the configured bot object and enqueue the current decision.
4. A durable work item records expected table revision, schedule revision, seat generation, bot
   profile/rules version and the decision kind.
5. The worker calculates outside the database transaction.
6. Commit checks every fencing field and validates that the exact decision is still current.
7. A stale lease is discarded and rescheduled from the durable head; an uncommitted decision has
   no gameplay effect.

Because `PlayerViewExtensions.Decide` rebuilds all bot contexts from a view and every production bot
currently decides without relying on callbacks, bot objects can be safely recreated. For
randomized profiles, a restart before commit may choose a different uncommitted action. That is
state-correct and not observable as an accepted action. If product requirements later require
bit-identical *pre-commit* decision continuity, persist a per-work-item bot randomness seed and
policy version in the out-of-transaction decision input.

Startup must be able to recover from a lease whose worker no longer exists. Leases need expiration
and fencing; they do not need a separate “undo” operation because only the database action commit
changes state. Retry caps and operator-visible failure status remain durable rather than relying on
in-memory counters.

## Private-hand security and audit

### Storage and APIs

Deal orders, checkpoints and journal payloads can reveal complete hands and are private backend
state. Apply all of these controls:

- use backend database credentials only;
- keep RLS client access revoked/denied for gameplay state, checkpoints, idempotency and audit;
- never include the full engine snapshot or all-table views in SignalR or client REST DTOs;
- continue to call `GetView` only for the authenticated seat and project public events separately;
- treat PostgreSQL backups, replicas, logs and admin exports as private-game data;
- redact bearer tokens, invitation secrets, complete hands and raw snapshots from operational logs;
- restrict snapshot/checkpoint reads to recovery and purpose-built audited administration services.

Hashing an action or board does not make the raw board safe to expose. Store hashes for integrity
and audit, not as a substitute for access control.

### Tournaments and administration

Persist these version dimensions so future tournament verification does not depend on the deployed
binary:

- engine/rules implementation version and explicit scoring format;
- persistence schema and checkpoint format version;
- bot profile and model/policy version;
- canonical board/deal digest;
- accepted action and resulting state digest;
- authenticated actor reference or server/bot actor with policy version;
- lifecycle, organizer and replacement operations.

Future tournament support can independently recompute boards and actions, verify paired totals and
publish a board commitment at the policy-approved time. Admin audit should be a separately
authorized, read-only, append-only surface. It must not use the ordinary lobby endpoint to retrieve
private hands and should record who accessed an audit export.

Define retention separately for:

- active recovery data;
- completed state and idempotency retry window;
- immutable tournament evidence;
- inactivity reports and operator audit;
- encrypted backups.

## Interrupted-write and failure matrix

| Interruption point | Durable outcome | Recovery |
| --- | --- | --- |
| Before action transaction commit | No action, idempotency receipt, revision, event or ownership change | Re-read/replay previous revision; retry safely |
| After commit, before HTTP response | Action is durable | Retry same key to receive original receipt |
| After commit, before cache swap | Database is authoritative; process cache is stale | Evict and recover from journal/checkpoint |
| After commit, before outbox delivery | Action and sequenced event are durable | Outbox resumes; clients refill from snapshot/event sequence |
| During checkpoint write in the same transaction | Action transaction rolls back, or no partial checkpoint exists | Replay previous journal |
| During checkpoint compression/offline work | Current authoritative table is unaffected | Retry or regenerate checkpoint |
| Bot decision completed, lease not committed | No engine state change | Expire/reacquire and make decision again |
| Lease commit succeeded, response lost to worker | Action is durable under unique work ID | Worker/recovery observes new revision and does not replay |
| Shared-boundary transaction interrupted | Neither partial table transition is committed | Re-evaluate durable waiting tables |

## Incremental implementation plan

### Phase 0: discovery and feasibility (this change)

- Keep current process-local runtime behavior.
- Record this design and add test-only transcript recovery feasibility.
- Confirm deterministic deal injection, action representation and independent table replay.

### Phase 1: engine persistence contract

- Define versioned canonical action, deal and state-digest DTOs.
- Add a supported engine state export/restore seam; do not expose it through public HTTP.
- Add tests that restore after every action kind, mid-current-trick, passed-out deal, scored deal,
  hanging transition, manual round boundary, stopped and completed states.
- Require a replay hash comparison and compatibility tests for old schema versions.

### Phase 2: durable ordinary multiplayer

- Add PostgreSQL gameplay migrations and a repository behind an explicit configuration gate.
- Persist canonical boards and accepted actions first; retain a replay-only path for startup.
- Atomically persist action, revision, idempotency receipt and outbox.
- Recover ordinary multiplayer on startup/on-demand and remove the 410 restart behavior only after
  restart and crash-point tests pass.
- Keep existing in-memory mode for development tests.

### Phase 3: durable Team Match control and table state

- Model one Team Match aggregate plus two independently revisioned table aggregates.
- Persist both table journals, public event sequences, shared canonical deals, comparisons and
  boundary state.
- Recover each table and reconcile independent progress; implement fixed-order boundary locking.
- Migrate seat ownership, substitutions, replacement state and durable bot failure state from
  process memory.
- Preserve existing lobby APIs and private/public response shapes.

### Phase 4: durable bot pump

- Replace process-only bot leases and flags with durable fenced work items.
- Bound workers by the existing automation settings and maximum active match limits.
- Add lease expiry, retry state, stale-owner rejection and restart takeover.
- Keep bot decision calculation outside aggregate transactions.

### Phase 5: checkpoints and operations

- Enable versioned checkpoints at completed-deal boundaries and optionally bounded action counts.
- Add recovery digest verification, quarantine/alerting and a repair workflow.
- Add backup/restore, disaster-recovery and retention exercises.
- Only then evaluate horizontal scaling, tournament rollups and privileged audit exports.

## Focused verification required for implementation

The production persistence phases should add tests for:

- restart after every decision phase and after a partial current trick;
- cards, turn, scores, hanging points, completed tricks and canonical deal equality;
- one table many deals ahead of the other;
- exact shared-boundary extension and completion;
- duplicate human retry, key reuse with a different payload and concurrent same-key requests;
- seat replacement between decision and commit;
- two API instances committing competing actions;
- process kill before/after transaction commit and before/after outbox publication;
- bot decision stale by profile, seat generation, schedule or table revision;
- bot lease expiry and takeover;
- checkpoint corruption, schema mismatch and journal/checkpoint digest mismatch;
- no private hand leakage in HTTP, SignalR, logs, public events, tournament views or admin errors;
- full rollback when the database cannot commit.

The test-only recovery feasibility added with this document verifies the existing engine can
reconstruct exact current state from a fixed canonical-board source plus accepted actions for two
independent tables, and can reconstruct completed deal audit records and paired results. It does
not claim the production services persist that information yet.

## Decisions intentionally deferred

The following are product/operations decisions rather than architecture blockers:

- active and completed-state retention periods;
- whether randomized bot decisions must be bit-identical when a decision is lost before commit;
- when a tournament board commitment may become public;
- privileged audit roles, export workflow and access review policy;
- checkpoint encryption-at-rest implementation and key rotation;
- final multi-instance active-game capacity and rate-limit partition behavior.

None changes the recommended replay oracle, transactional commit rule, private-hand boundary or
need for durable revision/seat fencing.
