# SportBelot C# engine and Web API

## Start with the GitHub handoff

For `valkov01/BelotGameEngine`, read the current frontend
[operating instructions](https://github.com/valkov01/belote-bridge-battle/blob/main/docs/DEVELOPMENT_OPERATING_INSTRUCTIONS.md)
and [roadmap Section 0](https://github.com/valkov01/belote-bridge-battle/blob/main/docs/PROJECT_ROADMAP.md)
on GitHub `main`. Check the latest relevant frontend issue comments, both
active PRs, branch tips, reviews and CI. A local roadmap may be stale.

Read and preserve the [backend Copilot instructions](.github/copilot-instructions.md).
Consult the [A02 architecture](MULTIPLAYER_ARCHITECTURE_A02.md),
[Web API guide](src/Belot.WebApi/README.md) and approved
[Team Matches specification](https://github.com/valkov01/belote-bridge-battle/blob/main/docs/team-matches-spec-v0.1.md).
Check historical plans against current source, tests and approved decisions.

Quote the exact NEXT ACTION. Implement only work explicitly authorized by the
Product Owner, including any bounded approved sequence. Read-only, planning and
review requests grant no implementation authority. Make routine engineering
decisions within scope. The Product Owner retains final product, scope,
expenditure and release authority.

Before implementation verify repository identity, the authorized branch and PR
base, full local and GitHub SHAs and a clean checkout. Preserve existing work.
Use only authorized fast-forward synchronization. Stop on conflicts, divergence,
unexpected commits or unverified tips. Follow the shared startup and verification
procedure in Codex Cloud and other approved environments.

## Engine and API boundaries

- Keep `Belot.Engine` and `BelotMatch` authoritative for deals, legal actions,
  turns, declarations, tricks, bots, scoring and progression. Keep the engine
  independent of ASP.NET, React, Supabase and SignalR. Do not invent rules.
- Preserve absolute South → East → North → West counterclockwise order and
  South–North versus East–West partnerships. Rotate only the viewer's display.
- Preserve Solo and its `random`, `beginner`, `skilled`, `expert` and `master`
  profiles, Classic Multiplayer and existing Team Match consumers. Coordinate
  contract changes with the frontend and test compatibility.
- Preserve two tables, eight fixed seats, identical numbered deals, independent
  progression, server-authoritative Total Points and server disclosure gates.
  A09 MP/IMP policies require separate Product Owner decisions.
- Validate identity, membership, seat ownership, legal actions, revision and
  idempotency server-side. REST owns commands and private snapshots. SignalR
  carries permitted sequenced public events only. Never log secrets, invitation
  credentials or private hands. Restrict developer inspection. Fail closed and
  preserve JWT, CORS, proxy, authorization and rate-limit protections.
- Distinguish persisted lobbies, private replay, reconstructed state and durable
  restart recovery. Preserve engine semantics and reject unsupported or
  inconsistent replay. Do not expose private recovery data. Runtime wiring,
  migrations and hosted operations require their own authorized scope.

## Verification and handoff

Build and test the affected .NET projects. Cover relevant privacy, authorization,
concurrency, retries, malformed inputs, replay, provider and integration paths.
Compare exact baseline and candidate results. Never weaken or skip tests to pass.
Record known failures and obtain explicit Product Owner acceptance before
treating any as non-blocking. Report commands, SHAs, counts, skips and gaps.
Distinguish local evidence, CI, deployment, hosted checks and human acceptance.

Follow shared independent review, budget and GitHub checkpoint gates before
advancing through an approved sequence without repeated NEXT prompts. Stop on
unresolved blockers, security issues or decisions outside authorization. Check
deployment triggers before remote writes. Never rewrite history. Governance and
application changes require PRs. Obtain explicit Product Owner approval before
merging, releasing, deploying, publishing or changing protected configuration.
