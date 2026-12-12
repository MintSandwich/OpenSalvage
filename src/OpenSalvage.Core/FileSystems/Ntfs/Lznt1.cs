// M2 - LZNT1 decompression (NTFS compressed files). Pure function, no allocations.
using System.Buffers.Binary;

namespace OpenSalvage.Core.FileSystems.Ntfs;

public static class Lznt1
{
    private const int ChunkSize = 4096;

    /// <summary>Decompresses a sequence of LZNT1 chunks. Returns the number of bytes written to <paramref name="output"/>.
    /// Stops (returning what was produced so far) at a zero chunk header, at the end of input/output, or at corrupt data.</summary>
    public static int Decompress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int ip = 0, op = 0;
        while (ip + 2 <= input.Length)
        {
            ushort h = BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(ip));
            if (h == 0) break;
            ip += 2;
            int dataLen = (h & 0x0FFF) + 1;
            int chunkEnd = ip + dataLen;
            if (chunkEnd > input.Length) chunkEnd = input.Length;   // truncated input: use what is there

            if ((h & 0x8000) == 0)
            {
                // stored (uncompressed) chunk
                int n = chunkEnd - ip;
                int room = output.Length - op;
                if (n > room)
                {
                    input.Slice(ip, room).CopyTo(output.Slice(op));
                    return op + room;
                }
                input.Slice(ip, n).CopyTo(output.Slice(op));
                op += n;
                ip = chunkEnd;
                continue;
            }

            int chunkStart = op;
            while (ip < chunkEnd)
            {
                byte flags = input[ip++];
                for (int bit = 0; bit < 8 && ip < chunkEnd; bit++)
                {
                    int pos = op - chunkStart;
                    if ((flags & (1 << bit)) == 0)
                    {
                        if (op >= output.Length || pos >= ChunkSize) return op;
                        output[op++] = input[ip++];
                    }
                    else
                    {
                        if (ip + 2 > chunkEnd || pos < 1) return op;
                        int t = BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(ip));
                        ip += 2;
                        int lengthMask = 0x0FFF, offsetShift = 12;
                        for (int i = pos - 1; i >= 0x10; i >>= 1) { lengthMask >>= 1; offsetShift--; }
                        int length = (t & lengthMask) + 3;
                        int back = (t >> offsetShift) + 1;
                        if (back > pos) return op;
                        if (pos + length > ChunkSize) return op;     // would overflow the 4 KiB window: corrupt
                        if (op + length > output.Length)
                        {
                            int fit = output.Length - op;
                            for (int k = 0; k < fit; k++) { output[op] = output[op - back]; op++; }
                            return op;
                        }
                        for (int k = 0; k < length; k++) { output[op] = output[op - back]; op++; }
                    }
                }
            }
        }
        return op;
    }
}
