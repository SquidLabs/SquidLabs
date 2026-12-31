-- Partition keys, version 1. Needs event-versions.sql. Applications copy this into their migrations, so never change it
-- after a release: add a new script instead.
-- It replaces event_done, event_failed, event_interrupted, event_resume, event_set_aside and event_status, so a login that
-- isn't the owner needs its permissions on them again, and also on event_key_status and event_take. The README has the
-- whole list. event_take was event_next. It has another name so that a copy of the application that still works without
-- keys stops there, and not only after its handlers have run.
--
-- How readers work from here on. Each reader has a bookmark for every partition key that has something to do: a row in
-- event_reader_key. A key without a row is level with event_reader.position, which is how far the reader has looked for
-- keys with new events. Events without a key have the empty key, which works like any other.
--
-- Locks. A transaction takes them in this order:
--   1. the reader's version lock (advisory): shared to handle an event, alone to change the version. Not a row lock,
--      because new shared row locks can keep a transaction that wants the row for itself waiting for ever.
--   2. rows of event_reader_key: held while an event of that key is handled
--   3. rows of event_parked
--   4. the row of event_reader: only for a moment, never while an event is handled
-- Who holds 4 can't wait for a key that is locked. If the key is awake, that isn't needed: only event_key_rest puts a key
-- to sleep, and it takes 4 first and then looks again. If it is asleep, whoever holds it may leave it so, or be undone.
-- Then event_find_keys doesn't go past the key's event, and finds it again the next time.

alter table {schema}.event_store  add column partition_key text not null default '';
alter table {schema}.event_record add column partition_key text not null default '';
alter table {schema}.event_parked add column partition_key text not null default '';

-- Finds the next event of a key.
create index event_store_key_type_position on {schema}.event_store (partition_key, type, position);
create index event_parked_key_next_attempt on {schema}.event_parked (reader, partition_key, next_attempt);
drop index {schema}.event_parked_next_attempt;

create table {schema}.event_reader_key (
    reader        text not null references {schema}.event_reader (name) on delete cascade,
    partition_key text not null,
    -- The key's bookmark.
    position      bigint not null,
    -- When to look at this key again. The one that is due longest goes first, so keys take turns.
    -- infinity: when something wakes it.
    due           timestamptz not null default clock_timestamp(),
    -- As these were in event_reader before: see event-failures.sql.
    paused        text,
    trying        bigint,
    tries         integer not null default 0,
    next_try      timestamptz,
    parked_turn   boolean not null default false,
    parked_first  boolean not null default false,
    primary key (reader, partition_key)
);
create index event_reader_key_due on {schema}.event_reader_key (reader, due);

-- Until now each reader had one bookmark. That becomes the bookmark of the empty key.
insert into {schema}.event_reader_key
    (reader, partition_key, position, due, paused, trying, tries, next_try, parked_turn, parked_first)
select r.name, '', r.position, case when r.paused is null then clock_timestamp() else 'infinity' end, r.paused,
       r.trying, r.tries, r.next_try, r.parked_turn, r.parked_first
from {schema}.event_reader r;

drop function {schema}.event_next(text, integer);
drop function {schema}.event_find(text);
drop function {schema}.event_first({schema}.event_reader, bigint);
drop function {schema}.event_forget_caught_up({schema}.event_reader);
drop function {schema}.event_done(text, integer, bigint, bigint, text, text, integer, boolean);
drop function {schema}.event_failed(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer);
drop function {schema}.event_interrupted(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, interval[]);
drop function {schema}.event_resume(text);
drop function {schema}.event_set_aside(text, text, text, text);
drop function {schema}.event_status();

-- "paused" stays, for a pause of all keys. "position" now says how far the reader has looked for keys.
alter table {schema}.event_reader
    drop column trying, drop column tries, drop column next_try, drop column parked_turn, drop column parked_first;
update {schema}.event_reader set paused = null;

