BEGIN;

CREATE TABLE public.multiplayer_prestart_bots
(
    room_id text NOT NULL,
    room_version smallint NOT NULL DEFAULT 2 CHECK (room_version = 2),
    seat text NOT NULL CHECK (seat IN ('South', 'East', 'North', 'West')),
    profile_id text NOT NULL CHECK (profile_id IN ('random', 'beginner', 'skilled', 'expert', 'master')),
    PRIMARY KEY (room_id, seat),
    FOREIGN KEY (room_id, room_version) REFERENCES public.multiplayer_rooms (room_id, room_version) ON DELETE CASCADE
);

ALTER TABLE public.multiplayer_prestart_bots ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON TABLE public.multiplayer_prestart_bots FROM PUBLIC, anon, authenticated;

COMMIT;
