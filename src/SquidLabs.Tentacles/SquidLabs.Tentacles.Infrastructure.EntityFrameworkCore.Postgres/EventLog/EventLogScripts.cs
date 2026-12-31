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
    public static string Create(string schema = "public")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        using var stream = typeof(EventLogScripts).Assembly.GetManifestResourceStream("event-log.sql")!;
        using var reader = new StreamReader(stream);
        var quoted = QuoteIdentifier(schema);
        return reader.ReadToEnd()
            .Replace("{schema_literal}", $"'{quoted.Replace("'", "''")}'")
            .Replace("{schema}", quoted);
    }

    internal static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