-- As before, but a record keeps its partition key: its events would otherwise not stay in order.
create or replace function {schema}.event_store_number() returns trigger
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    if not exists (select 1 from {schema}.event_type t where t.name = new.type) then
        raise exception 'Event type "%" is not declared in this event store', new.type
            using hint = 'Declare it where the application calls AddEventStore.';
    end if;

    -- The order of these three steps matters.
    -- 1. A transaction number, so every transaction that holds a position can be seen by its number.
    perform pg_current_xact_id();

    -- 2. The record's counter. Other saves for this record wait here until this transaction ends.
    insert into {schema}.event_record as r (record_type, record_id, last_order_number, partition_key)
    values (new.record_type, new.record_id, 1, new.partition_key)
    on conflict (record_type, record_id) do update set last_order_number = r.last_order_number + 1
    where r.partition_key = excluded.partition_key
    returning r.last_order_number into new.order_number;
    if not found then
        raise exception 'The events of % "%" have another partition key than "%"', new.record_type, new.record_id,
            new.partition_key
            using errcode = 'integrity_constraint_violation',
                  hint = 'All events of one record need the same partition key.';
    end if;

    -- ON CONFLICT DO NOTHING would skip the row but keep the raised counter, and so leave a gap.
    if exists (select 1 from {schema}.event_store e where e.event_id = new.event_id) then
        raise exception 'Event % is already stored', new.event_id using errcode = 'unique_violation';
    end if;

    -- 3. The overall number. Taken before step 2, two saves could get their two numbers in opposite order.
    new.position := nextval({schema_literal} || '.event_store_position');
    return new;
end
$event_store$;

-- Internal. The number of a reader's version lock.
create function {schema}.event_version_lock(reader text) returns bigint
    language sql immutable set search_path = pg_catalog, pg_temp as
$event_store$
    select hashtextextended({schema_literal} || '.event_reader ' || reader, 0)
$event_store$;

-- Internal. Makes a version the running one, for all keys. Records that waited for another version are looked at again.
-- The caller holds the version lock alone.
--
-- Events of types that the reader didn't handle until now were passed. But a key that is asleep still has the bookmark of
-- its last event, before them, so that is moved first.
create or replace function {schema}.event_run_version(reader text, reader_version integer) returns void
    language plpgsql set search_path = pg_catalog, pg_temp as
$event_store$
declare
    bookmark {schema}.event_reader;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;
    update {schema}.event_reader_key k
    set trying = null, tries = 0, next_try = null,
        due = case when k.paused is null then clock_timestamp() else k.due end
    where k.reader = event_run_version.reader;
    update {schema}.event_parked p set attempts = 0, next_attempt = clock_timestamp()
    where p.reader = event_run_version.reader and p.next_attempt = 'infinity';
    select * into bookmark from {schema}.event_reader r where r.name = event_run_version.reader for no key update;
    update {schema}.event_reader_key k set position = bookmark.position
    where k.reader = event_run_version.reader and k.position < bookmark.position
      and {schema}.event_first(bookmark, k, bookmark.position) is null;
    update {schema}.event_reader r
    set version = reader_version,
        types = (select array_agg(distinct t)
                 from {schema}.event_reader_version v cross join unnest(v.types) t
                 where v.reader = event_run_version.reader and v.version >= reader_version)
    where r.name = event_run_version.reader;
end
$event_store$;

-- Every copy registers its readers when it starts. A newer version than the running one takes over: older copies get no
-- more events, of any key. This waits until the events that they are handling now are done.
create or replace function {schema}.event_register(reader text, reader_version integer, from_beginning boolean,
                                                   types text[]) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    mark        bigint;
    last_number bigint := 0;
    still_open  bigint[] := '{}';
    -- In an order that doesn't depend on the database's collation, because it is compared below.
    sorted      text[] := (select array_agg(t order by t collate "C") from (select distinct unnest(event_register.types)) q (t));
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

    -- No lock if there is nothing to change, so a start doesn't have to wait for events that are being handled.
    if not exists (select 1 from {schema}.event_reader_version v
                   where v.reader = event_register.reader and v.version = reader_version)
        or exists (select 1 from {schema}.event_reader r where r.name = reader and r.version < reader_version) then
        perform pg_advisory_xact_lock({schema}.event_version_lock(reader));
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

    if exists (select 1 from {schema}.event_reader r where r.name = reader and r.version < reader_version) then
        perform {schema}.event_run_version(reader, reader_version);
    end if;
end
$event_store$;

-- For an operator. Rolls a reader back to a version that ran before, or forward again. Stop every copy with a newer
-- version first: one that starts later makes its version the running one again.
create or replace function {schema}.event_set_version(reader text, reader_version integer) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    if not exists (select 1 from {schema}.event_reader_version v
                   where v.reader = event_set_version.reader and v.version = reader_version) then
        raise exception 'Event reader "%" never had version %', reader, reader_version;
    end if;
    perform pg_advisory_xact_lock({schema}.event_version_lock(reader));
    perform {schema}.event_run_version(reader, reader_version);
end
$event_store$;

-- Internal. The first event after the key's bookmark and up to "up_to" that the reader should get, leaving out records
-- that are set aside.
create function {schema}.event_first(bookmark {schema}.event_reader, key {schema}.event_reader_key, up_to bigint)
    returns bigint
    language plpgsql stable set search_path = pg_catalog, pg_temp as
$event_store$
declare
    first bigint;
