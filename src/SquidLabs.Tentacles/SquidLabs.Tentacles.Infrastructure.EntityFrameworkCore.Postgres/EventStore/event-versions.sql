-- Versions of event readers, version 1. Needs event-failures.sql. Applications copy this into their migrations, so never
-- change it after a release: add a new script instead.
-- It replaces event_register, event_next, event_done, event_failed, event_interrupted and event_status, so a login that
-- isn't the owner needs its permissions on them again, and also on event_copy_seen and event_copy_gone. The README has
-- the whole list.

-- The event types that each version of a reader handles.
create table {schema}.event_reader_version (
    reader  text not null references {schema}.event_reader (name) on delete cascade,
    version integer not null check (version > 0),
    types   text[] not null,
    primary key (reader, version)
);

-- The version that runs now. Copies with another version get no events. 0: from before there were versions.
-- "types" now has the types of the running version and those of the newest one, so after a rollback an event that only
-- the newest version handles isn't passed. In event_parked, a next_attempt of infinity means that the record waits for
-- another version of the reader.
alter table {schema}.event_reader add column version integer not null default 0;

-- Which copies of the application run which versions, and when they last said so.
create table {schema}.event_copy (
    copy    uuid not null,
    reader  text not null,
    version integer not null,
    seen_at timestamptz not null,
    primary key (copy, reader)
);

-- Internal. Makes a version the running one. Records that waited for another version are looked at again.
create function {schema}.event_run_version(reader text, reader_version integer) returns void
    language plpgsql set search_path = pg_catalog, pg_temp as
$event_store$
begin
    update {schema}.event_reader r
    set version = reader_version, trying = null, tries = 0, next_try = null,
        types = (select array_agg(distinct t order by t)
                 from {schema}.event_reader_version v cross join unnest(v.types) t
                 where v.reader = event_run_version.reader
                   and (v.version = reader_version
                        or v.version = (select max(n.version) from {schema}.event_reader_version n
                                        where n.reader = event_run_version.reader)))
    where r.name = event_run_version.reader;
    update {schema}.event_parked p set attempts = 0, next_attempt = clock_timestamp()
    where p.reader = event_run_version.reader and p.next_attempt = 'infinity';
end
$event_store$;

drop function {schema}.event_register(text, boolean, text[]);

-- Every copy registers its readers when it starts. A newer version than the running one takes over: older copies get no
-- more events. If one of them is handling an event, this waits until it is done.
create function {schema}.event_register(reader text, reader_version integer, from_beginning boolean, types text[])
    returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    mark        bigint;
    last_number bigint := 0;
    still_open  bigint[] := '{}';
    sorted      text[] := (select array_agg(distinct t order by t) from unnest(event_register.types) t);
    known       text[];
    unknown     text;
begin
    if reader_version < 1 then
        raise exception 'The version of event reader "%" must be 1 or higher', reader;
    end if;
    select t into unknown from unnest(sorted) t
    where not exists (select 1 from {schema}.event_type y where y.name = t) limit 1;
    if found then
        raise exception 'Event reader "%" handles "%", which is not declared in this event store', reader, unknown;
    end if;

    if not exists (select 1 from {schema}.event_reader r where r.name = reader) then
        select w.position into mark from {schema}.event_high_water w;
        if from_beginning then
            mark := 0;
        else
            if row_security_active({schema_literal} || '.event_store') then
                raise exception 'Row-level security would hide events from reader "%"', reader;
            end if;
            -- The last number must be read before the events: a number that is missing then may belong to an open save.
            select case when s.is_called then s.last_value else 0 end into last_number
            from {schema}.event_store_position s;
            select coalesce(array_agg(n order by n), '{}') into still_open
            from generate_series(mark + 1, last_number) n
            where not exists (select 1 from {schema}.event_store e where e.position = n);
            mark := greatest(mark, coalesce(still_open[1] - 1, last_number));
        end if;
        insert into {schema}.event_reader (name, position, types, now_last, now_open)
        values (reader, mark, sorted, last_number, still_open)
        on conflict do nothing;
    end if;

    if not exists (select 1 from {schema}.event_reader_version v
                   where v.reader = event_register.reader and v.version = reader_version) then
        -- Two copies that both add a version would otherwise deadlock at the lock below.
        perform from {schema}.event_reader r where r.name = reader for update;
    end if;
    insert into {schema}.event_reader_version (reader, version, types) values (reader, reader_version, sorted)
    on conflict do nothing;
    select v.types into known from {schema}.event_reader_version v
    where v.reader = event_register.reader and v.version = reader_version;
    if known <> sorted then
        raise exception 'Event reader "%" handles other events than before, but its version is still %', reader,
            reader_version
            using hint = 'Give the reader a higher version. Registered: ' || array_to_string(known, ', ')
                || '. Now: ' || array_to_string(sorted, ', ') || '.';
    end if;

    -- No lock if there is nothing to change, so a start doesn't have to wait for an event that is being handled.
    if exists (select 1 from {schema}.event_reader r where r.name = reader and r.version < reader_version) then
        perform from {schema}.event_reader r where r.name = reader and r.version < reader_version for update;
        if found then
            perform {schema}.event_run_version(reader, reader_version);
        end if;
    end if;
