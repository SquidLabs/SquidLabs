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

**Partition keys.** `EventStoreScripts.CreatePartitions(schema)` goes in a migration after `CreateVersions`. Saving events needs it too, not only readers. With `EventDeclarations.PartitionBy`, a reader has a bookmark for each partition key, so a backlog in one key doesn't hold up the others. Without it, events are handled in one queue as before. See [Partition keys](README.md#partition-keys).

- Run the script and deploy the new version together. Older copies can still save events after it, but their readers stop with errors, before any handler runs, until they are replaced.
- Readers continue where they were, and records that are set aside or paused stay so.
- The script adds a column and an index to `event_store`. Saves wait while the index is built.
- `event_next` is now `event_take`, and several functions have other parameters, so grant the permissions in the README again if the application logs in as another role than the owner.
- `ResumeEventReaderAsync` and `SetAsideCurrentEventAsync` have an optional partition key before the cancellation token. New: `GetEventReaderKeyStatusAsync`, `HandleKeysAtOnce` and `MaxSetAsideInTotal`.
- `MaxSetAside` now counts for each key. An application that set it above 10,000 also has to raise `MaxSetAsideInTotal`.

**Event readers.** `AddEventReader` handles the store's events in order, each in one transaction with its own database work. An application that uses them also adds `EventStoreScripts.CreateReaders(schema)` to a migration. See [Event readers](README.md#event-readers). Together, that script, `CreateFailures`, `CreateVersions` and `CreatePartitions` create:

| Object | What it is |
| --- | --- |
| table `event_reader` | The readers, and how far each has looked for events |
| table `event_reader_key` | The bookmark of each partition key that a reader has something to do for |
| table `event_high_water` | One row: the number below which nothing can still appear |
| table `event_skip` | The gaps that readers passed, for looking into problems |
| indexes `event_store_type_position`, `event_store_key_type_position` | On `event_store`, to find new keys and a key's next event |
| function `event_advance()` | Moves the high water mark |
| function `event_register(text, integer, boolean, text[])` | Adds a reader at startup |
| function `event_take(text, integer)` | A reader's next event |
| function `event_done(...)` | Marks an event as handled |
| table `event_parked` | The records that are set aside, for each reader |
| functions `event_failed(...)`, `event_interrupted(...)` | Record what went wrong with an event |
| functions `event_resend`, `event_resume`, `event_set_aside` | For an operator |
| function `event_status()` | How each reader is doing, to alert on |
| function `event_key_status(text)` | The same for each partition key of a reader that has something to do |
| table `event_reader_version` | The event types that each version of a reader handles |
| table `event_copy` | Which copies of the application run which versions |
| function `event_set_version(text, integer)` | For an operator, to roll a reader back |
| functions `event_copy_seen`, `event_copy_gone` | A copy says that it runs, and that it stops |
| functions `event_run_version`, `event_first`, `event_find`, `event_forget_caught_up`, `event_find_keys`, `event_key_rest`, `event_version_lock` | Used by the others |

**Also changed**

- `EventId` of `DomainEvent` and `IntegrationEvent` now always increases within a process. Before, events created in the same millisecond sorted at random.
- New `[RecordName]` attribute, `EventIdGenerator` and `IEventStore`.
- `JsonEventSerializer.Register` and `EventHandlerRegistration.InvokeAsync` are now public.
- The outbox interceptor's shared part is now the base class `DomainEventInterceptor<TRecord>`. The outbox itself works as before.