begin
    if key.position < bookmark.now_last then
        select min(e.position) into first from {schema}.event_store e
        where e.position = any (bookmark.now_open) and e.position > key.position and e.position <= up_to
          and e.partition_key = key.partition_key and e.type = any (bookmark.types)
          and not exists (select 1 from {schema}.event_parked p
                          where p.reader = bookmark.name and p.record_type = e.record_type and p.record_id = e.record_id);
        if first is not null then
            return first;
        end if;
    end if;
    return (
        select min(q.position)
        from unnest(bookmark.types) t
        cross join lateral (
            select e.position from {schema}.event_store e
            where e.partition_key = key.partition_key and e.type = t
              and e.position > greatest(key.position, bookmark.now_last) and e.position <= up_to
              and not exists (select 1 from {schema}.event_parked p
                              where p.reader = bookmark.name and p.record_type = e.record_type
                                and p.record_id = e.record_id)
            order by e.position limit 1) q);
end
$event_store$;

-- Internal. Forgets the key's records that have no waiting events any more, so are level with its bookmark. event_find
-- does that too, but if the event it then returns fails, that is undone.
create function {schema}.event_forget_caught_up(bookmark {schema}.event_reader, key {schema}.event_reader_key)
    returns void
    language sql set search_path = pg_catalog, pg_temp as
$event_store$
    delete from {schema}.event_parked p
    where p.reader = key.reader and p.partition_key = key.partition_key
      and not exists (select 1 from {schema}.event_store e
                      where e.record_type = p.record_type and e.record_id = p.record_id
                        and e.order_number >= p.from_order and e.position <= key.position
                        and e.type = any (bookmark.types))
$event_store$;

-- Internal. Looks for keys with events after event_reader.position, up to the high water mark, and wakes them. Looks at
-- a limited number of events, so call it again until the position is there. Commit soon: it locks the reader's row.
-- Raises lock_not_available if it can't get any further, because the next event has a key that is asleep and locked.
create function {schema}.event_find_keys(reader text) returns void
    language plpgsql set search_path = pg_catalog, pg_temp as
$event_store$
declare
    bookmark {schema}.event_reader;
    mark     bigint;
    first    bigint;
    reached  bigint;
    keys     text[];
    asleep   text[];
    woken    text[];
begin
    select * into bookmark from {schema}.event_reader r where r.name = event_find_keys.reader for no key update;
    select w.position into mark from {schema}.event_high_water w;
    if bookmark.position >= mark then
        return; -- Another copy did it.
    end if;

    -- Jumps over events of other types, however many there are.
    if bookmark.position < bookmark.now_last then
        select min(e.position) into first from {schema}.event_store e
        where e.position = any (bookmark.now_open) and e.position > bookmark.position and e.position <= mark
          and e.type = any (bookmark.types);
    end if;
    if first is null then
        select min(q.position) into first
        from unnest(bookmark.types) t
        cross join lateral (
            select e.position from {schema}.event_store e
            where e.type = t and e.position > greatest(bookmark.position, bookmark.now_last) and e.position <= mark
            order by e.position limit 1) q;
    end if;

    reached := mark;
    if first is not null then
        reached := least(mark, first + 9999);
        select array_agg(distinct e.partition_key) into keys from {schema}.event_store e
        where e.position between first and reached and e.type = any (bookmark.types)
          and (e.position > bookmark.now_last or e.position = any (bookmark.now_open));

        select array_agg(k.partition_key) into asleep from {schema}.event_reader_key k
        where k.reader = event_find_keys.reader and k.partition_key = any (keys) and k.paused is null
          and k.due > clock_timestamp();
        if asleep is not null then
            with q as (
                select o.partition_key from {schema}.event_reader_key o
                where o.reader = event_find_keys.reader and o.partition_key = any (asleep)
                for no key update skip locked),
            u as (
                update {schema}.event_reader_key k
                set due = case when k.paused is null then clock_timestamp() else k.due end
                from q where k.reader = event_find_keys.reader and k.partition_key = q.partition_key
                returning k.partition_key)
            select coalesce(array_agg(u.partition_key), '{}') into woken from u;
            -- Up to the first event of a key that could not be woken.
            select coalesce(min(e.position) - 1, reached) into reached from {schema}.event_store e
            where e.position between first and reached and e.type = any (bookmark.types)
              and (e.position > bookmark.now_last or e.position = any (bookmark.now_open))
              and e.partition_key = any (asleep) and e.partition_key <> all (woken);
            if reached <= bookmark.position then
                raise exception 'Key of reader "%" is locked', reader using errcode = 'lock_not_available';
            end if;
        end if;
        -- Only here are keys added, and the reader's row is locked, so a key can't appear in between.
        insert into {schema}.event_reader_key (reader, partition_key, position)
        select event_find_keys.reader, n, bookmark.position from unnest(keys) n
        where not exists (select 1 from {schema}.event_reader_key k
                          where k.reader = event_find_keys.reader and k.partition_key = n);
    end if;
    update {schema}.event_reader r set position = reached where r.name = event_find_keys.reader;
