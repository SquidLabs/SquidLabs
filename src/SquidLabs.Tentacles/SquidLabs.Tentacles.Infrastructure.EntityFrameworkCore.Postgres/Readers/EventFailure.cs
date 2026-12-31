using System.Data.Common;
using System.Text;
using Npgsql;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>What the database did with an event that wasn't handled.</summary>
public enum EventFailureResult
{
    /// <summary>It is tried again after a wait. The reader's other new events wait too.</summary>
    Retry,

    /// <summary>The record is set aside and tried again later. Other records carry on.</summary>
    SetAside,

    /// <summary>The record is set aside and has used up its retries. It waits for a resend.</summary>
    Stopped,

    /// <summary>Too many records are set aside: the reader is paused.</summary>
    Paused,

    /// <summary>Another copy got further in the meantime, so nothing was recorded.</summary>
    Moved
}

internal static class EventFailure
{
    /// <summary>
    ///     Whether the event was cut off by something that has nothing to do with it: a lost connection, a time limit of
    ///     Postgres, a deadlock.
    /// </summary>
    public static bool IsInterruption(Exception exception, DbConnection connection)
    {
        if (connection.State != System.Data.ConnectionState.Open) return true;
        for (var e = exception; e is not null; e = e.InnerException)
            switch (e)
            {
                case PostgresException p:
                    return p.IsTransient || p.SqlState is
                        PostgresErrorCodes.QueryCanceled or
                        "25P03" or // idle_in_transaction_session_timeout
                        "25P04" or // transaction_timeout
                        PostgresErrorCodes.LockNotAvailable or
                        PostgresErrorCodes.DeadlockDetected or
                        PostgresErrorCodes.SerializationFailure or
                        PostgresErrorCodes.AdminShutdown;
                case NpgsqlException:
                    // Not an answer from the server: the connection failed or a command took too long.
                    return true;
            }

        return false;
    }

    public static string Describe(Exception exception)
    {
        var inner = exception.GetBaseException();
        var text = ReferenceEquals(inner, exception)
            ? $"{exception.GetType().Name}: {exception.Message}"
            : $"{exception.GetType().Name}: {exception.Message} {inner.GetType().Name}: {inner.Message}";
        // Postgres text can't hold a zero character.
        text = text.Replace("\0", "");
        if (text.Length > 2000) text = text[..2000];
        // Half a character, from the cut or from the message itself, can't be sent. This replaces it.
        return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
    }
}
