using System;
using System.Linq;
using System.Text;
using SquidLabs.Hashing;
using SquidLabs.Tentacles.Domain.Objects;

namespace SquidLabs.Tentacles.Domain.Tests;

public record PhoneNumberValue : ValueObject<Guid>
{
    // SipHash requires a 128-bit (16 byte) key
    private static readonly byte[] _keyBytes =
        [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f];

    public readonly CountryCodesEnum CountryCodeEnum;
    public readonly string? Extension;
    public readonly ulong NationalNumber;
    private readonly Guid _key = default;

    public PhoneNumberValue(CountryCodesEnum countryCodeEnum, ulong nationalNumber, string? extension)
    {
        CountryCodeEnum = countryCodeEnum;
        NationalNumber = nationalNumber;
        Extension = extension;
        Id = GetValueHashCode();
    }

    public PhoneNumberValue(CountryCodesEnum countryCodeEnum, ulong nationalNumber)
    {
        CountryCodeEnum = countryCodeEnum;
        NationalNumber = nationalNumber;
        Extension = null;
        Id = GetValueHashCode();
    }

    public override Guid GetValueHashCode()
    {
        if (_key != default) return _key;
        var bytes = new[]
        {
            NormalizedConverter.GetBytes((int)CountryCodeEnum),
            NormalizedConverter.GetBytes(NationalNumber),
            NormalizedConverter.GetBytes(Extension, Encoding.ASCII)
        }.SelectMany(b => b).ToArray();
        return new Guid(SipHash.ComputeHash128(bytes, _keyBytes));
    }


    public override string ToString()
    {
        return $"{CountryCodeEnum} {NationalNumber:(###) ###-####} {Extension}";
    }
}