end
$event_store$;

-- Internal. The event of this key that a reader should handle now. The caller has locked the key's row.
create function {schema}.event_find(bookmark {schema}.event_reader, key {schema}.event_reader_key,
                                    out found_position bigint, out was_parked boolean)
    language plpgsql set search_path = pg_catalog, pg_temp as
$event_store$
declare
    now_at timestamptz := clock_timestamp();
    parked {schema}.event_parked;
begin
    if key.parked_first then
        key.parked_turn := true;
    end if;
    for turn in 1..2 loop
        if (turn = 1) = key.parked_turn then
            loop
                select * into parked from {schema}.event_parked p
                where p.reader = key.reader and p.partition_key = key.partition_key and p.next_attempt <= now_at
                order by p.next_attempt limit 1;
                if not found then
                    if key.parked_first then
                        update {schema}.event_reader_key k set parked_first = false
                        where k.reader = key.reader and k.partition_key = key.partition_key;
                    end if;
                    exit;
                end if;

                select e.position into found_position from {schema}.event_store e
                where e.record_type = parked.record_type and e.record_id = parked.record_id
                  and e.order_number >= parked.from_order and e.position <= key.position
                  and e.type = any (bookmark.types)
                order by e.order_number limit 1;
                if found then
                    was_parked := true;
                    return;
                end if;
                -- The record has caught up with the bookmark. From here on it is an ordinary record.
                delete from {schema}.event_parked p
                where p.reader = key.reader and p.record_type = parked.record_type and p.record_id = parked.record_id;
            end loop;
        elsif key.position < bookmark.position and (key.next_try is null or key.next_try <= now_at) then
            -- The bookmark stays where it is while an event is handled. event_done and event_failed move it.
            found_position := {schema}.event_first(bookmark, key, bookmark.position);
            if found_position is not null then
                was_parked := false;
                return;
            end if;
        end if;
    end loop;
end
$event_store$;

-- Internal. Nothing to do for this key right now. Decides when to look at it again, or forgets it if it is level with
-- the reader. The caller has locked the key's row, and commits soon.
create function {schema}.event_key_rest(key {schema}.event_reader_key) returns void
    language plpgsql set search_path = pg_catalog, pg_temp as
$event_store$
declare
    now_at   timestamptz := clock_timestamp();
    bookmark {schema}.event_reader;
    next     timestamptz;
begin
    -- From here on nobody can wake the key. Who did so just before is seen below.
    select * into bookmark from {schema}.event_reader r where r.name = key.reader for no key update;
    if key.next_try is null or key.next_try <= now_at then
        if {schema}.event_first(bookmark, key, bookmark.position) is not null then
            return; -- Still due.
        end if;
        key.position := bookmark.position;
        key.trying := null;
        key.tries := 0;
        key.next_try := null;
    end if;

    select min(p.next_attempt) into next from {schema}.event_parked p
    where p.reader = key.reader and p.partition_key = key.partition_key;
    if key.next_try is null and next is null
        and not exists (select 1 from {schema}.event_parked p
                        where p.reader = key.reader and p.partition_key = key.partition_key) then
        delete from {schema}.event_reader_key k where k.reader = key.reader and k.partition_key = key.partition_key;
        return;
    end if;
    update {schema}.event_reader_key k
    set position = key.position, trying = key.trying, tries = key.tries, next_try = key.next_try,
        due = coalesce(least(next, key.next_try), 'infinity')
    where k.reader = key.reader and k.partition_key = key.partition_key;
end
$event_store$;

