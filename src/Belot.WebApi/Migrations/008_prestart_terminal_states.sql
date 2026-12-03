-- Version-2 waiting lobbies may be cancelled or expired without affecting legacy rooms.
BEGIN;

ALTER TABLE public.multiplayer_rooms
    DROP CONSTRAINT multiplayer_rooms_status_check;

ALTER TABLE public.multiplayer_rooms
    ADD CONSTRAINT multiplayer_rooms_status_check
    CHECK (status IN ('WaitingForPlayers', 'Starting', 'Started')
        OR (room_version = 2 AND status IN ('Cancelled', 'Expired')));

COMMIT;
