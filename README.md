SquidLabs - Tentacles
===========
Tentacles and its supporting libraries are an application framework for .NET available under the Apache License Version 2. The framework is opinionated, but it is flexible enough to allow you to pick and choose components relevant to your solution.

Targets .NET 10.

## DDD and CQRS core

The core follows a "DDD with light CQRS" style: commands load an aggregate through EF Core, change it and save it with its domain events in one transaction; queries read read models directly and never load aggregates.

Requests go through a mediator in the style of MassTransit's request client: `IRequestClient<TRequest>.GetResponse<T>()` sends to an `IRequestHandler<TRequest>`, which answers with `context.RespondAsync(...)`. Pipeline steps (`IRequestPipeline<TRequest>`) run around the handler like middleware. The first transport is in memory (`InjectionRequestClient`, resolved from DI); the message context (message, request, correlation and conversation ids, addresses, timeouts) is kept so a broker transport can be added behind the same interfaces later. Handlers can also be injected and called directly through `ICommandHandler`/`IQueryHandler`.

| Package | What it gives you |
| --- | --- |
| `SquidLabs.Tentacles.Domain` | `Specification<T>` (the specification pattern: expression-tree filters with And/Or/Not, includes, ordering, paging, `IsSatisfiedBy`), `Entity<TId>`, `AggregateRoot<TId>` (domain events + `Version`), `ValueObject` records with no identity, `DomainEvent` (UUIDv7 ids), `[DomainEventName]`, `Result`/`Error`. Ships the analyzers below. |
| `SquidLabs.Tentacles.Domain.Analyzers` | SL001: value objects must be records. SL002: value object properties must be structs, enums, strings or other value objects. |
| `SquidLabs.Tentacles.Application` | The mediator: `IRequest`, `IRequestClient<T>` with an in-memory `InjectionRequestClient`, `IRequestHandler<T>`, `IRequestPipeline<T>`, `RequestTimeout`. `ICommand`/`ICommand<T>`/`IQuery<T>` (which are requests), `ICommandHandler`/`IQueryHandler`, `IRepository<TAggregate,TId>`, `ISearchRepository<TAggregate,TId>` (list, first, count and any by specification), `IUnitOfWork`, `ConcurrencyConflictException`, and `AddHandlersFromAssemblies` for DI. |
| `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore` | `EfUnitOfWork`, `EfRepository` base (implements `ISearchRepository`), `query.Apply(specification)` for any `IQueryable` including read models, a SaveChanges interceptor that writes domain events to an outbox table and bumps aggregate versions in the same transaction, `ApplyAggregateConventions()` and `AddOutbox()` for the model. |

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
- **Outbox.** Events are written to the outbox in the same SaveChanges as the aggregate and cleared from the aggregate only after the save succeeds. On failure, nothing reaches the outbox and the events stay on the aggregate. Dispatching outbox rows to handlers is up to the host for now.
- **Specifications and jsonb.** Specifications are expression trees, so EF Core translates them to SQL. With Npgsql, filters, ordering and paging on owned types mapped with `ToJson()` run in Postgres as jsonb operators (`->`, `#>>`, `@>`). For example `Where(s => s.Attributes.Tags.Contains(tag))` becomes `(s.attributes -> 'Tags') @> to_jsonb(@tag)`. A change inside a jsonb document also bumps the aggregate's version.
- **Event names.** Give events a stable `[DomainEventName("context.event.v1")]` so renaming a class doesn't break stored events. Without it the full type name is used.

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
