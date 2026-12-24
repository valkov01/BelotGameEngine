-- A durable idempotency marker for coordinated version-2 reservation release.
BEGIN;

ALTER TABLE public.multiplayer_rooms
    ADD COLUMN completion_released_at timestamptz;

ALTER TABLE public.multiplayer_rooms
    ADD CONSTRAINT multiplayer_completion_state
    CHECK (completion_released_at IS NULL OR (room_version = 2 AND status = 'Started'));

COMMIT;
