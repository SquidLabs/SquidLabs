using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.Abstractions;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.Tests.DataStore;

public class MemoryCacheStoreRegistrationTest
{
    private static TestDataEntry NewEntry() =>
        new() { Id = Guid.NewGuid(), FirstName = "Gial", LastName = "Ackbar", Quote = "It's a trap!" };

    [Fact]
    public void ShouldResolveSameInstanceAsSingleton()
    {
        using var provider = new ServiceCollection()
            .AddMemoryCacheStore<Guid, TestDataEntry>()
            .BuildServiceProvider();

        var first = provider.GetRequiredService<IDataStore<Guid, TestDataEntry>>();
        var second = provider.GetRequiredService<IDataStore<Guid, TestDataEntry>>();
        var concrete = provider.GetRequiredService<MemoryCacheStore<Guid, TestDataEntry>>();

        Assert.Same(first, second);
        Assert.Same(first, concrete);
    }

    [Fact]
    public async Task ShouldShareDataAcrossResolutions()
    {
        using var provider = new ServiceCollection()
            .AddMemoryCacheStore<Guid, TestDataEntry>()
            .BuildServiceProvider();
        var entry = NewEntry();

        await provider.GetRequiredService<IDataStore<Guid, TestDataEntry>>().WriteAsync(entry.Id, entry);
        var copy = await provider.GetRequiredService<IDataStore<Guid, TestDataEntry>>().ReadAsync(entry.Id);

        Assert.NotNull(copy);
        Assert.Equal(entry.Id, copy.Id);
    }

    [Fact]
    public void ShouldApplyConfigureCallbackOnce()
    {
        var calls = 0;
        using var provider = new ServiceCollection()
            .AddMemoryCacheStore<Guid, TestDataEntry>(o =>
            {
                calls++;
                o.SizeLimit = 1024;
            })
            .BuildServiceProvider();

        provider.GetRequiredService<IDataStore<Guid, TestDataEntry>>();
        provider.GetRequiredService<IDataStore<Guid, TestDataEntry>>();

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SeparateInstancesShouldNotShareOrClearEachOthersData()
    {
        using var a = new MemoryCacheStore<Guid, TestDataEntry>(new MemoryCacheOptionsOfTDataEntry<TestDataEntry>());
        var entry = NewEntry();
        await a.WriteAsync(entry.Id, entry);

        // Previously the cache was static, so constructing a second store wiped the first store's data.
        using var b = new MemoryCacheStore<Guid, TestDataEntry>(new MemoryCacheOptionsOfTDataEntry<TestDataEntry>());

        Assert.NotNull(await a.ReadAsync(entry.Id));
        Assert.Null(await b.ReadAsync(entry.Id));
    }
}
