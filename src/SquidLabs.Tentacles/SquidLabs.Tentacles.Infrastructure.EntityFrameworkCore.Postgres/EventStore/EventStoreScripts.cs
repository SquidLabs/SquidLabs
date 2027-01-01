using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;

/// <summary>
///     The SQL behind the event store. An application runs each script once, from a migration of its own:
///     <c>migrationBuilder.Sql(EventStoreScripts.Create("sales"));</c>
/// </summary>
public static class EventStoreScripts
{
    /// <summary>
    ///     Creates the tables, sequence and functions of an event store. The schema must exist, and the role that runs
    ///     the script owns the result.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventStore(schema)</c>.</param>
    public static string Create(string schema = "public") => Read("event-store.sql", schema);

    /// <summary>
    ///     Creates the tables and functions of event readers. Run it after <see cref="Create" />, in the same or a later
    ///     migration, as the same role.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventStore(schema)</c>.</param>
    public static string CreateReaders(string schema = "public") => Read("event-readers.sql", schema);

    /// <summary>
    ///     Lets event readers set failing records aside. Run it after <see cref="CreateReaders" />, in the same or a
    ///     later migration, as the same role. Readers need it.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventStore(schema)</c>.</param>
    public static string CreateFailures(string schema = "public") => Read("event-failures.sql", schema);

    /// <summary>
    ///     Gives event readers versions, for deploys and rollbacks. Run it after <see cref="CreateFailures" />, in the
    ///     same or a later migration, as the same role. Readers need it.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventStore(schema)</c>.</param>
    public static string CreateVersions(string schema = "public") => Read("event-versions.sql", schema);

    /// <summary>
    ///     Gives events a partition key, and event readers a bookmark for each key. Run it after
    ///     <see cref="CreateVersions" />, in the same or a later migration, as the same role. Saving events and readers
    ///     both need it, also without keys. Existing readers carry on where they were.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventStore(schema)</c>.</param>
    public static string CreatePartitions(string schema = "public") => Read("event-partitions.sql", schema);

    private static string Read(string script, string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        using var stream = typeof(EventStoreScripts).Assembly.GetManifestResourceStream(script)!;
        using var reader = new StreamReader(stream);
        var quoted = QuoteIdentifier(schema);
        return reader.ReadToEnd()
            .Replace("{schema_literal}", $"'{quoted.Replace("'", "''")}'")
            .Replace("{schema}", quoted);
    }

    /// <summary>The quoted schema of the context's event store, for use in ExecuteSqlRaw and SqlQueryRaw.</summary>
    internal static string SchemaOf(DbContext context)
    {
        var store = context.Model.FindEntityType(typeof(EventStoreEntry)) ??
                  throw new InvalidOperationException(
                      $"{context.GetType().Name} has no event store. Call modelBuilder.AddEventStore() in OnModelCreating.");
        // Braces are placeholders to the raw SQL methods.
        return QuoteIdentifier(store.GetSchema() ?? "public").Replace("{", "{{").Replace("}", "}}");
    }

    internal static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
