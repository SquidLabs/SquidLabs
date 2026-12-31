-- Failures of event readers, version 1. Needs event-readers.sql. Applications copy this into their migrations, so
-- never change it after a release: add a new script instead.
-- It replaces event_next and event_done, so a login that isn't the owner needs its permissions on them again, and also
-- on event_failed, event_interrupted and event_status. The README has the whole list.

alter table {schema}.event_reader
    -- Why the reader is paused, or null.
    add column paused      text,
    -- The event that was interrupted, how often, and when to try it again.
    add column trying      bigint,
    add column tries       integer not null default 0,
    add column next_try    timestamptz,
    -- Whether a record that was set aside goes first next time. They take turns with new events.
    add column parked_turn boolean not null default false,
    -- Set by event_resume: all records that can be tried again go before the next new event.
    add column parked_first boolean not null default false;

-- Records that were set aside, for one reader. Their later events wait.
create table {schema}.event_parked (
    reader       text not null references {schema}.event_reader (name) on delete cascade,
    record_type  text not null,
    record_id    text not null,
    -- The order number to continue from.
    from_order   integer not null,
    -- How often the event at from_order has failed.
    attempts     integer not null,
    -- Null: stopped. Only a resend starts it again.
    next_attempt timestamptz,
    error        text not null,
    parked_at    timestamptz not null default clock_timestamp(),
    primary key (reader, record_type, record_id)
);
create index event_parked_next_attempt on {schema}.event_parked (reader, next_attempt);

-- Internal. The first event after the bookmark and up to "up_to" that the reader should get, leaving out records that
-- are set aside.
create function {schema}.event_first(bookmark {schema}.event_reader, up_to bigint) returns bigint
    language plpgsql stable set search_path = pg_catalog, pg_temp as
$event_store$
declare
    first bigint;
begin
    if bookmark.position < bookmark.now_last then
        select min(e.position) into first from {schema}.event_store e
        where e.position = any (bookmark.now_open) and e.position > bookmark.position and e.position <= up_to
          and e.type = any (bookmark.types)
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
            where e.type = t and e.position > greatest(bookmark.position, bookmark.now_last) and e.position <= up_to
              and not exists (select 1 from {schema}.event_parked p
                              where p.reader = bookmark.name and p.record_type = e.record_type
                                and p.record_id = e.record_id)
            order by e.position limit 1) q);
end
$event_store$;

-- Internal. Forgets the records that have no waiting events any more, so are level with the bookmark. event_find does
-- that too, but if the event it then returns fails, that is undone.
create function {schema}.event_forget_caught_up(bookmark {schema}.event_reader) returns void
    language sql set search_path = pg_catalog, pg_temp as
$event_store$
    delete from {schema}.event_parked p
    where p.reader = bookmark.name
      and not exists (select 1 from {schema}.event_store e
                      where e.record_type = p.record_type and e.record_id = p.record_id
                        and e.order_number >= p.from_order and e.position <= bookmark.position
                        and e.type = any (bookmark.types))
$event_store$;

-- Internal. The event a reader should handle now. The caller has locked the reader's row.
create function {schema}.event_find(reader text, out from_position bigint, out found_position bigint,
                                    out was_parked boolean)
    language plpgsql set search_path = pg_catalog, pg_temp as
$event_store$
declare
    mark     bigint;
    bookmark {schema}.event_reader;
    parked   {schema}.event_parked;
begin
    select w.position into mark from {schema}.event_high_water w;
    select * into bookmark from {schema}.event_reader r where r.name = event_find.reader;
    if bookmark.parked_first then
        bookmark.parked_turn := true;
    end if;
    for turn in 1..2 loop
        if (turn = 1) = bookmark.parked_turn then
            loop
                select * into parked from {schema}.event_parked p
                where p.reader = event_find.reader and p.next_attempt <= clock_timestamp()
                order by p.next_attempt limit 1;
                if not found then
                    if bookmark.parked_first then
                        update {schema}.event_reader r set parked_first = false where r.name = event_find.reader;
                    end if;
                    exit;
                end if;

                select e.position into found_position from {schema}.event_store e
                where e.record_type = parked.record_type and e.record_id = parked.record_id
                  and e.order_number >= parked.from_order and e.position <= bookmark.position
                  and e.type = any (bookmark.types)
                order by e.order_number limit 1;
                if found then
                    from_position := bookmark.position;
                    was_parked := true;
                    return;
                end if;
                -- The record has caught up with the bookmark. From here on it is an ordinary record.
                delete from {schema}.event_parked p
                where p.reader = event_find.reader and p.record_type = parked.record_type
                  and p.record_id = parked.record_id;
            end loop;
        elsif bookmark.position < mark and (bookmark.next_try is null or bookmark.next_try <= clock_timestamp()) then
            -- The bookmark stays where it is while an event is handled. event_done and event_failed move it.
            found_position := {schema}.event_first(bookmark, mark);
            if found_position is not null then
                from_position := bookmark.position;
                was_parked := false;
                return;
            end if;
            -- Only events of other types, or of records that are set aside: no need to look at them again.
            update {schema}.event_reader r set position = mark, trying = null, tries = 0, next_try = null
            where r.name = event_find.reader;
            bookmark.position := mark;
        end if;
    end loop;
