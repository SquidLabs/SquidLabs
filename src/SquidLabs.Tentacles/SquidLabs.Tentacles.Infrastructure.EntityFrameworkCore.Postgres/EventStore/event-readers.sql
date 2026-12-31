-- Event readers, version 1. Needs event-store.sql. Applications copy this into their migrations, so never change
-- it after a release: add a new script instead.

-- One row: the number below which nothing can still appear. All readers share it.
create table {schema}.event_high_water (
    only_row  boolean primary key default true check (only_row),
    position  bigint not null default 0,
    -- A gap that is waiting: the last number handed out when it was seen, and a transaction number taken after
    -- that. Every save that could fill the gap has a lower transaction number.
    gap_last  bigint,
    gap_xid   xid8,
    gap_since timestamptz
);
insert into {schema}.event_high_water default values;

-- Gaps that were passed, for looking into problems: numbers after "after_position" up to "to_position".
create table {schema}.event_skip (
    after_position bigint not null,
    to_position    bigint not null,
    skipped_at     timestamptz not null default clock_timestamp()
);

-- The bookmark of each reader. Its row lock decides which copy of the application handles the next event.
create table {schema}.event_reader (
    name      text primary key,
    position  bigint not null,
    -- Every event type that a copy of the application has registered for this reader.
    types     text[] not null,
    -- For a reader that started "from now": the last number handed out by then, and the numbers up to there that
    -- weren't saved yet. Of the events up to now_last, it only gets those.
    now_last  bigint not null default 0,
    now_open  bigint[] not null default '{}'
);

-- Finds the next event of a type without reading all the events in between.
create index event_store_type_position on {schema}.event_store (type, position);

-- Moves the high water mark as far as is safe and returns it.
create function {schema}.event_advance() returns bigint
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    last_number bigint;
    mark        {schema}.event_high_water;
    this_xid    xid8;
    reached     bigint;
begin
    -- With an earlier transaction number, a save could look finished that isn't.
    if pg_current_xact_id_if_assigned() is not null then
        raise exception 'event_advance must run in a transaction that has not written anything';
    end if;
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from event_advance';
    end if;

    -- 1. The last number handed out. This must come before the transaction number in step 2.
    select case when s.is_called then s.last_value else 0 end into last_number
    from {schema}.event_store_position s;

    select * into mark from {schema}.event_high_water;
    if last_number <= mark.position then
        return mark.position;
    end if;
    -- Still waiting at the same gap: nothing to do, so no lock and no transaction number.
    if mark.gap_xid is not null and mark.gap_last > mark.position
        and pg_snapshot_xmin(pg_current_snapshot()) < mark.gap_xid
        and mark.gap_xid < pg_snapshot_xmax(pg_current_snapshot())
        and not exists (select 1 from {schema}.event_store e where e.position = mark.position + 1) then
        return mark.position;
    end if;

    -- 2. A transaction number. Every save that holds a number up to last_number has a lower one.
    this_xid := pg_current_xact_id();

    select * into mark from {schema}.event_high_water for update skip locked;
    if not found then
        -- Another copy is moving it.
        return (select w.position from {schema}.event_high_water w);
    end if;

    -- A number from the future: the database was restored on another server. Note the gap again.
    if mark.gap_xid >= pg_snapshot_xmax(pg_current_snapshot()) then
        mark.gap_xid := null;
    end if;

    -- The noted gap is over once every transaction that could fill it has ended.
    if mark.gap_xid is not null and pg_snapshot_xmin(pg_current_snapshot()) >= mark.gap_xid then
        if mark.gap_last > mark.position then
            insert into {schema}.event_skip (after_position, to_position) values (mark.position, mark.gap_last);
            mark.position := mark.gap_last;
        end if;
        mark.gap_xid := null;
    end if;

    -- Saved numbers that follow on without a gap are safe at once.
    select max(q.position) into reached
    from (select e.position, row_number() over (order by e.position) as n
          from (select l.position from {schema}.event_store l
                where l.position > mark.position order by l.position limit 1000) e) q
    where q.position = mark.position + q.n;
    mark.position := coalesce(reached, mark.position);

    if mark.position < last_number and (mark.gap_xid is null or mark.gap_last <= mark.position) then
        mark.gap_last := last_number;
        mark.gap_xid := this_xid;
        mark.gap_since := clock_timestamp();
    end if;
    if mark.gap_xid is null or mark.gap_last <= mark.position then
        mark.gap_last := null;
        mark.gap_xid := null;
        mark.gap_since := null;
    end if;

    update {schema}.event_high_water w
    set position = mark.position, gap_last = mark.gap_last, gap_xid = mark.gap_xid, gap_since = mark.gap_since;
    return mark.position;
