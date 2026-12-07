SquidLabs - Tentacles
===========
Tentacles and its supporting libraries are an application framework for .NET available under the Apache License Version 2. The framework is opinionated, but it is flexible enough to allow you to pick and choose components relevant to your solution.

Targets .NET 10.

## DDD and CQRS core

The core follows a "DDD with light CQRS" style: commands load an aggregate through EF Core, change it and save it with its domain events in one transaction; queries read read models directly and never load aggregates. There is no mediator.

| Package | What it gives you |
| --- | --- |
| `SquidLabs.Tentacles.Domain` | `Entity<TId>`, `AggregateRoot<TId>` (domain events + `Version`), `ValueObject` records with no identity, `DomainEvent` (UUIDv7 ids), `[DomainEventName]`, `Result`/`Error`. Ships the analyzers below. |
| `SquidLabs.Tentacles.Domain.Analyzers` | SL001: value objects must be records. SL002: value object properties must be structs, enums, strings or other value objects. |
| `SquidLabs.Tentacles.Application` | `ICommand`/`ICommand<T>`/`IQuery<T>`, `ICommandHandler`/`IQueryHandler`, `IRepository<TAggregate,TId>`, `IUnitOfWork`, `ConcurrencyConflictException`, and `AddHandlersFromAssemblies` for DI. |
| `SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore` | `EfUnitOfWork`, `EfRepository` base, a SaveChanges interceptor that writes domain events to an outbox table and bumps aggregate versions in the same transaction, `ApplyAggregateConventions()` and `AddOutbox()` for the model. |

### Wiring it up

```csharp
services.AddTentaclesOutbox(typeof(Style).Assembly);              // event serializer + interceptor
services.AddDbContext<ProductDbContext>((sp, o) => o.UseNpgsql(cs).UseTentacles(sp));
services.AddUnitOfWork<ProductDbContext>();
services.AddScoped<IRepository<Style, StyleId>, StyleRepository>();
services.AddHandlersFromAssemblyContaining<RenameStyleHandler>(); // all command and query handlers

// In ProductDbContext.OnModelCreating, after configuring the entities:
modelBuilder.AddOutbox();                 // table "outbox_event" by default
modelBuilder.ApplyAggregateConventions(); // Version is a concurrency token, DomainEvents is ignored
```

### Rules worth knowing

- **Optimistic concurrency.** Every aggregate has an integer `Version`. The interceptor increments it when the root row changes or the aggregate raised an event, and EF Core rejects a save whose version is stale. `IUnitOfWork.SaveChangesAsync` turns that into `ConcurrencyConflictException`. An aggregate method that changes only child rows should raise an event so the root's version still moves.
- **Outbox.** Events are written to the outbox in the same SaveChanges as the aggregate and cleared from the aggregate only after the save succeeds. On failure, nothing reaches the outbox and the events stay on the aggregate. Dispatching outbox rows to handlers is up to the host for now.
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