end
$event_store$;

drop function {schema}.event_next(text, text[]);

-- The reader's next event, of the types that the caller handles. "attempts" is null for a new event, and otherwise says
-- how often this event of a record that was set aside has failed. Locks the reader until the caller's transaction ends.
-- No row: nothing to do, or another copy is busy with this reader.
create function {schema}.event_next(reader text, types text[])
    returns table (from_position bigint, "position" bigint, event_id uuid, record_type text, record_id text,
                   order_number integer, type text, payload text, occurred_at timestamptz, attempts integer)
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    bookmark  {schema}.event_reader;
    next      record;
    next_type text;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;

    select * into bookmark from {schema}.event_reader r where r.name = reader;
    if not found then
        raise exception 'Event reader "%" is not registered', reader;
    end if;
    -- Nothing to do: no lock.
    if bookmark.paused is not null then
        return;
    end if;
    if not (bookmark.position < (select w.position from {schema}.event_high_water w)
            and (bookmark.next_try is null or bookmark.next_try <= clock_timestamp()))
        and not exists (select 1 from {schema}.event_parked p
                        where p.reader = event_next.reader and p.next_attempt <= clock_timestamp()) then
        return;
    end if;

    select * into bookmark from {schema}.event_reader r where r.name = reader for update skip locked;
    if not found or bookmark.paused is not null then
        return;
    end if;

    select * into next from {schema}.event_find(reader);
    if next.found_position is null then
        return;
    end if;

    select e.type into next_type from {schema}.event_store e where e.position = next.found_position;
    if not next_type = any (event_next.types) then
        raise exception 'Reader "%" is at event type "%", which this copy of the application does not handle',
            reader, next_type
            using hint = 'Normal while a new version is rolled out: a new copy handles it. If no version handles it '
                'any more, remove it from the types in event_reader.';
    end if;
    return query
        select next.from_position, e.position, e.event_id, e.record_type, e.record_id, e.order_number, e.type,
               e.payload, e.occurred_at,
               (select p.attempts from {schema}.event_parked p
                where next.was_parked and p.reader = event_next.reader and p.record_type = e.record_type
                  and p.record_id = e.record_id)
        from {schema}.event_store e where e.position = next.found_position;
end
$event_store$;

drop function {schema}.event_done(text, bigint, bigint);

-- The event is handled. Runs in the transaction that did the work. Fails if the bookmark isn't where event_next found
-- it, or if the record that was set aside has been caught up.
create function {schema}.event_done(reader text, from_position bigint, to_position bigint, record_type text,
                                    record_id text, order_number integer, was_parked boolean) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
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

-- The event failed. Runs after its work was undone. Sets the record aside and moves the bookmark past the event, both
-- or neither. "waits" are the waits before each retry: after the last one the record is stopped.
-- Returns 'parked', 'stopped', 'paused', or 'moved' if another copy has got further in the meantime.
create function {schema}.event_failed(reader text, from_position bigint, to_position bigint, record_type text,
                                      record_id text, order_number integer, attempts integer, error text,
                                      waits interval[], max_parked integer) returns text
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
    if (select count(*) from {schema}.event_parked p where p.reader = event_failed.reader) >= max_parked then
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