end
$event_store$;

-- For an operator. Rolls a reader back to a version that ran before, or forward again. Stop every copy with a newer
-- version first: one that starts later makes its version the running one again.
create function {schema}.event_set_version(reader text, reader_version integer) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    if not exists (select 1 from {schema}.event_reader_version v
                   where v.reader = event_set_version.reader and v.version = reader_version) then
        raise exception 'Event reader "%" never had version %', reader, reader_version;
    end if;
    perform from {schema}.event_reader r where r.name = event_set_version.reader for update;
    perform {schema}.event_run_version(reader, reader_version);
end
$event_store$;

drop function {schema}.event_next(text, text[]);

-- The reader's next event, for a copy that runs "reader_version". Locks the reader until the caller's transaction ends.
-- "attempts" is null for a new event, and otherwise says how often this event of a record that was set aside has failed.
-- No row: nothing to do, another copy is busy with this reader, or another version runs. Commit also then: the bookmark
-- may have passed events of other types. A row with position 0 is not an event. It means that records were set aside to
-- wait for another version: commit that, and ask again.
create function {schema}.event_next(reader text, reader_version integer)
    returns table (from_position bigint, "position" bigint, event_id uuid, record_type text, record_id text,
                   order_number integer, type text, payload text, occurred_at timestamptz, attempts integer)
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    bookmark {schema}.event_reader;
    next     record;
    event    {schema}.event_store;
    running  text[];
    changed  boolean := false;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;

    select * into bookmark from {schema}.event_reader r where r.name = reader;
    if not found then
        raise exception 'Event reader "%" is not registered', reader;
    end if;
    -- Nothing to do: no lock.
    if bookmark.paused is not null or bookmark.version <> reader_version then
        return;
    end if;
    if not (bookmark.position < (select w.position from {schema}.event_high_water w)
            and (bookmark.next_try is null or bookmark.next_try <= clock_timestamp()))
        and not exists (select 1 from {schema}.event_parked p
                        where p.reader = event_next.reader and p.next_attempt <= clock_timestamp()) then
        return;
    end if;

    select * into bookmark from {schema}.event_reader r where r.name = reader for update skip locked;
    if not found or bookmark.paused is not null or bookmark.version <> reader_version then
        return;
    end if;
    select v.types into running from {schema}.event_reader_version v
    where v.reader = event_next.reader and v.version = reader_version;

    -- At most this many at a time, so the transaction stays short.
    for i in 1..1000 loop
        select * into next from {schema}.event_find(reader);
        if next.found_position is null then
            return;
        end if;
        select * into event from {schema}.event_store e where e.position = next.found_position;
        if event.type = any (running) then
            -- If records were set aside just now, that must be committed first. Otherwise a failure of this event would
            -- undo it, and the bookmark would not be where the event was found.
            exit when changed;
            return query
                select next.from_position, event.position, event.event_id, event.record_type, event.record_id,
                       event.order_number, event.type, event.payload, event.occurred_at,
                       (select p.attempts from {schema}.event_parked p
                        where next.was_parked and p.reader = event_next.reader and p.record_type = event.record_type
                          and p.record_id = event.record_id);
            return;
        end if;

        -- Only the newest version handles this event, and it was rolled back. The record waits for it.
        changed := true;
        insert into {schema}.event_parked (reader, record_type, record_id, from_order, attempts, next_attempt, error)
        values (event_next.reader, event.record_type, event.record_id, event.order_number, 0, 'infinity',
                'Waits for a version of the reader that handles ' || event.type)
        on conflict (reader, record_type, record_id) do update
        set from_order = excluded.from_order, attempts = 0, next_attempt = excluded.next_attempt,
            error = excluded.error;
        if not next.was_parked then
            update {schema}.event_reader r
            set position = event.position, trying = null, tries = 0, next_try = null
            where r.name = reader;
        end if;
    end loop;
    return query select bookmark.position, 0::bigint, '00000000-0000-0000-0000-000000000000'::uuid, '', '', 0, '', '',
                        clock_timestamp(), null::integer;
