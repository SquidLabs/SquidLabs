# Release notes

## 1.0 (beta)

### Event log for Postgres

New package `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres`. It stores domain events numbered per record and across the whole log. It is opt-in: without `AddEventLog` nothing changes. See [Event log](README.md#event-log-postgres).

**New database objects.** An application that uses the event log adds `EventLogScripts.Create(schema)` to a migration of its own. The script creates, in that schema:

| Object | What it is |
| --- | --- |
| table `event_log` | The events, with their numbers |
| table `event_record` | The last order number of each record |
| table `event_type` | The event types that were declared at startup |
| sequence `event_log_position` | The overall numbers. Must keep `CACHE 1` |
| function `event_log_number()` | The trigger that numbers each event |
| function `event_declare(text[])` | Called at startup |

**Event readers.** `AddEventReader` handles the log's events in order, each in one transaction with its own database work. An application that uses them also adds `EventLogScripts.CreateReaders(schema)` to a migration. See [Event readers](README.md#event-readers). That script creates:

| Object | What it is |
| --- | --- |
| table `event_reader` | The bookmark of each reader |
| table `event_high_water` | One row: the number below which nothing can still appear |
| table `event_skip` | The gaps that readers passed, for looking into problems |
| index `event_log_type_position` | On `event_log`, to find a reader's next event |
| function `event_advance()` | Moves the high water mark |
| function `event_register(text, boolean, text[])` | Adds a reader at startup |
| function `event_next(text, text[])` | A reader's next event |
| function `event_done(text, bigint, bigint)` | Moves a reader's bookmark |

**Also changed**

- `EventId` of `DomainEvent` and `IntegrationEvent` now always increases within a process. Before, events created in the same millisecond sorted at random.
- New `[RecordName]` attribute, `EventIdGenerator` and `IEventLog`.
- `JsonEventSerializer.Register` and `EventHandlerRegistration.InvokeAsync` are now public.
- The outbox interceptor's shared part is now the base class `DomainEventInterceptor<TRecord>`. The outbox itself works as before.
