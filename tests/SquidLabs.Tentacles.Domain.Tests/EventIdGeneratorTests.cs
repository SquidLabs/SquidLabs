using System.Collections.Concurrent;
using SquidLabs.Tentacles.Domain.Events;
using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests;

public sealed class EventIdGeneratorTests
{
    private sealed record Happened : DomainEvent;

    [Fact]
    public void Ids_always_increase_even_within_one_millisecond()
    {
        // Far more than fit in one millisecond's counter, so this also covers the counter running over.
        var ids = Enumerable.Range(0, 100_000).Select(_ => EventIdGenerator.Next()).ToList();

        for (var i = 1; i < ids.Count; i++) Assert.True(ids[i].CompareTo(ids[i - 1]) > 0, $"Id {i} went backwards");
        // Postgres compares uuids byte by byte, which is the order of the text.
        Assert.Equal(ids.Select(i => i.ToString()), ids.Select(i => i.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Ids_increase_on_every_thread_and_never_repeat()
    {
        var all = new ConcurrentBag<Guid>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            var last = Guid.Empty;
            for (var i = 0; i < 20_000; i++)
            {
                var id = EventIdGenerator.Next();
                Assert.True(id.CompareTo(last) > 0);
                all.Add(last = id);
            }
        })));

        Assert.Equal(160_000, all.Distinct().Count());
    }

    [Fact]
    public void Ids_are_version_7_with_the_current_time()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var id = EventIdGenerator.Next();
        var bytes = id.ToByteArray(bigEndian: true);
        var milliseconds = Convert.ToInt64(Convert.ToHexString(bytes[..6]), 16);

        Assert.Equal(7, id.Version);
        Assert.Equal(0b10, bytes[8] >> 6);
        // Other tests may have pushed the generator a little ahead of the clock.
        Assert.InRange(milliseconds, before, before + 1000);
    }

    [Fact]
    public void Domain_events_get_increasing_ids()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => new Happened().EventId).ToList();

        Assert.Equal(ids.Order(), ids);
    }
}
