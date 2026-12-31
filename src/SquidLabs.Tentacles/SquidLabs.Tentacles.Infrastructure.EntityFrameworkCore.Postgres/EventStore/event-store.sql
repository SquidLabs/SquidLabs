-- Event store, version 1. Applications copy this into their migrations, so never change it after a release:
-- add a new script instead.

-- CACHE 1 matters: with a larger cache each connection takes a block of numbers, so a low number can be
-- saved long after a higher one, and readers would miss it.
create sequence {schema}.event_store_position as bigint cache 1;

-- Event types an application has declared at startup.
create table {schema}.event_type (
    name text primary key
);

-- The last order number of each record. Its row lock puts saves for one record in line.
create table {schema}.event_record (
    record_type       text not null,
    record_id         text not null,
    last_order_number integer not null,
    primary key (record_type, record_id)
);

create table {schema}.event_store (
    position     bigint primary key,
    event_id     uuid not null unique,
    record_type  text not null,
    record_id    text not null,
    order_number integer not null,
    type         text not null,
    payload      text not null,
    occurred_at  timestamptz not null,
    unique (record_type, record_id, order_number)
);

create function {schema}.event_store_number() returns trigger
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
    insert into {schema}.event_record as r (record_type, record_id, last_order_number)
    values (new.record_type, new.record_id, 1)
    on conflict (record_type, record_id) do update set last_order_number = r.last_order_number + 1
    returning r.last_order_number into new.order_number;

    -- ON CONFLICT DO NOTHING would skip the row but keep the raised counter, and so leave a gap.
    if exists (select 1 from {schema}.event_store e where e.event_id = new.event_id) then
        raise exception 'Event % is already stored', new.event_id using errcode = 'unique_violation';
    end if;

    -- 3. The overall number. Taken before step 2, two saves could get their two numbers in opposite order.
    new.position := nextval({schema_literal} || '.event_store_position');
    return new;
end
$event_store$;

create trigger event_store_number before insert on {schema}.event_store
    for each row execute function {schema}.event_store_number();

-- Called at startup with every event type the application saves.
create function {schema}.event_declare(names text[]) returns void
    language plpgsql security definer set search_path = pg_catalog, pg_temp as
$event_store$
declare
    cache bigint;
begin
    select s.seqcache into cache from pg_sequence s
    where s.seqrelid = ({schema_literal} || '.event_store_position')::regclass;
    if cache is distinct from 1 then
        raise exception 'Sequence event_store_position must have CACHE 1, but has CACHE %', cache
            using hint = 'A larger cache loses events. Run ALTER SEQUENCE ... CACHE 1.';
    end if;

    -- In name order, so copies that start at the same time can't deadlock. Writes nothing if all are known.
    insert into {schema}.event_type (name)
    select n from (select distinct unnest(names) as n) q
    where not exists (select 1 from {schema}.event_type t where t.name = q.n)
    order by n
    on conflict do nothing;
end
$event_store$;

revoke all on function {schema}.event_store_number() from public;
revoke all on function {schema}.event_declare(text[]) from public;
