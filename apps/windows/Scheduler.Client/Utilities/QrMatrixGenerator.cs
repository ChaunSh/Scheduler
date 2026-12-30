using System.Text;

namespace Scheduler.Client.Utilities;

/// <summary>
/// Self-contained ISO/IEC 18004 QR Code matrix generator (Byte mode, ECC Level L, Versions 1..10)
/// with GF(256) Reed-Solomon error correction and zero external dependencies.
/// </summary>
public static class QrMatrixGenerator
{
    private sealed record VersionSpec(int Version, int DataCodewords, int EcCodewordsPerBlock, int NumBlocks, int[] AlignCenters);

    // Byte-mode Version 1..10, ECC Level L (single-group or simple multi-block specs from ISO/IEC 18004 Table 9).
    private static readonly VersionSpec[] Specs =
    [
        new(1, 19, 7, 1, []),
        new(2, 34, 10, 1, [6, 18]),
        new(3, 55, 15, 1, [6, 22]),
        new(4, 80, 20, 1, [6, 26]),
        new(5, 108, 26, 1, [6, 30]),
        new(6, 136, 18, 2, [6, 34]),
        new(7, 156, 20, 2, [6, 22, 38]),
        new(8, 194, 24, 2, [6, 24, 42]),
        new(9, 232, 30, 2, [6, 26, 46]),
        new(10, 274, 18, 4, [6, 28, 50])
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrMatrixGenerator()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) GfExp[i] = GfExp[i - 255];
    }

    public static bool[,] Encode(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var spec = Specs.FirstOrDefault(s =>
        {
            var ccBits = s.Version <= 9 ? 8 : 16;
            var totalBits = 4 + ccBits + data.Length * 8;
            return (totalBits + 7) / 8 <= s.DataCodewords;
        }) ?? throw new ArgumentException($"QR payload too long ({data.Length} bytes); max 271 bytes supported.");

        var bits = new List<bool>(spec.DataCodewords * 8);
        AppendBits(bits, 0b0100, 4); // Byte mode
        AppendBits(bits, data.Length, spec.Version <= 9 ? 8 : 16);
        foreach (var b in data) AppendBits(bits, b, 8);

        var maxBits = spec.DataCodewords * 8;
        var terminator = Math.Min(4, maxBits - bits.Count);
        for (int i = 0; i < terminator; i++) bits.Add(false);
        while (bits.Count % 8 != 0) bits.Add(false);

        var dataBytes = new List<byte>(spec.DataCodewords);
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (int j = 0; j < 8; j++) val = (byte)((val << 1) | (bits[i + j] ? 1 : 0));
            dataBytes.Add(val);
        }
        byte[] pad = [0xEC, 0x11];
        int pIdx = 0;
        while (dataBytes.Count < spec.DataCodewords) dataBytes.Add(pad[pIdx++ % 2]);

        var interleaved = BuildInterleavedCodewords(dataBytes.ToArray(), spec);

        var size = spec.Version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFinder(modules, isFunction, 0, 0);
        DrawFinder(modules, isFunction, size - 7, 0);
        DrawFinder(modules, isFunction, 0, size - 7);

        for (int i = 8; i < size - 8; i++)
        {
            SetFunc(modules, isFunction, i, 6, i % 2 == 0);
            SetFunc(modules, isFunction, 6, i, i % 2 == 0);
        }

        if (spec.AlignCenters.Length > 0)
        {
            foreach (var cy in spec.AlignCenters)
            {
                foreach (var cx in spec.AlignCenters)
                {
                    // From version 7 the middle alignment patterns cross timing lines.
                    // Skip only the three corners occupied by finders.
                    if ((cx == 6 && (cy == 6 || cy == size - 7)) ||
                        (cx == size - 7 && cy == 6)) continue;
                    DrawAlignment(modules, isFunction, cx, cy);
                }
            }
        }

        // Reserve format info + dark module.
        for (int i = 0; i < 9; i++)
        {
            if (i < size) { isFunction[8, i] = true; isFunction[i, 8] = true; }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunction[8, size - 1 - i] = true;
            isFunction[size - 1 - i, 8] = true;
        }
        SetFunc(modules, isFunction, 8, size - 8, true);

        if (spec.Version >= 7)
        {
            var verBits = ComputeVersionBits(spec.Version);
            for (int i = 0; i < 18; i++)
            {
                var bit = ((verBits >> i) & 1) != 0;
                int a = size - 11 + i % 3;
                int b = i / 3;
                SetFunc(modules, isFunction, a, b, bit);
                SetFunc(modules, isFunction, b, a, bit);
            }
        }

        // Place data bits in zig-zag columns.
        int bitIdx = 0;
        int totalDataBits = interleaved.Length * 8;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int y = upward ? size - 1 - vert : vert;
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    if (isFunction[y, x]) continue;
                    bool dark = false;
                    if (bitIdx < totalDataBits)
                    {
                        dark = ((interleaved[bitIdx / 8] >> (7 - (bitIdx % 8))) & 1) != 0;
                        bitIdx++;
                    }
                    // Mask 0: (x + y) % 2 == 0
                    if ((x + y) % 2 == 0) dark = !dark;
                    modules[y, x] = dark;
                }
            }
            upward = !upward;
        }

        // Format info for ECC L (01) + Mask 0 (000) -> 01000.
        var fmt = ComputeFormatBits(0b01, 0);
        // The matrix is indexed by row, then column. Bit 0 starts above the
        // top-left finder on column 8 and at the right edge of row 8.
        bool FormatBit(int i) => ((fmt >> i) & 1) != 0;
        for (int i = 0; i <= 5; i++) modules[i, 8] = FormatBit(i);
        modules[7, 8] = FormatBit(6);
        modules[8, 8] = FormatBit(7);
        modules[8, 7] = FormatBit(8);
        for (int i = 9; i < 15; i++) modules[8, 14 - i] = FormatBit(i);

        for (int i = 0; i < 8; i++) modules[8, size - 1 - i] = FormatBit(i);
        for (int i = 8; i < 15; i++) modules[size - 15 + i, 8] = FormatBit(i);

        return modules;
    }

    private static byte[] BuildInterleavedCodewords(byte[] data, VersionSpec spec)
    {
        var blocks = new byte[spec.NumBlocks][];
        var eccs = new byte[spec.NumBlocks][];
        var baseLen = data.Length / spec.NumBlocks;
        var extra = data.Length % spec.NumBlocks;
        var offset = 0;
        var gen = RsGenerator(spec.EcCodewordsPerBlock);

        for (int b = 0; b < spec.NumBlocks; b++)
        {
            var len = baseLen + (b >= spec.NumBlocks - extra ? 1 : 0);
            blocks[b] = new byte[len];
            Array.Copy(data, offset, blocks[b], 0, len);
            offset += len;
            eccs[b] = RsRemainder(blocks[b], gen);
        }

        var result = new List<byte>(data.Length + spec.NumBlocks * spec.EcCodewordsPerBlock);
        var maxBlockLen = blocks.Max(x => x.Length);
        for (int i = 0; i < maxBlockLen; i++)
            for (int b = 0; b < spec.NumBlocks; b++)
                if (i < blocks[b].Length) result.Add(blocks[b][i]);

        for (int i = 0; i < spec.EcCodewordsPerBlock; i++)
            for (int b = 0; b < spec.NumBlocks; b++)
                result.Add(eccs[b][i]);

        return result.ToArray();
    }

    private static byte GfMul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static byte[] RsGenerator(int degree)
    {
        var poly = new byte[degree];
        poly[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                poly[j] = GfMul(poly[j], root);
                if (j + 1 < degree) poly[j] ^= poly[j + 1];
            }
            root = GfMul(root, 2);
        }
        return poly;
    }

    private static byte[] RsRemainder(byte[] data, byte[] gen)
    {
        var rem = new byte[gen.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, rem.Length - 1);
            rem[rem.Length - 1] = 0;
            for (int i = 0; i < gen.Length; i++) rem[i] ^= GfMul(gen[i], factor);
        }
        return rem;
    }

    private static int ComputeFormatBits(int eccBits, int mask)
    {
        int data = (eccBits << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        return ((data << 10) | rem) ^ 0x5412;
    }

    private static int ComputeVersionBits(int version)
    {
        int rem = version;
        for (int i = 0; i < 12; i++) rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
        return (version << 12) | rem;
    }

    private static void DrawFinder(bool[,] m, bool[,] f, int ox, int oy)
    {
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int x = ox + dx, y = oy + dy;
                if (x < 0 || y < 0 || x >= m.GetLength(1) || y >= m.GetLength(0)) continue;
                var inBorder = dx is >= 0 and <= 6 && dy is >= 0 and <= 6;
                var dark = inBorder && (dx == 0 || dx == 6 || dy == 0 || dy == 6 || (dx is >= 2 and <= 4 && dy is >= 2 and <= 4));
                SetFunc(m, f, x, y, dark);
            }
        }
    }

    private static void DrawAlignment(bool[,] m, bool[,] f, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                SetFunc(m, f, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    private static void SetFunc(bool[,] m, bool[,] f, int x, int y, bool dark)
    {
        m[y, x] = dark;
        f[y, x] = true;
    }

    private static void AppendBits(List<bool> bits, int val, int len)
    {
        for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0);
    }
}
