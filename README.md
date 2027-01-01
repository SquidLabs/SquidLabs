SquidLabs - Tentacles
===========
Tentacles and its supporting libraries are an application framework for .NET available under the Apache License Version 2. The framework is opinionated, but it is flexible enough to allow you to pick and choose components relevant to your solution.

Targets .NET 10.

## DDD and CQRS core

The core follows a "DDD with light CQRS" style: commands load an aggregate through EF Core, change it and save it with its domain events in one transaction; queries read read models directly and never load aggregates.

Requests go through a mediator in the style of MassTransit's request client: `IRequestClient<TRequest>.GetResponse<T>()` sends to an `IRequestHandler<TRequest>`, which answers with `context.RespondAsync(...)`. Pipeline steps (`IRequestPipeline<TRequest>`) run around the handler like middleware. The first transport is in memory (`InjectionRequestClient`, resolved from DI); the message context (message, request, correlation and conversation ids, addresses, timeouts) is kept so a broker transport can be added behind the same interfaces later. Handlers can also be injected and called directly through `ICommandHandler`/`IQueryHandler`.

| Package | What it gives you |
| --- | --- |
| `SquidLabs.Tentacles.Domain` | `Specification<T>` (the specification pattern: expression-tree filters with And/Or/Not, includes, ordering, paging, `IsSatisfiedBy`), `Entity<TId>`, `AggregateRoot<TId>` (domain events + `Version`), `ValueObject` records with no identity, `DomainEvent` (UUIDv7 ids), `[EventName]`, `Result`/`Error`. Ships the analyzers below. |
| `SquidLabs.Tentacles.Domain.Analyzers` | SL001: value objects must be records. SL002: value object properties must be structs, enums, strings or other value objects. |
| `SquidLabs.Tentacles.Application` | The mediator: `IRequest`, `IRequestClient<T>` with an in-memory `InjectionRequestClient`, `IRequestHandler<T>`, `IRequestPipeline<T>`, `RequestTimeout`. `ICommand`/`ICommand<T>`/`IQuery<T>` (which are requests), `ICommandHandler`/`IQueryHandler`, `IRepository<TAggregate,TId>`, `ISearchRepository<TAggregate,TId>` (list, first, count and any by specification), `IUnitOfWork`, `ConcurrencyConflictException`, and `AddHandlersFromAssemblies` for DI. Events: `IEventHandler<TEvent>`, `IIntegrationEvent`/`IntegrationEvent` (public events other domains may depend on) and `IEventPublisher`. |
| `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore` | `EfUnitOfWork`, `EfRepository` base (implements `ISearchRepository`), `query.Apply(specification)` for any `IQueryable` including read models, a SaveChanges interceptor that writes domain events to an outbox table and bumps aggregate versions in the same transaction, `ApplyAggregateConventions()`, `AddOutbox()` and `AddInbox()` for the model, and an outbox dispatcher (`AddOutboxDispatcher<TContext>()`) that delivers events to handlers with retries and duplicate protection. Also the general part of the [event store](#event-store-postgres), which needs a database's package. |
| `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres` | The event store on Postgres, the only database it supports today: `AddEventStore()`, the SQL scripts, and the methods for watching and repairing readers. It keeps domain events and numbers them per record and across the whole store. Optional, and separate from the outbox. |

### Wiring it up

```csharp
services.AddTentaclesOutbox(typeof(Style).Assembly);              // event serializer + interceptor
services.AddDbContext<ProductDbContext>((sp, o) => o.UseNpgsql(cs).UseTentacles(sp));
services.AddUnitOfWork<ProductDbContext>();
services.AddScoped<IRepository<Style, StyleId>, StyleRepository>();
services.AddHandlersFromAssemblyContaining<RenameStyleHandler>(); // all request, command and query handlers
services.AddRequestClient();                                      // in-memory mediator
services.AddRequestPipeline(typeof(LoggingPipeline<>));           // runs around every request

// In an endpoint:
var response = await client.GetResponse<StyleDto, StyleNotFound>(new GetStyle(id), ct);

// In ProductDbContext.OnModelCreating, after configuring the entities:
modelBuilder.AddOutbox();                 // table "outbox_event" by default
modelBuilder.ApplyAggregateConventions(); // Version is a concurrency token, DomainEvents is ignored
```

### Rules worth knowing

- **Optimistic concurrency.** Every aggregate has an integer `Version`. The interceptor increments it when the root row changes or the aggregate raised an event, and EF Core rejects a save whose version is stale. `IUnitOfWork.SaveChangesAsync` turns that into `ConcurrencyConflictException`. An aggregate method that changes only child rows should raise an event so the root's version still moves.
- **Outbox.** Events are written to the outbox in the same SaveChanges as the aggregate and cleared from the aggregate only after the save succeeds. On failure, nothing reaches the outbox and the events stay on the aggregate.
- **Domain events vs integration events.** Domain events (`DomainEvent`) are internal to one bounded context and may change with its model. Integration events (`IntegrationEvent`) are the public contract other contexts depend on: version them in the name (`[EventName("catalog.material-price-changed.v1")]`) and keep them small. A handler of a domain event usually translates it into an integration event with `IEventPublisher.Publish(...)`, which writes it to the same outbox in the same transaction.
- **Specifications and jsonb.** Specifications are expression trees, so EF Core translates them to SQL. With Npgsql, filters, ordering and paging on owned types mapped with `ToJson()` run in Postgres as jsonb operators (`->`, `#>>`, `@>`). For example `Where(s => s.Attributes.Tags.Contains(tag))` becomes `(s.attributes -> 'Tags') @> to_jsonb(@tag)`. A change inside a jsonb document also bumps the aggregate's version.
- **Event names.** Give events a stable `[EventName("context.event.v1")]` so renaming a class doesn't break stored events. Without it the full type name is used.

### Delivering events

`AddOutboxDispatcher<TContext>()` runs a background service that reads `TContext`'s outbox and calls every `IEventHandler<TEvent>` registered for the event. It wakes as soon as a save in the same process writes to the outbox and otherwise polls (every second by default).

```csharp
services.AddTentaclesOutbox(typeof(Material).Assembly, typeof(MaterialPriceChangedV1).Assembly);
services.AddEventPublisher<CatalogDbContext>();                       // IEventPublisher writes to Catalog's outbox
services.AddEventHandlers<CatalogDbContext>(typeof(PublishMaterialPrice).Assembly);
services.AddEventHandlers<CostingDbContext>(typeof(CopyMaterialPrice).Assembly);
services.AddOutboxDispatcher<CatalogDbContext>(o => o.MaxAttempts = 10);

// Each context that handles events keeps its own inbox, in its own schema:
modelBuilder.AddInbox(); // table "inbox_event"
```

- **At least once.** A crash between a handler's work and marking the message done means it runs again. `AddEventHandlers<TContext>` gives each handler an inbox in `TContext`: the dispatcher records (event id, handler) in the same transaction as the handler's changes and skips events it already handled. The dispatcher calls `SaveChangesAsync` on that context after the handler returns, so handlers just change data. Handlers that only call outside systems can use `AddEventHandlersWithoutInbox` and must be safe to repeat.
- **Each handler on its own.** Every handler gets its own scope and transaction. If one fails, the message is retried later (exponential backoff, up to `MaxAttempts`, then marked failed with the error kept on the row); handlers that already succeeded are skipped by their inbox.
- **Several instances.** Rows are claimed with a lease (`LockedBy`, `LockedUntil`), so two dispatchers never deliver the same message at once, and a crashed instance's rows are picked up when its lease runs out.
- **Clean-up.** Processed outbox rows are deleted after `ProcessedRetention` (7 days) and inbox rows after `InboxRetention` (30 days).

### Event store (Postgres)

The outbox delivers events, but a handler can't tell in which order one record's events happened. The event store in `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres` keeps every event and gives it two numbers: `order_number` (1, 2, 3 for one record, with none missing) and `position` (across the whole store, where a save that was undone leaves a gap). A database trigger hands them out, so they are right for every writer, plain SQL included.

Here, an event store keeps every event, in order, but a record's own table stays the source of truth. Using it doesn't mean event sourcing.

Postgres is the only database supported today. Saving events and running the readers is general code in `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore`; everything that is specific to Postgres is in the Postgres package. The general code reaches the database through `IEventStoreDatabase`, which will probably change when a second database is added.

It is opt-in, and the outbox works as before. [Event readers](#event-readers) handle the events in order.

```csharp
// General.
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;   // UseEventStore, AddEventReader
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;            // EventDeclarations
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;               // EventReaderStart, IEventReaderStep
// Postgres.
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;              // AddEventStore
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;   // EventStoreScripts
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;      // Watching and repairing readers

// Services. Declare every event type that is saved to this store.
services.AddEventStore<SalesDbContext>(SalesEvents.Declare);
services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(cs).UseEventStore(sp));

public static class SalesEvents
{
    public static void Declare(EventDeclarations events) => events.Add<OrderPlaced>().Add<OrderShipped>();
}

// In SalesDbContext.OnModelCreating. The schema is the model's default schema unless you pass one.
modelBuilder.AddEventStore("sales");
modelBuilder.ApplyAggregateConventions();

// In a migration of your own. The table is left out of generated migrations.
migrationBuilder.EnsureSchema("sales");
migrationBuilder.Sql(EventStoreScripts.Create("sales"));
migrationBuilder.Sql(EventStoreScripts.CreateReaders("sales"));
migrationBuilder.Sql(EventStoreScripts.CreateFailures("sales"));
migrationBuilder.Sql(EventStoreScripts.CreateVersions("sales"));
migrationBuilder.Sql(EventStoreScripts.CreatePartitions("sales"));
```

All five scripts are needed, in this order, also without readers or partition keys.

Events that an aggregate raises are stored when it is saved. To write one without loading the aggregate, inject `IEventStore`:

```csharp
eventStore.Append<Order>(orderId, new OrderNoteChanged(note));
await unitOfWork.SaveChangesAsync(ct);
```

- **Declare events at startup.** The host declares them before any other hosted service starts, so run migrations before `app.Run()`. Saving an event that isn't declared fails, and the error names it. To find a forgotten one in your build instead, add a unit test:

  ```csharp
  var events = new EventDeclarations();
  SalesEvents.Declare(events);
  Assert.Empty(events.FindUndeclared(typeof(OrderPlaced).Assembly));
  ```

- **Fixed names.** Stored events are kept, so each type needs an `[EventName]`. Give an aggregate a `[RecordName("order")]` too: otherwise its class name is stored, and renaming the class starts its numbers again at 1.
- **Permissions.** The role that runs the migration owns the tables. If the application logs in as another role, it only needs this:

  ```sql
  grant usage on schema sales to app;
  grant insert on sales.event_store to app;
  grant execute on function sales.event_declare(text[]) to app;
  ```

- **Create events where you raise them.** EF Core inserts events in id order, and ids increase in the order events are created. If an aggregate raises them in another order, the save fails rather than storing them wrongly. Aggregates also need their id before the save, so it can't come from an identity column.
- **Deletes.** Events raised by an aggregate that is deleted in the same save aren't stored, as with the outbox.
- **Saves for one record wait for each other** from their first event until they commit. Two saves that write events for the same two records in opposite order can deadlock; Postgres then cancels one, and it has to be tried again.
- **Leave the sequence at `CACHE 1`.** With a larger cache, a low number can be saved long after a higher one and readers would miss it. Startup fails if it was changed.
- **Several stores.** Each DbContext can have its own store in its own schema. Pass a `serviceKey` to `AddEventStore` and inject `[FromKeyedServices(key)] IEventStore`.

#### Event readers

An event reader handles the store's events in order: one at a time, or one at a time for each [partition key](#partition-keys). Its bookmark is saved in the same transaction as the handlers' work, so the database work of each event happens once. Every copy of the application can run the same readers: only one copy at a time handles the events of a key, and if it dies, Postgres undoes its work and another copy does it.

```csharp
services.AddEventReader<SalesDbContext>("order-totals", EventReaderStart.Beginning, r => r
    .Handle<OrderTotals>());          // Any class that implements IEventHandler<T>, for one or more events.
```

Handlers inject the same DbContext and can leave saving to the reader.

If a handler fails, its work is undone and the event's record is **set aside**: that record's later events wait, for this reader only, while other records and other readers carry on. The record is tried again by itself, after 2 s, 10 s, 30 s, 2 min, 5 min, 15 min, 30 min, 1 h and 2 h, and continues in order once it works. After the last try it is stopped until someone resends it.

An event that is cut off by something else, such as a lost connection, a deadlock or a time limit in Postgres, is first tried again a few times. The fifth time, its record is set aside too. Until then, the other new events of its partition key wait, and other keys carry on.

- **The name is the bookmark.** A reader with a new name starts at the beginning of the store, or with `EventReaderStart.Now` at the events saved from then on. "Now" includes the events of a save that is still open.
- **Versions.** When a reader starts or stops handling an event type, raise its version: `AddEventReader(name, start, configure, version: 2)`. Otherwise the application doesn't start. From the moment the first copy with the new version starts, older copies get no more events for that reader, so an old copy never skips an event that only the new one knows. A new event type is handled from the bookmark on; for the older events, use a new reader name. A start with a newer version waits for the events that older copies are handling, and until then other readers whose version changed too can stand still.
- **Rolling back.** Do this in order:
  1. Stop every copy with the newer version. Wait until `Copies` in `GetEventReaderStatusAsync()` is 0 for the readers whose version changed: it counts the copies with the current version, which is still the newer one. A copy that crashed counts for up to 90 seconds.
  2. Set the older version, for each of those readers: `db.SetEventReaderVersionAsync("order-totals", 1)`. Until then, the older copies do nothing for them. Afterwards `NewerCopies` must be 0.

  A copy with the newer version that starts afterwards makes its version the current one again. After the rollback, a record that gets to an event only a newer version handles waits, and other records carry on. `Waiting` counts those records. They continue in order once that version is back. If the newer version had stopped handling an event type, the older one doesn't get the events of that type that were passed in the meantime. If it never comes back, deploy a still newer version that handles what you need; records that wait for a type it doesn't handle carry on past it.
- **Not through the outbox too.** If a DbContext uses both the outbox and the event store, its domain events go to both. A handler that is registered for the same event in a reader and with `AddEventHandlers` would do its work twice, so the application then refuses to start.
- **Watch the readers.** Alert when `db.GetEventReaderStatusAsync()` shows records that are stopped, a reader that is paused, a reader with paused keys (`PausedKeys`), a reader that no running copy has the current version of (`Copies` is 0), or a reader whose bookmark stays below the high water mark. `db.GetEventReaderKeyStatusAsync(reader)` shows which partition keys are behind, and how old their next event is. The table `event_parked` has the last error of each record that is set aside.
- **Repairing.** These are extension methods on the DbContext, for an operator page or a console. Commit right after each one: until then, new events of all keys may have to wait.

  | Method | What it does |
  | --- | --- |
  | `ResendEventsAsync(reader, recordType, recordId)` | Tries a record again from the event that failed. Its waiting events take turns with new ones |
  | `ResumeEventReaderAsync(reader)` | Starts a paused reader again, with all its keys. With a `partitionKey`, only that key; that does nothing while the whole reader is paused. A key pauses at a failure when 1,000 of its failed records are already set aside (`MaxSetAside`), and the whole reader at 10,000 over all keys (`MaxSetAsideInTotal`). Resend those first: they go before new events, and the pause comes back if a new event fails while there are still too many. Only the failure of a new event pauses it, not that of a record that was resent or waited for another version |
  | `SetAsideCurrentEventAsync(reader, reason, partitionKey)` | Sets aside the new event that the key is at. Leave the key out for events without one. For an event that crashes the process, which never gets as far as failing. The last thing the reader logs before the crash, at debug level, is which event it starts, with its key |
  | `SetEventReaderVersionAsync(reader, version)` | Rolls a reader back, or forward again. See "Rolling back" above |
  | `StopRecordAsync(reader, recordType, recordId, reason)` | The same for a record that is set aside already and crashes the process when it is tried again |

- **Time limit.** The handlers of one event get 30 seconds (`HandlerTimeout`). Then their cancellation token is cancelled and the event has failed. A handler that ignores its token can't be stopped, so pass it on.
- **Set a limit for frozen copies.** A copy that freezes, or loses its network, keeps its reader locked until Postgres ends its transaction. By default Postgres never does. Set `idle_in_transaction_session_timeout` to longer than `HandlerTimeout`, or the application doesn't start. Set it either in the connection string or for the role:

  ```
  Host=...;Options=-c idle_in_transaction_session_timeout=60000
  ```
  ```sql
  alter role app set idle_in_transaction_session_timeout = '60s';
  ```

- **Send email and call other services through a queue.** They can't be undone with the transaction, so an event that is tried again would repeat them. Let the handler write a row to a queue table, or to the outbox, and send it from there.
- **Prepare the scope with a step.** `services.AddEventReaderStep<SalesDbContext, SetCustomer>()` runs an `IEventReaderStep` in the transaction, after the event is read and before the handlers and their DbContext are created. Use it for a database setting, or for a scoped service that the DbContext needs.
- **Long transactions.** An undone save leaves a gap in the numbers. Readers wait at a gap until every transaction that was open when it was seen has ended, in any database on the server. A transaction that writes and stays open for an hour can hold up events for that long. The same goes for a prepared transaction that is never committed.
- **Row-level security.** The functions run as the owner of the tables, which row-level security normally doesn't apply to. If it would hide events, for example after `force row level security`, readers stop with an error instead of missing events.
- **Permissions.** An application that logs in as another role than the owner also needs:

  ```sql
  grant execute on function sales.event_advance(), sales.event_register(text, integer, boolean, text[]),
      sales.event_take(text, integer),
      sales.event_done(text, integer, bigint, bigint, text, text, integer, boolean, text),
      sales.event_failed(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, integer, text),
      sales.event_interrupted(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, integer, text, interval[]),
      sales.event_copy_seen(uuid, text[], integer[]), sales.event_copy_gone(uuid),
      sales.event_status(), sales.event_key_status(text) to app;
  -- Only for a login that repairs readers:
  grant execute on function sales.event_resend(text, text, text), sales.event_resume(text, text),
      sales.event_set_aside(text, text, text, text, text), sales.event_set_version(text, integer) to app;
  ```

- **Settings.** `services.ConfigureEventReaders<SalesDbContext>(o => o.PollInterval = ...)`. An idle reader looks for events once a second. The waits, the time limit and the number of records before a pause are there too.

#### Partition keys

Without partition keys, a reader is one queue: while it works through a large import, every other new event waits behind it. With a partition key, such as the customer or the warehouse an event belongs to, a reader has a bookmark for each key. It takes turns between the keys that have something to do, so a backlog in one key doesn't hold up the others.

```csharp
public static void Declare(EventDeclarations events) => events
    .Add<OrderPlaced>().Add<OrderShipped>()
    .PartitionBy(domainEvent => (domainEvent as ICustomerEvent)?.CustomerId.ToString());

services.AddEventReader<SalesDbContext>("order-totals", EventReaderStart.Beginning, r => r
    .Handle<OrderTotals>()
    .HandleKeysAtOnce(4));            // In each copy of the application. The default is 1.
```

- **Order.** Events with the same key are handled one at a time, in order. Events with different keys have no order between them, even when one copy handles one key at a time. A handler that needs events of two keys in order can't rely on it.
- **Handlers run at the same time.** As soon as events have different keys and there are two copies, or `HandleKeysAtOnce` is above 1, two handlers of the same reader can run at once. If they change the same row, such as a grand total, they wait for each other. Let them update it with `set total = total + ...`, not by reading it first.
- **No key** (`null` or an empty text) works like a key of its own, so an application that doesn't use `PartitionBy` has one queue as before.
- **A record keeps its key.** Its events have to stay in order, so saving an event with another key than the record's earlier events fails.
- **New keys need no setup.** Readers find them by themselves. A busy reader looks for new events four times a second and an idle one once every `PollInterval`, so an event of a quiet key waits for that and then for its turn. A key without anything to do takes no space and no time.
- **Failures stay in their key.** So does a pause for too many failed records. See the table under Repairing.
- **One key doesn't get faster.** `HandleKeysAtOnce` helps when many keys have something to do. Each one uses a database connection while it is busy.
- **Save large imports in small transactions**, for example of 1,000 events. Readers can't go past a save that is still open, whatever the key.
- **Set the key with a trigger**, if the database knows it better than the application. A `before insert` trigger on `event_store` can fill `partition_key`. Its name has to sort before `event_store_number`, because Postgres runs triggers in the order of their names.
- **Choose before the first event.** Stored events keep the key they were saved with. To give existing events a key, stop the application when all readers are level and nothing is set aside, and update `partition_key` in both `event_store` and `event_record`.

## Other components

These predate the DDD/CQRS core and are kept as they were, retargeted to .NET 10.

#### Presentation
- [ ] React .Net + Api
- [ ] Asp.net Core MVC
- [ ] Service
- [ ] Console
- [ ] gRpc

#### Domain
- [x] Domain Objects (aggregate,entity,value)
- [x] Domain Object Unit Tests
- [ ] Domain Events
- [ ] Specification
- [x] DataStore and ClientFactory
- [x] EventStore
- [x] FileStore
#### Application
- [x] Repository
- [x] Repository Unit Tests
- [ ] Mapper for Repository domain types to DataStore
- [ ] Mapper tests
- [ ] ISearchableRepository (translate a specification into a datastore search)
- [ ] DataStore and ClientFactory
- [ ] CQRS (DI, gRpc, Rabbit?) Throttling?
#### Infrastructure
- [x] DataStore and ClientFactory
- [x] DataStore basic unit tests memory cache
- [x] DataStore basic unit tests file
- [ ] ClientFactory basic unit tests? memcache options? fileoptions?
- [x] DataStore Integration Tests
- [ ] DataStore Dependency Injection Tests
- [ ] ISearchable DataStore
- [ ] Domain Event Messaging  Infrastructure