-- The reader's next event, for a copy that runs "reader_version". Until the caller's transaction ends, other copies get
-- no events of the same key. "attempts" is null for a new event, and otherwise says how often this event of a record
-- that was set aside has failed.
-- No row: nothing to do, other copies are busy with all keys that have something to do, or another version runs. A row
-- with position 0 is not an event. It means that something was written down that others are waiting for: commit that,
-- and ask again.
create function {schema}.event_take(reader text, reader_version integer)
    returns table (from_position bigint, "position" bigint, event_id uuid, record_type text, record_id text,
                   order_number integer, type text, payload text, occurred_at timestamptz, attempts integer,
                   partition_key text)
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    now_at   timestamptz := clock_timestamp();
    bookmark {schema}.event_reader;
    key      {schema}.event_reader_key;
    next     record;
    event    {schema}.event_store;
    running  text[];
    looked   boolean := false;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;

    select * into bookmark from {schema}.event_reader r where r.name = reader;
    if not found then
        raise exception 'Event reader "%" is not registered', reader;
    end if;
    if bookmark.paused is not null or bookmark.version <> reader_version then
        return;
    end if;

    if bookmark.position < (select w.position from {schema}.event_high_water w) then
        begin
            perform {schema}.event_find_keys(reader);
            looked := true;
        exception when lock_not_available then
            null; -- This has released the reader's row. Meanwhile, handle the events that were found before.
        end;
    end if;
    if not looked then
        -- Nothing to do: no lock.
        if not exists (select 1 from {schema}.event_reader_key k where k.reader = event_take.reader and k.due <= now_at)
            -- Another version is starting or being set.
            or not pg_try_advisory_xact_lock_shared({schema}.event_version_lock(reader)) then
            return;
        end if;
        select * into bookmark from {schema}.event_reader r where r.name = reader;
        if bookmark.paused is not null or bookmark.version <> reader_version then
            return;
        end if;

        select * into key from {schema}.event_reader_key k
        where k.reader = event_take.reader and k.due <= now_at
        order by k.due limit 1
        for no key update skip locked;
        if not found then
            return;
        end if;

        select * into next from {schema}.event_find(bookmark, key);
        if next.found_position is null then
            perform {schema}.event_key_rest(key);
        else
            select * into event from {schema}.event_store e where e.position = next.found_position;
            select v.types into running from {schema}.event_reader_version v
            where v.reader = event_take.reader and v.version = reader_version;
            if event.type = any (running) then
                return query
                    select key.position, event.position, event.event_id, event.record_type, event.record_id,
                           event.order_number, event.type, event.payload, event.occurred_at,
                           (select p.attempts from {schema}.event_parked p
                            where next.was_parked and p.reader = event_take.reader
                              and p.record_type = event.record_type and p.record_id = event.record_id),
                           event.partition_key;
                return;
            end if;

            -- Only a newer version handles this event, and it was rolled back. The record waits for it.
            insert into {schema}.event_parked
                (reader, record_type, record_id, partition_key, from_order, attempts, next_attempt, error)
            values (event_take.reader, event.record_type, event.record_id, event.partition_key, event.order_number, 0,
                    'infinity', 'Waits for a version of the reader that handles ' || event.type)
            on conflict (reader, record_type, record_id) do update
            set from_order = excluded.from_order, attempts = 0, next_attempt = excluded.next_attempt,
                error = excluded.error;
            if not next.was_parked then
                update {schema}.event_reader_key k
                set position = event.position, trying = null, tries = 0, next_try = null, due = clock_timestamp()
                where k.reader = event_take.reader and k.partition_key = key.partition_key;
            end if;
        end if;
    end if;
    return query select bookmark.position, 0::bigint, '00000000-0000-0000-0000-000000000000'::uuid, '', '', 0, '', '',
                        clock_timestamp(), null::integer, '';
end
$event_store$;

-- The event is handled. Runs in the transaction that did the work. Fails if another version runs now, if the key's
-- bookmark isn't where event_take found it, or if the record that was set aside has been caught up.
create function {schema}.event_done(reader text, reader_version integer, from_position bigint, to_position bigint,
                                    record_type text, record_id text, order_number integer, was_parked boolean,
                                    partition_key text) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    -- The caller has kept both locks since event_take, unless its connection was lost.
    if not pg_try_advisory_xact_lock_shared({schema}.event_version_lock(reader))
        or not exists (select 1 from {schema}.event_reader r where r.name = reader and r.version = reader_version) then
        raise exception 'Event reader "%" no longer runs version %', reader, reader_version
            using errcode = 'serialization_failure';
    end if;
    update {schema}.event_reader_key k
    set position = case when was_parked then k.position else to_position end,
        trying = case when was_parked then k.trying end,
        tries = case when was_parked then k.tries else 0 end,
        next_try = case when was_parked then k.next_try end,
        parked_turn = not was_parked, due = clock_timestamp()
    where k.reader = event_done.reader and k.partition_key = event_done.partition_key
      and (was_parked or (k.position = event_done.from_position and to_position > event_done.from_position));
    if found and was_parked then
        update {schema}.event_parked p
        set from_order = event_done.order_number + 1, attempts = 0, next_attempt = clock_timestamp()
        where p.reader = event_done.reader and p.record_type = event_done.record_type
          and p.record_id = event_done.record_id and p.from_order <= event_done.order_number;
    end if;
    if not found then
        raise exception 'The bookmark of event reader "%" has moved', reader using errcode = 'serialization_failure';
    end if;
