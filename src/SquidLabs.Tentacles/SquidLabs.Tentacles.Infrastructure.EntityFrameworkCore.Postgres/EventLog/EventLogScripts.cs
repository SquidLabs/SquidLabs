using Microsoft.EntityFrameworkCore;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventLog;

/// <summary>
///     The SQL behind the event log. An application runs each script once, from a migration of its own:
///     <c>migrationBuilder.Sql(EventLogScripts.Create("sales"));</c>
/// </summary>
public static class EventLogScripts
{
    /// <summary>
    ///     Creates the tables, sequence and functions of an event log. The schema must exist, and the role that runs
    ///     the script owns the result.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventLog(schema)</c>.</param>
    public static string Create(string schema = "public") => Read("event-log.sql", schema);

    /// <summary>
    ///     Creates the tables and functions of event readers. Run it after <see cref="Create" />, in the same or a later
    ///     migration, as the same role.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventLog(schema)</c>.</param>
    public static string CreateReaders(string schema = "public") => Read("event-readers.sql", schema);

    /// <summary>
    ///     Lets event readers set failing records aside. Run it after <see cref="CreateReaders" />, in the same or a
    ///     later migration, as the same role. Readers need it.
    /// </summary>
    /// <param name="schema">The same schema as in <c>modelBuilder.AddEventLog(schema)</c>.</param>
    public static string CreateFailures(string schema = "public") => Read("event-failures.sql", schema);

    private static string Read(string script, string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        using var stream = typeof(EventLogScripts).Assembly.GetManifestResourceStream(script)!;
        using var reader = new StreamReader(stream);
        var quoted = QuoteIdentifier(schema);
        return reader.ReadToEnd()
            .Replace("{schema_literal}", $"'{quoted.Replace("'", "''")}'")
            .Replace("{schema}", quoted);
    }

    /// <summary>The quoted schema of the context's event log, for use in ExecuteSqlRaw and SqlQueryRaw.</summary>
    internal static string SchemaOf(DbContext context)
    {
        var log = context.Model.FindEntityType(typeof(EventLogEntry)) ??
                  throw new InvalidOperationException(
                      $"{context.GetType().Name} has no event log. Call modelBuilder.AddEventLog() in OnModelCreating.");
        // Braces are placeholders to the raw SQL methods.
        return QuoteIdentifier(log.GetSchema() ?? "public").Replace("{", "{{").Replace("}", "}}");
    }

    internal static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
