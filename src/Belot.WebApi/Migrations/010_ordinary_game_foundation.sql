-- Phase 2B draft for isolated migration tests only. No application startup migration.
-- Apply after 001-009 with the migration owner. Runtime grants and rollout are separate.
BEGIN;

CREATE SCHEMA belot_game;
REVOKE ALL ON SCHEMA belot_game FROM PUBLIC, anon, authenticated;

CREATE TABLE belot_game.heads
(
    game_id text PRIMARY KEY,
    room_version smallint NOT NULL,
    engine_revision bigint NOT NULL CHECK (engine_revision >= 0),
    api_revision bigint NOT NULL CHECK (api_revision BETWEEN 0 AND engine_revision),
    last_sequence integer NOT NULL CHECK (last_sequence >= -1),
    replay_head text NOT NULL,
    evidence bytea NOT NULL CHECK (octet_length(evidence) = 32),
    FOREIGN KEY (game_id, room_version) REFERENCES public.multiplayer_rooms (room_id, room_version)
);

CREATE TABLE belot_game.seats
(
    game_id text NOT NULL REFERENCES belot_game.heads,
    seat smallint NOT NULL CHECK (seat IN (1, 2, 4, 8)),
    generation bigint NOT NULL CHECK (generation > 0),
    owner_id text CHECK (length(btrim(owner_id)) > 0),
    bot_profile text CHECK (length(btrim(bot_profile)) > 0),
    PRIMARY KEY (game_id, seat),
    UNIQUE (game_id, owner_id),
    UNIQUE (game_id, seat, generation, owner_id),
    CHECK ((owner_id IS NULL) <> (bot_profile IS NULL))
);

CREATE TABLE belot_game.deals
(
    game_id text NOT NULL REFERENCES belot_game.heads,
    deal_number integer NOT NULL CHECK (deal_number > 0),
    canonical_deal text NOT NULL,
    PRIMARY KEY (game_id, deal_number)
);

CREATE TABLE belot_game.actions
(
    game_id text NOT NULL,
    engine_revision bigint NOT NULL CHECK (engine_revision > 0),
    api_revision bigint NOT NULL CHECK (api_revision BETWEEN 0 AND engine_revision),
    deal_number integer NOT NULL,
    seat smallint NOT NULL,
    generation bigint NOT NULL,
    owner_id text NOT NULL,
    canonical_action text NOT NULL,
    prior_digest bytea NOT NULL CHECK (octet_length(prior_digest) = 32),
    accepted_at timestamptz NOT NULL DEFAULT transaction_timestamp(),
    PRIMARY KEY (game_id, engine_revision),
    FOREIGN KEY (game_id, deal_number) REFERENCES belot_game.deals,
    FOREIGN KEY (game_id, seat, generation, owner_id)
        REFERENCES belot_game.seats (game_id, seat, generation, owner_id)
);

CREATE TABLE belot_game.receipts
(
    game_id text NOT NULL,
    command_key text COLLATE "C" NOT NULL CHECK (length(command_key) BETWEEN 1 AND 128),
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
    expected_revision bigint NOT NULL CHECK (expected_revision >= 0),
    engine_revision bigint NOT NULL,
    PRIMARY KEY (game_id, command_key),
    UNIQUE (game_id, engine_revision),
    FOREIGN KEY (game_id, engine_revision) REFERENCES belot_game.actions
);

-- No credentials, receipt bodies or private projections in the outbox.
-- No dispatcher is installed. Sequence is relative to the browser revision.
CREATE TABLE belot_game.outbox
(
    game_id text NOT NULL,
    api_revision bigint NOT NULL CHECK (api_revision >= 0),
    sequence integer NOT NULL CHECK (sequence >= 0),
    engine_revision bigint NOT NULL,
    public_event text NOT NULL,
    PRIMARY KEY (game_id, api_revision, sequence),
    FOREIGN KEY (game_id, engine_revision) REFERENCES belot_game.actions
);

ALTER TABLE belot_game.heads ENABLE ROW LEVEL SECURITY;
ALTER TABLE belot_game.seats ENABLE ROW LEVEL SECURITY;
ALTER TABLE belot_game.deals ENABLE ROW LEVEL SECURITY;
ALTER TABLE belot_game.actions ENABLE ROW LEVEL SECURITY;
ALTER TABLE belot_game.receipts ENABLE ROW LEVEL SECURITY;
ALTER TABLE belot_game.outbox ENABLE ROW LEVEL SECURITY;

REVOKE ALL ON ALL TABLES IN SCHEMA belot_game FROM PUBLIC, anon, authenticated;

COMMIT;