end
$event_store$;

drop function {schema}.event_done(text, bigint, bigint, text, text, integer, boolean);

-- The event is handled. Runs in the transaction that did the work. Fails if another version runs now, if the bookmark
-- isn't where event_next found it, or if the record that was set aside has been caught up.
create function {schema}.event_done(reader text, reader_version integer, from_position bigint, to_position bigint,
                                    record_type text, record_id text, order_number integer, was_parked boolean)
    returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    -- The caller has kept this row locked since event_next, unless its connection was lost.
    perform from {schema}.event_reader r where r.name = reader and r.version = reader_version for update;
    if not found then
        raise exception 'Event reader "%" no longer runs version %', reader, reader_version
            using errcode = 'serialization_failure';
    end if;
    if was_parked then
        update {schema}.event_parked p
        set from_order = event_done.order_number + 1, attempts = 0, next_attempt = clock_timestamp()
        where p.reader = event_done.reader and p.record_type = event_done.record_type
          and p.record_id = event_done.record_id and p.from_order <= event_done.order_number;
    else
        update {schema}.event_reader r set position = to_position, trying = null, tries = 0, next_try = null
        where r.name = reader and r.position = event_done.from_position and to_position > event_done.from_position;
    end if;
    if not found then
        raise exception 'The bookmark of event reader "%" has moved', reader using errcode = 'serialization_failure';
    end if;
    update {schema}.event_reader r set parked_turn = not was_parked where r.name = reader;
end
$event_store$;

drop function {schema}.event_failed(text, bigint, bigint, text, text, integer, integer, text, interval[], integer);

-- The event failed. As before, but only for the version that runs. Only records that failed count towards max_parked,
-- not those that wait for another version or are catching up.
create function {schema}.event_failed(reader text, reader_version integer, from_position bigint, to_position bigint,
                                      record_type text, record_id text, order_number integer, attempts integer,
                                      error text, waits interval[], max_parked integer)
    returns text
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    bookmark {schema}.event_reader;
    next     timestamptz;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;
    select * into bookmark from {schema}.event_reader r where r.name = reader for update;
    if bookmark.version <> reader_version then
        return 'moved';
    end if;

    if attempts is not null then
        -- Unless another copy or an operator has changed it since.
        update {schema}.event_parked p
        set attempts = p.attempts + 1, next_attempt = clock_timestamp() + waits[p.attempts + 1],
            from_order = event_failed.order_number, error = event_failed.error
        where p.reader = event_failed.reader and p.record_type = event_failed.record_type
          and p.record_id = event_failed.record_id and p.from_order <= event_failed.order_number
          and p.attempts = event_failed.attempts and p.next_attempt is not null
        returning p.next_attempt into next;
        if not found then
            return 'moved';
        end if;
        update {schema}.event_reader r set parked_turn = false where r.name = reader;
        return case when next is null then 'stopped' else 'parked' end;
    end if;

    if bookmark.position <> event_failed.from_position then
        return 'moved';
    end if;
    perform {schema}.event_forget_caught_up(bookmark);
    -- event_next left out records that were set aside then. One of them may have caught up since, and its event before
    -- this one would be lost.
    if {schema}.event_first(bookmark, to_position) is distinct from to_position then
        return 'moved';
    end if;
    if (select count(*) from {schema}.event_parked p where p.reader = event_failed.reader
        and (p.attempts > 0 or p.next_attempt is null)) >= max_parked then
        update {schema}.event_reader r set paused = 'Too many records are set aside. Last error: ' || error
        where r.name = reader;
        return 'paused';
    end if;

    next := clock_timestamp() + waits[1];
    insert into {schema}.event_parked (reader, record_type, record_id, from_order, attempts, next_attempt, error)
    values (reader, record_type, record_id, order_number, 1, next, error);
    update {schema}.event_reader r
    set position = to_position, trying = null, tries = 0, next_try = null, parked_turn = true
    where r.name = reader;
    return case when next is null then 'stopped' else 'parked' end;
