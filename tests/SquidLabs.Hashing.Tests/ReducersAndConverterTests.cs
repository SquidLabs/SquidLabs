using System;
using System.Text;
using SquidLabs.Hashing;
using Xunit;

namespace Hashing.Tests;

public class ReducersAndConverterTests
{
    [Fact]
    public void Longer_input_is_folded_into_the_output_with_xor()
    {
        byte[] input = [0x01, 0x02, 0x10, 0x20, 0xFF];

        // index 2 folds into 0, index 3 into 1, index 4 into 0 again.
        Assert.Equal(new byte[] { 0x01 ^ 0x10 ^ 0xFF, 0x02 ^ 0x20 }, input.ReduceBytesToSize(2));
    }

    [Fact]
    public void Input_of_the_target_size_is_copied_unchanged()
    {
        byte[] input = [9, 8, 7];

        var output = input.ReduceBytesToSize(3);

        Assert.Equal(input, output);
        Assert.NotSame(input, output);
    }

    [Fact]
    public void Shorter_input_is_zero_padded()
    {
        Assert.Equal(new byte[] { 5, 6, 0, 0 }, new byte[] { 5, 6 }.ReduceBytesToSize(4));
    }

    // Only proves the UTC conversion on a machine whose zone is not UTC (CI and containers usually are UTC);
    // there a Local DateTime has the same clock time as the UTC one. The kind bits are checked everywhere.
    [Fact]
    public void The_same_instant_gives_the_same_bytes_whatever_its_kind()
    {
        var utc = new DateTime(2026, 12, 7, 21, 0, 0, DateTimeKind.Utc);

        Assert.Equal(NormalizedConverter.GetBytes(utc), NormalizedConverter.GetBytes(utc.ToLocalTime()));
        Assert.NotEqual(NormalizedConverter.GetBytes(utc), NormalizedConverter.GetBytes(utc.AddTicks(1)));
    }

    [Fact]
    public void Numbers_are_written_little_endian()
    {
        Assert.Equal(new byte[] { 0x04, 0x03, 0x02, 0x01 }, NormalizedConverter.GetBytes(0x01020304));
        Assert.Equal(new byte[] { 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01 },
            NormalizedConverter.GetBytes(0x0102030405060708L));
        Assert.Equal(new byte[] { 0xFF, 0, 0, 0, 0, 0, 0, 0x80 }, NormalizedConverter.GetBytes(0x80000000000000FFUL));
    }

    [Fact]
    public void Strings_use_the_given_encoding_and_null_gives_no_bytes()
    {
        Assert.Empty(NormalizedConverter.GetBytes((string?)null));
        Assert.Equal(new byte[] { 0x63, 0x00, 0xE9, 0x00 }, NormalizedConverter.GetBytes("cé", Encoding.Unicode));
        Assert.Equal(Encoding.UTF8.GetBytes("https://example.com/a"),
            NormalizedConverter.GetBytes(new Uri("https://example.com/a")));
    }
}