end
$event_store$;

-- Adds a reader if it is new, and adds the event types it doesn't know yet. It never removes a type: during an
-- update, copies of the old version still run, and one of them could move the bookmark past an event that only the
-- new version handles.
create function {schema}.event_register(reader text, from_beginning boolean, types text[]) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    mark        bigint;
    last_number bigint := 0;
    still_open  bigint[] := '{}';
begin
    update {schema}.event_reader r
    set types = (select array_agg(distinct t order by t) from unnest(r.types || event_register.types) t)
    where r.name = reader and not r.types @> event_register.types;
    if found or exists (select 1 from {schema}.event_reader r where r.name = reader) then
        return;
    end if;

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
    values (reader, mark, event_register.types, last_number, still_open)
    -- Another copy was first. Add our types to its.
    on conflict (name) do update
    set types = (select array_agg(distinct t order by t) from unnest(event_reader.types || excluded.types) t);
end
$event_store$;

-- The reader's next event. "types" are the ones the caller handles. Locks the bookmark until the caller's
-- transaction ends, and leaves it where it is: event_done moves it. No row: nothing to do, or another copy is busy
-- with this reader.
create function {schema}.event_next(reader text, types text[])
    returns table (from_position bigint, "position" bigint, event_id uuid, record_type text, record_id text,
                   order_number integer, type text, payload text, occurred_at timestamptz)
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
#variable_conflict use_column
declare
    mark      bigint;
    bookmark  {schema}.event_reader;
    next      bigint;
    next_type text;
begin
    if row_security_active({schema_literal} || '.event_store') then
        raise exception 'Row-level security would hide events from reader "%"', reader;
    end if;

    select w.position into mark from {schema}.event_high_water w;
    select * into bookmark from {schema}.event_reader r where r.name = reader;
    if not found then
        raise exception 'Event reader "%" is not registered', reader;
    end if;
    if bookmark.position >= mark then
        return;
    end if;

    select * into bookmark from {schema}.event_reader r where r.name = reader for update skip locked;
    if not found then
        return;
    end if;

    if bookmark.position < bookmark.now_last then
        select min(e.position) into next from {schema}.event_store e
        where e.position = any (bookmark.now_open) and e.position > bookmark.position and e.position <= mark
          and e.type = any (bookmark.types);
    end if;
    if next is null then
        select min(q.position) into next
        from unnest(bookmark.types) t
        cross join lateral (
            select e.position from {schema}.event_store e
            where e.type = t and e.position > greatest(bookmark.position, bookmark.now_last) and e.position <= mark
            order by e.position limit 1) q;
    end if;

    if next is null then
        -- Only events of other types: no need to look at them again.
        if bookmark.position < mark then
            update {schema}.event_reader r set position = mark where r.name = reader;
        end if;
        return;
    end if;

    select e.type into next_type from {schema}.event_store e where e.position = next;
    if not next_type = any (event_next.types) then
        raise exception 'Reader "%" is at event type "%", which this copy of the application does not handle',
            reader, next_type
            using hint = 'Normal while a new version is rolled out: a new copy handles it. If no version handles it '
                'any more, remove it from the types in event_reader.';
    end if;
    return query
        select bookmark.position, e.position, e.event_id, e.record_type, e.record_id, e.order_number, e.type,
               e.payload, e.occurred_at
        from {schema}.event_store e where e.position = next;
end
$event_store$;

-- Moves the bookmark, in the transaction that did the work. Fails if it isn't where event_next found it.
create function {schema}.event_done(reader text, from_position bigint, to_position bigint) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
begin
    update {schema}.event_reader r set position = to_position
    where r.name = reader and r.position = from_position and to_position > from_position;
    if not found then
        raise exception 'The bookmark of event reader "%" has moved', reader using errcode = 'serialization_failure';
    end if;
end
$event_store$;

revoke all on function {schema}.event_advance() from public;
revoke all on function {schema}.event_register(text, boolean, text[]) from public;
revoke all on function {schema}.event_next(text, text[]) from public;
revoke all on function {schema}.event_done(text, bigint, bigint) from public;