-- The event was cut off, for example by a lost connection or a deadlock. It is tried again after each of
-- "interrupted_waits". After the last one it counts as failed.
-- Returns 'retry' or what event_failed returns.
create function {schema}.event_interrupted(reader text, from_position bigint, to_position bigint, record_type text,
                                           record_id text, order_number integer, attempts integer, error text,
                                           waits interval[], max_parked integer, interrupted_waits interval[])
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
        return {schema}.event_failed(reader, from_position, to_position, record_type, record_id, order_number,
                                     attempts, error, waits, max_parked);
    end if;
    if bookmark.position <> event_interrupted.from_position then
        return 'moved';
    end if;
    update {schema}.event_reader r
    set trying = to_position, tries = times, next_try = clock_timestamp() + interrupted_waits[times]
    where r.name = reader;
    return 'retry';
end
$event_store$;

-- For an operator. Tries a record again from the event that failed. Returns false if it isn't set aside.
create function {schema}.event_resend(reader text, record_type text, record_id text) returns boolean
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    update {schema}.event_parked p set attempts = 0, next_attempt = clock_timestamp()
    where p.reader = event_resend.reader and p.record_type = event_resend.record_type
      and p.record_id = event_resend.record_id;
    return found;
end
$event_store$;

-- For an operator. Starts a paused reader again. Records that were resent go first, because the reader would pause
-- again if the next new event fails while there are still too many. Returns false if it isn't paused.
create function {schema}.event_resume(reader text) returns boolean
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    update {schema}.event_reader r set paused = null, trying = null, tries = 0, next_try = null, parked_first = true
    where r.name = reader and r.paused is not null;
    return found;
end
$event_store$;

-- For an operator. Stops a record until a resend, for an event that never gets as far as failing because it crashes the
-- process. Without a record: the new event that the reader is at. With a record: that one, if it is set aside already or
-- if the reader is at an event of it. Returns the event, or no row if nothing was stopped.
create function {schema}.event_set_aside(reader text, reason text, only_type text, only_id text)
    returns table (record_type text, record_id text, order_number integer, "position" bigint)
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    bookmark {schema}.event_reader;
    event    {schema}.event_store;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;
    -- Waits for the copy that is busy with it, if any.
    select * into bookmark from {schema}.event_reader r where r.name = reader for update;
    if not found then
        raise exception 'Event reader "%" is not registered', reader;
    end if;
    perform {schema}.event_forget_caught_up(bookmark);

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
        where e.position = {schema}.event_first(bookmark, (select w.position from {schema}.event_high_water w))
          and (only_id is null or (e.record_type = only_type and e.record_id = only_id));
        if not found then
            return;
        end if;
        insert into {schema}.event_parked (reader, record_type, record_id, from_order, attempts, next_attempt, error)
        values (event_set_aside.reader, event.record_type, event.record_id, event.order_number, 0, null, reason);
        update {schema}.event_reader r
        set position = event.position, trying = null, tries = 0, next_try = null
        where r.name = reader;
    end if;
    return query select event.record_type, event.record_id, event.order_number, event.position;
end
$event_store$;

-- One row for each reader, to alert on. "parked" counts all records that are set aside, "stopped" those among them
-- that wait for a resend.
create function {schema}.event_status()
    returns table (reader text, "position" bigint, high_water bigint, paused text, parked bigint, stopped bigint)
    language sql stable security definer set search_path = pg_catalog, pg_temp as
$event_store$
    select r.name, r.position, w.position, r.paused, count(p.reader),
           count(p.reader) filter (where p.next_attempt is null)
    from {schema}.event_reader r
    cross join {schema}.event_high_water w
    left join {schema}.event_parked p on p.reader = r.name
    group by r.name, w.position
    order by r.name
$event_store$;

revoke all on function {schema}.event_first({schema}.event_reader, bigint) from public;
revoke all on function {schema}.event_forget_caught_up({schema}.event_reader) from public;
revoke all on function {schema}.event_find(text) from public;
revoke all on function {schema}.event_next(text, text[]) from public;
revoke all on function {schema}.event_done(text, bigint, bigint, text, text, integer, boolean) from public;
revoke all on function {schema}.event_failed(text, bigint, bigint, text, text, integer, integer, text, interval[], integer) from public;
revoke all on function {schema}.event_interrupted(text, bigint, bigint, text, text, integer, integer, text, interval[], integer, interval[]) from public;
revoke all on function {schema}.event_resend(text, text, text) from public;
revoke all on function {schema}.event_resume(text) from public;
revoke all on function {schema}.event_set_aside(text, text, text, text) from public;
revoke all on function {schema}.event_status() from public;