end
$event_store$;

-- The event failed. Runs after its work was undone. Sets the record aside and moves the key's bookmark past the event,
-- both or neither. "waits" are the waits before each retry: after the last one the record is stopped. With "max_parked"
-- failed records in this key the key is paused, with "max_total" in all keys together the whole reader. Records that
-- wait for another version or are catching up don't count.
-- Returns 'parked', 'stopped', 'paused', or 'moved' if another copy has got further in the meantime or another version
-- is taking over. Then the event is tried again.
create function {schema}.event_failed(reader text, reader_version integer, from_position bigint, to_position bigint,
                                      record_type text, record_id text, order_number integer, attempts integer,
                                      error text, waits interval[], max_parked integer, max_total integer,
                                      partition_key text) returns text
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    bookmark {schema}.event_reader;
    key      {schema}.event_reader_key;
    next     timestamptz;
    in_key   bigint;
    in_total bigint;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;
    if not pg_try_advisory_xact_lock_shared({schema}.event_version_lock(reader)) then
        return 'moved';
    end if;
    select * into bookmark from {schema}.event_reader r where r.name = reader;
    if bookmark.version is distinct from reader_version then
        return 'moved';
    end if;
    select * into key from {schema}.event_reader_key k
    where k.reader = event_failed.reader and k.partition_key = event_failed.partition_key for no key update;
    if not found then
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
        update {schema}.event_reader_key k
        set parked_turn = false, due = case when k.paused is null then clock_timestamp() else k.due end
        where k.reader = event_failed.reader and k.partition_key = event_failed.partition_key;
        return case when next is null then 'stopped' else 'parked' end;
    end if;

    if key.position <> event_failed.from_position or key.paused is not null then
        return 'moved';
    end if;
    perform {schema}.event_forget_caught_up(bookmark, key);
    -- event_take left out records that were set aside then. One of them may have caught up since, and its event before
    -- this one would be lost.
    if {schema}.event_first(bookmark, key, to_position) is distinct from to_position then
        return 'moved';
    end if;
    select count(*) filter (where p.partition_key = event_failed.partition_key), count(*) into in_key, in_total
    from {schema}.event_parked p
    where p.reader = event_failed.reader and (p.attempts > 0 or p.next_attempt is null);
    if in_total >= max_total then
        update {schema}.event_reader r set paused = 'Too many records are set aside in total. Last error: ' || error
        where r.name = reader;
        return 'paused';
    end if;
    if in_key >= max_parked then
        update {schema}.event_reader_key k
        set paused = 'Too many records are set aside. Last error: ' || error, due = 'infinity'
        where k.reader = event_failed.reader and k.partition_key = event_failed.partition_key;
        return 'paused';
    end if;

    next := clock_timestamp() + waits[1];
    insert into {schema}.event_parked
        (reader, record_type, record_id, partition_key, from_order, attempts, next_attempt, error)
    values (reader, record_type, record_id, partition_key, order_number, 1, next, error);
    update {schema}.event_reader_key k
    set position = to_position, trying = null, tries = 0, next_try = null, parked_turn = true, due = clock_timestamp()
    where k.reader = event_failed.reader and k.partition_key = event_failed.partition_key;
    return case when next is null then 'stopped' else 'parked' end;
end
$event_store$;

-- The event was cut off, for example by a lost connection or a deadlock. It is tried again after each of
-- "interrupted_waits", and new events of its key wait. After the last one it counts as failed.
-- Returns 'retry' or what event_failed returns.
create function {schema}.event_interrupted(reader text, reader_version integer, from_position bigint,
                                           to_position bigint, record_type text, record_id text, order_number integer,
                                           attempts integer, error text, waits interval[], max_parked integer,
                                           max_total integer, partition_key text, interrupted_waits interval[])
    returns text
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    key   {schema}.event_reader_key;
    times integer;
begin
    if not pg_try_advisory_xact_lock_shared({schema}.event_version_lock(reader))
        or not exists (select 1 from {schema}.event_reader r where r.name = reader and r.version = reader_version) then
        return 'moved';
    end if;
    select * into key from {schema}.event_reader_key k
    where k.reader = event_interrupted.reader and k.partition_key = event_interrupted.partition_key
    for no key update;
    if not found then
        return 'moved';
    end if;
    times := case when key.trying = to_position then key.tries + 1 else 1 end;
    if attempts is not null or times > cardinality(interrupted_waits) then
        return {schema}.event_failed(reader, reader_version, from_position, to_position, record_type, record_id,
                                     order_number, attempts, error, waits, max_parked, max_total, partition_key);
    end if;
    if key.position <> event_interrupted.from_position or key.paused is not null then
        return 'moved';
    end if;
    update {schema}.event_reader_key k
    set trying = to_position, tries = times, next_try = clock_timestamp() + interrupted_waits[times],
        due = clock_timestamp()
    where k.reader = event_interrupted.reader and k.partition_key = event_interrupted.partition_key;
    return 'retry';
