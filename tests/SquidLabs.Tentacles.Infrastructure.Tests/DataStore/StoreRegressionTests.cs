using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.Tests.DataStore;

public class StoreRegressionTests
{
    [Fact]
    public async Task Two_memory_stores_keep_their_own_entries()
    {
        var first = new MemoryCacheStore<Guid, TestDataEntry>(new MemoryCacheOptionsOfTDataEntry<TestDataEntry>());
        var entry = new TestDataEntry { Id = Guid.NewGuid(), FirstName = "Gial", LastName = "Ackbar", Quote = "Trap" };
        await first.WriteAsync(entry.Id, entry);

        // A second store of the same type must not replace the first one's cache.
        var second = new MemoryCacheStore<Guid, TestDataEntry>(new MemoryCacheOptionsOfTDataEntry<TestDataEntry>());

        Assert.Same(entry, await first.ReadAsync(entry.Id));
        Assert.Null(await second.ReadAsync(entry.Id));
    }

    [Fact]
    public async Task Local_file_store_delete_completes_and_removes_the_file()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "x");

        await new LocalFileStore<TestFileEntry>().DeleteAsync(path).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Local_file_store_write_appends_and_update_replaces()
    {
        var source = Path.GetTempFileName();
        var target = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(source, "abc");
            var store = new LocalFileStore<TestFileEntry>();

            await store.WriteAsync(target, new TestFileEntry(source));
            await store.WriteAsync(target, new TestFileEntry(source));
            Assert.Equal("abcabc", await File.ReadAllTextAsync(target));

            await store.UpdateAsync(target, new TestFileEntry(source));
            Assert.Equal("abc", await File.ReadAllTextAsync(target));
        }
        finally
        {
            File.Delete(source);
            File.Delete(target);
        }
    }
}