end
$event_store$;

drop function {schema}.event_interrupted(text, bigint, bigint, text, text, integer, integer, text, interval[], integer, interval[]);

-- The event was cut off. As before, but only for the version that runs.
create function {schema}.event_interrupted(reader text, reader_version integer, from_position bigint,
                                           to_position bigint, record_type text, record_id text, order_number integer,
                                           attempts integer, error text, waits interval[], max_parked integer,
                                           interrupted_waits interval[])
    returns text
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    bookmark {schema}.event_reader;
    times    integer;
begin
    select * into bookmark from {schema}.event_reader r where r.name = reader for update;
    times := case when bookmark.trying = to_position then bookmark.tries + 1 else 1 end;
    if attempts is not null or times > cardinality(interrupted_waits) then
        return {schema}.event_failed(reader, reader_version, from_position, to_position, record_type, record_id,
                                     order_number, attempts, error, waits, max_parked);
    end if;
    if bookmark.version <> reader_version or bookmark.position <> event_interrupted.from_position then
        return 'moved';
    end if;
    update {schema}.event_reader r
    set trying = to_position, tries = times, next_try = clock_timestamp() + interrupted_waits[times]
    where r.name = reader;
    return 'retry';
end
$event_store$;

-- A running copy says which versions of its readers it has. Repeat it every 30 seconds.
create function {schema}.event_copy_seen(copy uuid, readers text[], versions integer[]) returns void
    language sql security definer set search_path = pg_catalog, pg_temp as
$event_store$
    delete from {schema}.event_copy c where c.seen_at < clock_timestamp() - interval '1 day';
    insert into {schema}.event_copy as c (copy, reader, version, seen_at)
    select event_copy_seen.copy, r.name, r.version, clock_timestamp()
    from unnest(readers, versions) as r (name, version)
    on conflict (copy, reader) do update set version = excluded.version, seen_at = excluded.seen_at;
$event_store$;

-- A copy stops.
create function {schema}.event_copy_gone(copy uuid) returns void
    language sql security definer set search_path = pg_catalog, pg_temp as
$event_store$
    delete from {schema}.event_copy c where c.copy = event_copy_gone.copy;
$event_store$;

drop function {schema}.event_status();

-- One row for each reader, to alert on. "parked" counts the records that are set aside, "stopped" those among them that
-- wait for a resend. "waiting" counts records that wait for another version. "copies" counts the copies seen in the last
-- 90 seconds that have the running version, "newer_copies" those with a newer one.
create function {schema}.event_status()
    returns table (reader text, version integer, "position" bigint, high_water bigint, paused text, parked bigint,
                   stopped bigint, waiting bigint, copies bigint, newer_copies bigint)
    language sql stable security definer set search_path = pg_catalog, pg_temp as
$event_store$
    select r.name, r.version, r.position, w.position, r.paused, p.parked, p.stopped, p.waiting, c.copies, c.newer
    from {schema}.event_reader r
    cross join {schema}.event_high_water w
    cross join lateral (
        select count(*) filter (where k.next_attempt is distinct from 'infinity') as parked,
               count(*) filter (where k.next_attempt is null) as stopped,
               count(*) filter (where k.next_attempt = 'infinity') as waiting
        from {schema}.event_parked k where k.reader = r.name) p
    cross join lateral (
        select count(*) filter (where s.version = r.version) as copies,
               count(*) filter (where s.version > r.version) as newer
        from {schema}.event_copy s
        where s.reader = r.name and s.seen_at > clock_timestamp() - interval '90 seconds') c
    order by r.name
$event_store$;

revoke all on function {schema}.event_run_version(text, integer) from public;
revoke all on function {schema}.event_register(text, integer, boolean, text[]) from public;
revoke all on function {schema}.event_set_version(text, integer) from public;
revoke all on function {schema}.event_next(text, integer) from public;
revoke all on function {schema}.event_done(text, integer, bigint, bigint, text, text, integer, boolean) from public;
revoke all on function {schema}.event_failed(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer) from public;
revoke all on function {schema}.event_interrupted(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, interval[]) from public;
revoke all on function {schema}.event_copy_seen(uuid, text[], integer[]) from public;
revoke all on function {schema}.event_copy_gone(uuid) from public;
revoke all on function {schema}.event_status() from public;