end
$event_store$;

-- For an operator. Tries a record again from the event that failed. Returns false if it isn't set aside. If its key is
-- paused, it waits for event_resume. Waits for the event that is being handled in its key, if any.
create or replace function {schema}.event_resend(reader text, record_type text, record_id text) returns boolean
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    its_key text;
begin
    -- Not while the version changes, because that locks all keys. Matters if one transaction resends several records.
    perform pg_advisory_xact_lock_shared({schema}.event_version_lock(reader));
    select p.partition_key into its_key from {schema}.event_parked p
    where p.reader = event_resend.reader and p.record_type = event_resend.record_type
      and p.record_id = event_resend.record_id;
    if not found then
        return false;
    end if;
    update {schema}.event_reader_key k
    set due = case when k.paused is null then clock_timestamp() else k.due end
    where k.reader = event_resend.reader and k.partition_key = its_key;
    update {schema}.event_parked p set attempts = 0, next_attempt = clock_timestamp()
    where p.reader = event_resend.reader and p.record_type = event_resend.record_type
      and p.record_id = event_resend.record_id;
    return found;
end
$event_store$;

-- For an operator. Starts a paused reader again: one key, or with null the whole reader with all its keys. Records that
-- were resent go first, because the reader would pause again if the next new event fails while there are still too many.
-- Returns false if nothing was paused. Waits for events that are still being handled.
create function {schema}.event_resume(reader text, partition_key text) returns boolean
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    all_paused boolean;
    resumed    boolean;
begin
    -- Not while the version changes, because that locks all keys too, in another order.
    perform pg_advisory_xact_lock_shared({schema}.event_version_lock(reader));
    all_paused := event_resume.partition_key is null
        and exists (select 1 from {schema}.event_reader r where r.name = reader and r.paused is not null);
    update {schema}.event_reader_key k
    set paused = null, trying = null, tries = 0, next_try = null, parked_first = true, due = clock_timestamp()
    from (select o.partition_key from {schema}.event_reader_key o
          where o.reader = event_resume.reader
            and (event_resume.partition_key is null or o.partition_key = event_resume.partition_key)
            and (o.paused is not null or all_paused)
          order by o.partition_key for no key update) q
    where k.reader = event_resume.reader and k.partition_key = q.partition_key;
    resumed := found or all_paused;
    if all_paused then
        update {schema}.event_reader r set paused = null where r.name = reader;
    end if;
    return resumed;
end
$event_store$;

-- For an operator. Stops a record until a resend, for an event that never gets as far as failing because it crashes the
-- process. Without a record: the new event that the reader is at in this partition key. With a record: that one, if it
-- is set aside already or if its key is at an event of it; the partition key isn't used then. Returns the event, or no
-- row if nothing was stopped.
create function {schema}.event_set_aside(reader text, reason text, only_type text, only_id text, only_key text)
    returns table (record_type text, record_id text, order_number integer, "position" bigint, partition_key text)
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    bookmark {schema}.event_reader;
    key      {schema}.event_reader_key;
    event    {schema}.event_store;
    its_key  text := only_key;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;
    -- Not while the version changes, because that changes which events the reader gets.
    perform pg_advisory_xact_lock_shared({schema}.event_version_lock(reader));
    select * into bookmark from {schema}.event_reader r where r.name = reader;
    if not found then
        raise exception 'Event reader "%" is not registered', reader;
    end if;
    if only_id is not null then
        select c.partition_key into its_key from {schema}.event_record c
        where c.record_type = only_type and c.record_id = only_id;
    end if;
    -- Waits for the copy that is busy with it, if any.
    select * into key from {schema}.event_reader_key k
    where k.reader = event_set_aside.reader and k.partition_key = its_key for no key update;
    if not found then
        return;
    end if;
    -- Again: it may have looked for keys in the meantime.
    select * into bookmark from {schema}.event_reader r where r.name = reader;
    perform {schema}.event_forget_caught_up(bookmark, key);

    select e.* into event
    from {schema}.event_parked p
    join {schema}.event_store e on e.record_type = p.record_type and e.record_id = p.record_id
    where p.reader = event_set_aside.reader and p.record_type = only_type and p.record_id = only_id
      and e.order_number >= p.from_order and e.type = any (bookmark.types)
    order by e.order_number limit 1;
    if found then
        update {schema}.event_parked p
        set from_order = event.order_number, next_attempt = null, error = reason
        where p.reader = event_set_aside.reader and p.record_type = only_type and p.record_id = only_id;
    else
        select e.* into event from {schema}.event_store e
        where e.position = {schema}.event_first(bookmark, key, bookmark.position)
          and (only_id is null or (e.record_type = only_type and e.record_id = only_id));
        if not found then
            return;
        end if;
        insert into {schema}.event_parked
            (reader, record_type, record_id, partition_key, from_order, attempts, next_attempt, error)
        values (event_set_aside.reader, event.record_type, event.record_id, event.partition_key, event.order_number, 0,
                null, reason);
        update {schema}.event_reader_key k
        set position = event.position, trying = null, tries = 0, next_try = null,
            due = case when k.paused is null then clock_timestamp() else k.due end
        where k.reader = event_set_aside.reader and k.partition_key = its_key;
    end if;
    return query select event.record_type, event.record_id, event.order_number, event.position, event.partition_key;
