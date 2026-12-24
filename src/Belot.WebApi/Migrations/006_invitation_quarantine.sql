-- Per-invitation quarantine for coordinated prestart invitations.
-- Standalone invitations retain the registry's configured quarantine.
BEGIN;

ALTER TABLE public.lobby_invitations
    ADD COLUMN code_quarantine_seconds integer
    CHECK (code_quarantine_seconds BETWEEN 0 AND 315360000);

COMMIT;
