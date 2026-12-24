-- Version 1 rooms continue to use multiplayer_room_seats and legacy invitation hashes.
-- Version 2 rooms use independent prestart members; no public admission or start path is enabled.
BEGIN;

ALTER TABLE public.multiplayer_rooms
    ADD COLUMN room_version smallint NOT NULL DEFAULT 1 CHECK (room_version IN (1, 2));
ALTER TABLE public.multiplayer_rooms
    ALTER COLUMN invitation_code_hash DROP NOT NULL;
ALTER TABLE public.multiplayer_rooms
    ALTER COLUMN bot_profiles DROP NOT NULL;
ALTER TABLE public.multiplayer_rooms
    ADD CONSTRAINT multiplayer_rooms_version_invitation_check
    CHECK ((room_version = 1 AND invitation_code_hash IS NOT NULL)
        OR (room_version = 2 AND invitation_code_hash IS NULL));
ALTER TABLE public.multiplayer_rooms
    ADD CONSTRAINT multiplayer_rooms_version_profiles_check
    CHECK ((room_version = 1 AND bot_profiles IS NOT NULL)
        OR (room_version = 2 AND bot_profiles IS NULL));
ALTER TABLE public.multiplayer_rooms
    ADD CONSTRAINT multiplayer_rooms_id_version_unique UNIQUE (room_id, room_version);

CREATE TABLE public.multiplayer_prestart_members
(
    room_id text NOT NULL,
    room_version smallint NOT NULL DEFAULT 2 CHECK (room_version = 2),
    user_id text NOT NULL CHECK (length(btrim(user_id)) > 0),
    seat text CHECK (seat IN ('South', 'East', 'North', 'West')),
    joined_at timestamp with time zone NOT NULL,
    is_ready boolean NOT NULL DEFAULT FALSE,
    PRIMARY KEY (room_id, user_id),
    FOREIGN KEY (room_id, room_version) REFERENCES public.multiplayer_rooms (room_id, room_version) ON DELETE CASCADE,
    CHECK (NOT is_ready OR seat IS NOT NULL)
);

CREATE UNIQUE INDEX multiplayer_prestart_members_unique_seat
    ON public.multiplayer_prestart_members (room_id, seat)
    WHERE seat IS NOT NULL;

ALTER TABLE public.multiplayer_prestart_members ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON TABLE public.multiplayer_prestart_members FROM PUBLIC, anon, authenticated;

COMMIT;
