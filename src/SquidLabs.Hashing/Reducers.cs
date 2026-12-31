namespace SquidLabs.Hashing;

public static class Reducers
{
    public static byte[] ReduceBytesToSize(this byte[] bytes, int size)
    {
        var output = new byte[size];

        // Shorter input is zero-padded; copying `size` bytes from it would throw.
        Buffer.BlockCopy(bytes, 0, output, 0, Math.Min(size, bytes.Length));

        if (bytes.Length <= size) return output;

        for (var i = size; i < bytes.Length; i++)
            output[i % size] ^= bytes[i];

        return output;
    }
}