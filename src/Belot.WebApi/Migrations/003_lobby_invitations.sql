-- C1a: shared hybrid lobby invitation registry (additive; touches no existing table).
-- One row is one invitation: a shareable link token and a six-digit manual code that
-- belong to one lobby (classic Multiplayer room or Team Match), plus its lifecycle.
-- Only verifiers are stored: a SHA-256 hash of the link token and a keyed HMAC-SHA-256
-- of the code. The plaintext credentials are never persisted. The HMAC key ids refer to
-- application configuration (LobbyInvitations:Keys); the key material is not stored here.
--
-- Prerequisite: the Supabase roles anon and authenticated exist, as for migration 001.
-- Do not apply this to a shared or production database without the owner's approval.
BEGIN;

CREATE TABLE public.lobby_invitations
(
    invitation_id uuid PRIMARY KEY,
    mode text NOT NULL CHECK (mode IN ('Multiplayer', 'TeamMatch')),
    target_id text NOT NULL CHECK (target_id ~ '^[A-Za-z0-9_-]{1,64}$'),
    owner_generation text CHECK (owner_generation ~ '^[A-Za-z0-9_-]{1,64}$'),
    link_token_verifier bytea NOT NULL CHECK (octet_length(link_token_verifier) = 32),
    code_verifier bytea NOT NULL CHECK (octet_length(code_verifier) = 32),
    code_key_id text NOT NULL CHECK (code_key_id ~ '^[a-z0-9][a-z0-9_-]{0,31}$'),
    created_at timestamp with time zone NOT NULL,
    admission_expires_at timestamp with time zone,
    reservation_expires_at timestamp with time zone,
    admission_closed_at timestamp with time zone,
    released_at timestamp with time zone,
    release_reason text CHECK (release_reason IN ('Revoked', 'Rotated', 'Completed', 'Cancelled', 'Expired', 'Orphaned')),
    CONSTRAINT lobby_invitations_release_consistent
        CHECK ((released_at IS NULL) = (release_reason IS NULL)),
    CONSTRAINT lobby_invitations_reservation_covers_admission
        CHECK
        (
            admission_expires_at IS NULL
            OR reservation_expires_at IS NULL
            OR reservation_expires_at >= admission_expires_at
        )
);

COMMENT ON TABLE public.lobby_invitations IS
    'Hybrid lobby invitations. Stores credential verifiers only; a row is reserved while released_at IS NULL.';
COMMENT ON COLUMN public.lobby_invitations.code_key_id IS
    'Id of the application HMAC key that produced code_verifier. Not secret.';
COMMENT ON COLUMN public.lobby_invitations.owner_generation IS
    'Opaque tag of the process that owns a process-local target (Team Matches); used only to release orphans.';
COMMENT ON COLUMN public.lobby_invitations.admission_closed_at IS
    'Ordinary admission closed (the match started); the code stays reserved until released_at.';
COMMENT ON COLUMN public.lobby_invitations.reservation_expires_at IS
    'When the code reservation lapses by policy; NULL means it lasts until the invitation is released.';

-- A link token verifier belongs to exactly one invitation forever, so an old link
-- can never resolve to another lobby after its numeric code is reused.
CREATE UNIQUE INDEX lobby_invitations_unique_link_token
    ON public.lobby_invitations (link_token_verifier);

-- Defense in depth: the allocator (serialized by an advisory lock) guarantees that an
-- active code is unique across every accepted key id; this index enforces it per key id.
CREATE UNIQUE INDEX lobby_invitations_unique_active_code
    ON public.lobby_invitations (code_verifier, code_key_id)
    WHERE released_at IS NULL;

CREATE UNIQUE INDEX lobby_invitations_unique_active_target
    ON public.lobby_invitations (mode, target_id)
    WHERE released_at IS NULL;

CREATE INDEX lobby_invitations_code_verifier
    ON public.lobby_invitations (code_verifier);

CREATE INDEX lobby_invitations_active_reservation_expiry
    ON public.lobby_invitations (reservation_expires_at)
    WHERE released_at IS NULL AND reservation_expires_at IS NOT NULL;

CREATE INDEX lobby_invitations_released_at
    ON public.lobby_invitations (released_at)
    WHERE released_at IS NOT NULL;

ALTER TABLE public.lobby_invitations ENABLE ROW LEVEL SECURITY;

REVOKE ALL ON TABLE public.lobby_invitations FROM PUBLIC, anon, authenticated;

COMMIT;
