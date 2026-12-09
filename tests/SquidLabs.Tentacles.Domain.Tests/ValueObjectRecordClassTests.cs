using System;
using System.Linq;
using SquidLabs.Hashing;
using SquidLabs.Tentacles.Domain.Objects;
using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests.Objects;

public class ValueObjectRecordClassTests
{
    private readonly Address _a1 = new("1600 Pennsylvania Ave", null, null, "Washington", "USA", null, 20500, "D.C.");
    private readonly Address _a2 = new("1600 Pennsylvania Ave", null, null, "Washington", "USA", null, 20500, "D.C.");
    private readonly Address _a3 = new("1600 Pennsylvania Ave", null, null, "Washington", "USA", null, 20501, "D.C.");
    private readonly Address _a4 = new("1600 Pennsylvania Ave", "Suite 1", null, "Washington", "USA", null, 20500, "D.C.");

    [Fact]
    public void ValueObjectRecordClassHashesCorrectly()
    {
        Assert.NotEqual(Guid.Empty, _a1.Id);
        Assert.Equal(_a1.GetValueHashCode(), _a1.Id);
    }

    [Fact]
    public void ValueObjectSameValuesEqual()
    {
        Assert.Equal(_a1.Id, _a2.Id);
        Assert.Equal(_a1, _a2);
    }

    [Fact]
    public void ValueObjectDifferentValuesNotEqual()
    {
        Assert.NotEqual(_a1.Id, _a3.Id);
        Assert.NotEqual(_a1, _a3);
    }

    [Fact]
    public void ValueObjectOptionalValueDifferenceNotEqual()
    {
        Assert.NotEqual(_a1.Id, _a4.Id);
        Assert.NotEqual(_a1, _a4);
    }

    public record Address : ValueObject<Guid>
    {
        // SipHash requires a 128-bit (16 byte) key
        private static readonly byte[] KeyBytes =
            [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f];

        public Address(string addressLine1, string? addressLine2, string? building, string city, string countryRegion,
            string? floorLevel, int postalCode, string stateProvince)
        {
            AddressLine1 = addressLine1;
            AddressLine2 = addressLine2;
            Building = building;
            City = city;
            CountryRegion = countryRegion;
            FloorLevel = floorLevel;
            PostalCode = postalCode;
            StateProvince = stateProvince;
            Id = GetValueHashCode();
        }

        public string AddressLine1 { get; init; }
        public string? AddressLine2 { get; init; }
        public string? Building { get; init; }
        public string City { get; init; }
        public string CountryRegion { get; init; }
        public string? FloorLevel { get; init; }
        public int PostalCode { get; init; }
        public string StateProvince { get; init; }

        public override Guid GetValueHashCode() => new(SipHash.ComputeHash128(
            new[]
            {
                NormalizedConverter.GetBytes(AddressLine1), NormalizedConverter.GetBytes(AddressLine2),
                NormalizedConverter.GetBytes(Building), NormalizedConverter.GetBytes(City),
                NormalizedConverter.GetBytes(CountryRegion), NormalizedConverter.GetBytes(FloorLevel),
                NormalizedConverter.GetBytes(PostalCode), NormalizedConverter.GetBytes(StateProvince)
            }.SelectMany(b => b).ToArray(), KeyBytes));
    }
}
