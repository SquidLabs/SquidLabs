using Microsoft.Extensions.Caching.Memory;
using SquidLabs.Tentacles.Infrastructure.Abstractions;

namespace SquidLabs.Tentacles.Infrastructure;

/// <summary>
///     In-memory <see cref="IDataStore{TIdentifier,TDataEntry}" /> backed by <see cref="MemoryCache" />.
///     Each instance owns its own cache, so register it as a singleton
///     (see <see cref="MemoryCacheStoreServiceCollectionExtensions.AddMemoryCacheStore{TIdentifier,TDataEntry}" />)
///     to share data across the application.
/// </summary>
/// <typeparam name="TIdentifier"></typeparam>
/// <typeparam name="TDataEntry"></typeparam>
public sealed class MemoryCacheStore<TIdentifier, TDataEntry> : IDataStore<TIdentifier, TDataEntry>, IDisposable
    where TDataEntry : IDataEntry
    where TIdentifier : notnull
{
    private readonly MemoryCache _cache;

    /// <summary>
    /// </summary>
    /// <param name="options"></param>
    public MemoryCacheStore(MemoryCacheOptionsOfTDataEntry<TDataEntry> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _cache = new MemoryCache(options);
    }

    /// <summary>
    /// </summary>
    /// <param name="id"></param>
    /// <param name="content"></param>
    /// <param name="cancellationToken"></param>
    public async Task WriteAsync(TIdentifier id, TDataEntry content,
        CancellationToken cancellationToken = default)
    {
        await Task.Run(() => { _cache.Set(id, content); }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// </summary>
    /// <param name="id"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<TDataEntry?> ReadAsync(TIdentifier id,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => _cache.Get<TDataEntry>(id), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// </summary>
    /// <param name="id"></param>
    /// <param name="content"></param>
    /// <param name="cancellationToken"></param>
    public async Task UpdateAsync(TIdentifier id, TDataEntry content,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(id, content, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// </summary>
    /// <param name="id"></param>
    /// <param name="cancellationToken"></param>
    public async Task DeleteAsync(TIdentifier id,
        CancellationToken cancellationToken = default)
    {
        await Task.Run(() => _cache.Remove(id), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _cache.Dispose();
    }
}