end
$event_store$;

-- One row for each reader, to alert on. "position" is the bookmark of the key that is furthest behind. "paused" says why
-- the reader or one of its keys is paused, and "paused_keys" counts those keys. "parked" counts the records that are set
-- aside, "stopped" those among them that wait for a resend. "waiting" counts records that wait for another version.
-- "copies" counts the copies seen in the last 90 seconds that have the running version, "newer_copies" those with a
-- newer one.
create function {schema}.event_status()
    returns table (reader text, version integer, "position" bigint, high_water bigint, paused text, paused_keys bigint,
                   parked bigint, stopped bigint, waiting bigint, copies bigint, newer_copies bigint)
    language plpgsql stable security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from event_status';
    end if;
    return query
    select r.name, r.version, least(r.position, k.position), w.position, coalesce(r.paused, k.reason), k.paused,
           p.parked, p.stopped, p.waiting, c.copies, c.newer
    from {schema}.event_reader r
    cross join {schema}.event_high_water w
    cross join lateral (
        select min(k.position) filter (where {schema}.event_first(r, k, r.position) is not null) as position,
               min(k.paused) as reason, count(k.paused) as paused
        from {schema}.event_reader_key k where k.reader = r.name) k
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
    order by r.name;
end
$event_store$;

-- The partition keys of a reader that are behind, paused or have records set aside. "next_position" and
-- "next_occurred_at" are the new event that the key is at, or null. The key that waits longest comes first.
create function {schema}.event_key_status(reader text)
    returns table (partition_key text, "position" bigint, next_position bigint, next_occurred_at timestamptz,
                   paused text, parked bigint, stopped bigint, waiting bigint)
    language plpgsql stable security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from event_key_status';
    end if;
    return query
    select k.partition_key, case when f.first is null then r.position else k.position end, f.first, e.occurred_at,
           k.paused, p.parked, p.stopped, p.waiting
    from {schema}.event_reader r
    join {schema}.event_reader_key k on k.reader = r.name
    cross join lateral (select {schema}.event_first(r, k, r.position) as first) f
    left join {schema}.event_store e on e.position = f.first
    cross join lateral (
        select count(*) filter (where q.next_attempt is distinct from 'infinity') as parked,
               count(*) filter (where q.next_attempt is null) as stopped,
               count(*) filter (where q.next_attempt = 'infinity') as waiting
        from {schema}.event_parked q where q.reader = r.name and q.partition_key = k.partition_key) p
    where r.name = event_key_status.reader
      and (f.first is not null or k.paused is not null or p.parked + p.waiting > 0)
    order by f.first nulls last, k.partition_key;
end
$event_store$;

revoke all on function {schema}.event_version_lock(text) from public;
revoke all on function {schema}.event_first({schema}.event_reader, {schema}.event_reader_key, bigint) from public;
revoke all on function {schema}.event_forget_caught_up({schema}.event_reader, {schema}.event_reader_key) from public;
revoke all on function {schema}.event_find_keys(text) from public;
revoke all on function {schema}.event_find({schema}.event_reader, {schema}.event_reader_key) from public;
revoke all on function {schema}.event_key_rest({schema}.event_reader_key) from public;
revoke all on function {schema}.event_take(text, integer) from public;
revoke all on function {schema}.event_done(text, integer, bigint, bigint, text, text, integer, boolean, text) from public;
revoke all on function {schema}.event_failed(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, integer, text) from public;
revoke all on function {schema}.event_interrupted(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, integer, text, interval[]) from public;
revoke all on function {schema}.event_resume(text, text) from public;
revoke all on function {schema}.event_set_aside(text, text, text, text, text) from public;
revoke all on function {schema}.event_status() from public;
revoke all on function {schema}.event_key_status(text) from public;
