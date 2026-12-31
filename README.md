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
| `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore` | `EfUnitOfWork`, `EfRepository` base (implements `ISearchRepository`), `query.Apply(specification)` for any `IQueryable` including read models, a SaveChanges interceptor that writes domain events to an outbox table and bumps aggregate versions in the same transaction, `ApplyAggregateConventions()`, `AddOutbox()` and `AddInbox()` for the model, and an outbox dispatcher (`AddOutboxDispatcher<TContext>()`) that delivers events to handlers with retries and duplicate protection. |
| `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres` | An event log for Postgres: `AddEventLog()` keeps domain events and numbers them per record and across the whole log. Optional, and separate from the outbox. |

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

### Event log (Postgres)

The outbox delivers events, but a handler can't tell in which order one record's events happened. The event log in `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres` keeps every event and gives it two numbers: `order_number` (1, 2, 3 for one record, with none missing) and `position` (across the whole log, where a save that was undone leaves a gap). A database trigger hands them out, so they are right for every writer, plain SQL included.

It is opt-in, and the outbox works as before. This version stores and numbers events; it doesn't deliver them yet.

```csharp
// Services. Declare every event type that is saved to this log.
services.AddEventLog<SalesDbContext>(SalesEvents.Declare);
services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(cs).UseEventLog(sp));

public static class SalesEvents
{
    public static void Declare(EventDeclarations events) => events.Add<OrderPlaced>().Add<OrderShipped>();
}

// In SalesDbContext.OnModelCreating. The schema is the model's default schema unless you pass one.
modelBuilder.AddEventLog("sales");
modelBuilder.ApplyAggregateConventions();

// In a migration of your own. The table is left out of generated migrations.
migrationBuilder.EnsureSchema("sales");
migrationBuilder.Sql(EventLogScripts.Create("sales"));
```

Events that an aggregate raises are stored when it is saved. To write one without loading the aggregate, inject `IEventLog`:

```csharp
eventLog.Append<Order>(orderId, new OrderNoteChanged(note));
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
  grant insert on sales.event_log to app;
  grant execute on function sales.event_declare(text[]) to app;
  ```

- **Create events where you raise them.** EF Core inserts events in id order, and ids increase in the order events are created. If an aggregate raises them in another order, the save fails rather than storing them wrongly. Aggregates also need their id before the save, so it can't come from an identity column.
- **Deletes.** Events raised by an aggregate that is deleted in the same save aren't stored, as with the outbox.
- **Saves for one record wait for each other** from their first event until they commit. Two saves that write events for the same two records in opposite order can deadlock; Postgres then cancels one, and it has to be tried again.
- **Leave the sequence at `CACHE 1`.** With a larger cache, a low number can be saved long after a higher one and readers would miss it. Startup fails if it was changed.
- **Several logs.** Each DbContext can have its own log in its own schema. Pass a `serviceKey` to `AddEventLog` and inject `[FromKeyedServices(key)] IEventLog`.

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
