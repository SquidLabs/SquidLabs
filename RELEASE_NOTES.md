# Release notes

## 1.0 (beta)

### Event store for Postgres

New package `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres`. It stores domain events numbered per record and across the whole store. It is opt-in: without `AddEventStore` nothing changes. See [Event store](README.md#event-store-postgres).

**Renamed from "event log".** 1.0.26-beta and 1.0.28-beta called it that. Every type and method with `EventLog` in its name now has `EventStore` instead, such as `AddEventStore`, `UseEventStore`, `IEventStore` and `EventStoreScripts`. In the database, `event_log`, `event_log_position`, `event_log_type_position` and `event_log_number()` became `event_store` and so on.

The scripts were changed in place, so a database that ran the old ones has to start again. Only renaming the calls in your code isn't enough: the application would start, and then fail when it saves an event. Remove the script calls from the old migration and add a new one that drops the old objects and then runs the scripts. **This deletes the stored events and the readers' bookmarks.**

```sql
drop table if exists sales.event_log, sales.event_record, sales.event_type,
    sales.event_reader, sales.event_high_water, sales.event_skip;
drop sequence if exists sales.event_log_position;
drop function if exists sales.event_log_number(), sales.event_declare(text[]), sales.event_advance(),
    sales.event_register(text, boolean, text[]), sales.event_next(text, text[]),
    sales.event_done(text, bigint, bigint);
```

**General code moved to the EF Core package.** Compared with those two betas, the types for declaring and saving events and for running readers are now in `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore`. Nothing changes for an application that only uses that package. The namespaces, after `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore`:

| Namespace | What is there |
| --- | --- |
| `.DependencyInjection` | `UseEventStore`, `AddEventReader`, `ConfigureEventReaders`, `AddEventReaderStep` |
| `.EventStore` | `EventDeclarations`, `EventStoreEntry`, `EventStoreStartup` and the new `IEventStoreDatabase` |
| `.Readers` | `EventReaderStart`, `EventReaderOptions`, `EventReaderProcessor`, `IEventReaderStep`, `StoredEvent` |
| `.Postgres` | `AddEventStore`, for the services and the model |
| `.Postgres.EventStore` | `EventStoreScripts` |
| `.Postgres.Readers` | The methods on the DbContext for watching and repairing readers |

**New database objects.** An application that uses the event store adds `EventStoreScripts.Create(schema)` to a migration of its own. The script creates, in that schema:

| Object | What it is |
| --- | --- |
| table `event_store` | The events, with their numbers |
| table `event_record` | The last order number of each record |
| table `event_type` | The event types that were declared at startup |
| sequence `event_store_position` | The overall numbers. Must keep `CACHE 1` |
| function `event_store_number()` | The trigger that numbers each event |
| function `event_declare(text[])` | Called at startup |

**Failing events.** `EventStoreScripts.CreateFailures(schema)` goes in a migration after `CreateReaders`; readers need it. A failing record is set aside and tried again while other records carry on. The script replaces `event_next` and `event_done`, so if the application logs in as another role than the owner, grant the permissions on them again. It also needs `event_failed`, `event_interrupted` and `event_status`. The README has [the whole list](README.md#event-readers).

**Reader versions.** `EventStoreScripts.CreateVersions(schema)` goes in a migration after `CreateFailures`; readers need it. A reader that starts or stops handling an event type needs a higher version, and older copies then get no more events for it. The script replaces `event_register`, `event_next`, `event_done`, `event_failed`, `event_interrupted` and `event_status`, so grant the permissions in the README again if the application logs in as another role than the owner. See [Versions and rolling back](README.md#event-readers).

**Event readers.** `AddEventReader` handles the store's events in order, each in one transaction with its own database work. An application that uses them also adds `EventStoreScripts.CreateReaders(schema)` to a migration. See [Event readers](README.md#event-readers). Together, that script, `CreateFailures` and `CreateVersions` create:

| Object | What it is |
| --- | --- |
| table `event_reader` | The bookmark of each reader |
| table `event_high_water` | One row: the number below which nothing can still appear |
| table `event_skip` | The gaps that readers passed, for looking into problems |
| index `event_store_type_position` | On `event_store`, to find a reader's next event |
| function `event_advance()` | Moves the high water mark |
| function `event_register(text, integer, boolean, text[])` | Adds a reader at startup |
| function `event_next(text, integer)` | A reader's next event |
| function `event_done(...)` | Marks an event as handled |
| table `event_parked` | The records that are set aside, for each reader |
| functions `event_failed(...)`, `event_interrupted(...)` | Record what went wrong with an event |
| functions `event_resend`, `event_resume`, `event_set_aside` | For an operator |
| function `event_status()` | How each reader is doing, to alert on |
| table `event_reader_version` | The event types that each version of a reader handles |
| table `event_copy` | Which copies of the application run which versions |
| function `event_set_version(text, integer)` | For an operator, to roll a reader back |
| functions `event_copy_seen`, `event_copy_gone` | A copy says that it runs, and that it stops |
| functions `event_run_version`, `event_first`, `event_find`, `event_forget_caught_up` | Used by the others |

**Also changed**

- `EventId` of `DomainEvent` and `IntegrationEvent` now always increases within a process. Before, events created in the same millisecond sorted at random.
- New `[RecordName]` attribute, `EventIdGenerator` and `IEventStore`.
- `JsonEventSerializer.Register` and `EventHandlerRegistration.InvokeAsync` are now public.
- The outbox interceptor's shared part is now the base class `DomainEventInterceptor<TRecord>`. The outbox itself works as before.
