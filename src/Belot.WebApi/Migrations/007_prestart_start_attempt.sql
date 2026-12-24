-- Identifies the process-owned attempt while a version-2 room is Starting.
BEGIN;

ALTER TABLE public.multiplayer_rooms
    ADD COLUMN prestart_attempt_id uuid;

ALTER TABLE public.multiplayer_rooms
    ADD CONSTRAINT multiplayer_prestart_attempt_state
    CHECK (prestart_attempt_id IS NULL OR (room_version = 2 AND status = 'Starting'));

COMMIT;
