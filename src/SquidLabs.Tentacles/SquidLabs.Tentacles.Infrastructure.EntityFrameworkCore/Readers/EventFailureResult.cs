namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>What the database did with an event that wasn't handled.</summary>
public enum EventFailureResult
{
    /// <summary>It is tried again after a wait. Other new events of its partition key wait too.</summary>
    Retry,

    /// <summary>The record is set aside and tried again later. Other records carry on.</summary>
    SetAside,

    /// <summary>The record is set aside and has used up its retries. It waits for a resend.</summary>
    Stopped,

    /// <summary>Too many records are set aside: the reader is paused for this partition key, or for all of them.</summary>
    Paused,

    /// <summary>Another copy got further in the meantime, so nothing was recorded.</summary>
    Moved
}
