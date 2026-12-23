using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ClipBridge.Tests;

/// <summary>
/// Independent QR Model 2 decoder used only by tests to verify the offline encoder.
/// Supports Byte mode, error correction level M, versions 1..20.
/// </summary>
public static class QrTestDecoder
{
    private static readonly int[] TotalCodewords =
    {
        0, 26, 44, 70, 100, 134, 172, 196, 242, 292, 346,
        404, 466, 532, 581, 655, 733, 815, 901, 991, 1085,
    };

    private static readonly int[] EccPerBlockM =
    {
        0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26,
        30, 22, 22, 24, 24, 28, 28, 26, 26, 26,
    };

    private static readonly int[] NumBlocksM =
    {
        0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5,
        5, 8, 9, 9, 10, 10, 11, 13, 14, 16,
    };

    private static readonly int[][] Align =
    {
        Array.Empty<int>(), Array.Empty<int>(),
        new[] { 6, 18 }, new[] { 6, 22 }, new[] { 6, 26 }, new[] { 6, 30 }, new[] { 6, 34 },
        new[] { 6, 22, 38 }, new[] { 6, 24, 42 }, new[] { 6, 26, 46 }, new[] { 6, 28, 50 },
        new[] { 6, 30, 54 }, new[] { 6, 32, 58 }, new[] { 6, 34, 62 }, new[] { 6, 26, 46, 66 },
        new[] { 6, 26, 48, 70 }, new[] { 6, 26, 50, 74 }, new[] { 6, 30, 54, 78 },
        new[] { 6, 30, 56, 82 }, new[] { 6, 30, 58, 86 }, new[] { 6, 34, 62, 90 },
    };

    public static string Decode(bool[,] modules)
    {
        var size = modules.GetLength(0);
        if (size < 21 || size > 97 || (size - 17) % 4 != 0) throw new InvalidDataException("bad QR size");
        var version = (size - 17) / 4;
        if (version < 1 || version > 20) throw new InvalidDataException("unsupported QR version");

        // Read and validate both format info copies.
        var fmt1 = ReadFormat(modules, size, second: false);
        var fmt2 = ReadFormat(modules, size, second: true);
        if (fmt1 != fmt2) throw new InvalidDataException($"format copies differ: {fmt1:X} vs {fmt2:X}");
        var raw = fmt1 ^ 0x5412;
        var data = raw >> 10;
        var rem = raw & 0x3FF;
        if (FormatRemainder(data) != rem) throw new InvalidDataException("format BCH invalid");
        var ecl = data >> 3;
        if (ecl != 0) throw new InvalidDataException("test decoder supports level M only");
        var mask = data & 7;

        var function = BuildFunctionMap(version, size);
        if (version >= 7) VerifyVersionBits(modules, version, size);

        var codewordCount = TotalCodewords[version];
        var bits = new List<bool>(codewordCount * 8);
        var right = size - 1;
        var upward = true;
        while (right >= 1)
        {
            if (right == 6) right = 5;
            for (var vert = 0; vert < size; vert++)
            {
                var y = upward ? size - 1 - vert : vert;
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    if (function[y, x]) continue;
                    var dark = modules[y, x];
                    if (MaskBit(mask, x, y)) dark = !dark;
                    bits.Add(dark);
                }
            }
            upward = !upward;
            right -= 2;
        }
        if (bits.Count < codewordCount * 8) throw new InvalidDataException("not enough data bits");

        var codewords = new int[codewordCount];
        for (var i = 0; i < codewordCount; i++)
        {
            var v = 0;
            for (var j = 0; j < 8; j++) if (bits[i * 8 + j]) v |= 1 << (7 - j);
            codewords[i] = v;
        }

        var blocks = NumBlocksM[version];
        var ecLen = EccPerBlockM[version];
        var totalData = codewordCount - blocks * ecLen;
        var shortLen = totalData / blocks;
        var longBlocks = totalData % blocks;
        var shortBlocks = blocks - longBlocks;
        var blockData = Enumerable.Range(0, blocks).Select(_ => new List<int>()).ToArray();
        var blockEc = Enumerable.Range(0, blocks).Select(_ => new List<int>()).ToArray();
        var idx = 0;
        for (var i = 0; i < shortLen + 1; i++)
        {
            for (var b = 0; b < blocks; b++)
            {
                var len = b < shortBlocks ? shortLen : shortLen + 1;
                if (i < len) blockData[b].Add(codewords[idx++]);
            }
        }
        for (var i = 0; i < ecLen; i++)
        {
            for (var b = 0; b < blocks; b++) blockEc[b].Add(codewords[idx++]);
        }
        if (idx != codewordCount) throw new InvalidDataException("codeword split mismatch");

        var dataBytes = new List<int>();
        for (var b = 0; b < blocks; b++)
        {
            if (!RsRemainderZero(blockData[b].Concat(blockEc[b]).ToArray(), ecLen))
                throw new InvalidDataException("Reed-Solomon check failed");
            dataBytes.AddRange(blockData[b]);
        }

        var dbits = new List<bool>(dataBytes.Count * 8);
        foreach (var b in dataBytes)
            for (var j = 7; j >= 0; j--) dbits.Add(((b >> j) & 1) != 0);
        var pos = 0;
        int Take(int n)
        {
            if (pos + n > dbits.Count) throw new InvalidDataException("data bits exhausted");
            var v = 0;
            for (var i = 0; i < n; i++) v = (v << 1) | (dbits[pos++] ? 1 : 0);
            return v;
        }
        if (Take(4) != 0b0100) throw new InvalidDataException("not byte mode");
        var countBits = version <= 9 ? 8 : 16;
        var lenBytes = Take(countBits);
        if (pos + lenBytes * 8 > dbits.Count) throw new InvalidDataException("byte count exceeds capacity");
        var result = new byte[lenBytes];
        for (var i = 0; i < lenBytes; i++) result[i] = (byte)Take(8);
        return Encoding.UTF8.GetString(result);
    }

    private static int ReadFormat(bool[,] m, int size, bool second)
    {
        var bits = 0;
        if (!second)
        {
            for (var i = 0; i <= 5; i++) bits |= (m[i, 8] ? 1 : 0) << i;
            bits |= (m[7, 8] ? 1 : 0) << 6;
            bits |= (m[8, 8] ? 1 : 0) << 7;
            bits |= (m[8, 7] ? 1 : 0) << 8;
            for (var i = 9; i < 15; i++) bits |= (m[8, 14 - i] ? 1 : 0) << i;
        }
        else
        {
            for (var i = 0; i < 8; i++) bits |= (m[8, size - 1 - i] ? 1 : 0) << i;
            for (var i = 8; i < 15; i++) bits |= (m[size - 15 + i, 8] ? 1 : 0) << i;
        }
        return bits;
    }

    private static int FormatRemainder(int data)
    {
        var rem = data;
        for (var i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        return rem & 0x3FF;
    }

    private static void VerifyVersionBits(bool[,] m, int version, int size)
    {
        var rem = version;
        for (var i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        var bits = (version << 12) | rem;
        for (var i = 0; i < 18; i++)
        {
            var expected = ((bits >> i) & 1) != 0;
            var a = size - 11 + i % 3;
            var b = i / 3;
            if (m[b, a] != expected || m[a, b] != expected)
                throw new InvalidDataException("version bits mismatch");
        }
    }

    private static bool MaskBit(int mask, int x, int y) => mask switch
    {
        0 => (x + y) % 2 == 0,
        1 => y % 2 == 0,
        2 => x % 3 == 0,
        3 => (x + y) % 3 == 0,
        4 => (x / 3 + y / 2) % 2 == 0,
        5 => x * y % 2 + x * y % 3 == 0,
        6 => (x * y % 2 + x * y % 3) % 2 == 0,
        7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
        _ => false,
    };

    private static bool[,] BuildFunctionMap(int version, int size)
    {
        var f = new bool[size, size];
        void Set(int x, int y) { if (x >= 0 && y >= 0 && x < size && y < size) f[y, x] = true; }
        for (var i = 0; i < size; i++) { Set(6, i); Set(i, 6); }
        foreach (var (cx, cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            for (var dy = -4; dy <= 4; dy++)
                for (var dx = -4; dx <= 4; dx++)
                    Set(cx + dx, cy + dy);
        var align = Align[version];
        for (var i = 0; i < align.Length; i++)
            for (var j = 0; j < align.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == align.Length - 1) || (i == align.Length - 1 && j == 0)) continue;
                for (var dy = -2; dy <= 2; dy++)
                    for (var dx = -2; dx <= 2; dx++)
                        Set(align[i] + dx, align[j] + dy);
            }
        for (var i = 0; i <= 5; i++) { Set(8, i); Set(i, 8); }
        Set(8, 7); Set(8, 8); Set(7, 8); Set(8, size - 8);
        for (var i = 0; i < 8; i++) Set(size - 1 - i, 8);
        for (var i = 8; i < 15; i++) Set(8, size - 15 + i);
        if (version >= 7)
        {
            // Reserve version info areas: top-right 3x6 and bottom-left 6x3.
            for (var i = 0; i < 18; i++)
            {
                var a = size - 11 + i % 3;
                var b = i / 3;
                Set(a, b);
                Set(b, a);
            }
        }
        return f;
    }

    private static bool RsRemainderZero(int[] codewords, int ecLen)
    {
        var exp = new int[512];
        var log = new int[256];
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            exp[i] = x;
            log[x] = i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (var i = 255; i < 512; i++) exp[i] = exp[i - 255];
        int Mul(int a, int b) => a == 0 || b == 0 ? 0 : exp[log[a] + log[b]];
        var gen = new int[] { 1 };
        for (var i = 0; i < ecLen; i++)
        {
            var next = new int[gen.Length + 1];
            for (var j = 0; j < gen.Length; j++)
            {
                next[j] ^= gen[j];
                next[j + 1] ^= Mul(gen[j], exp[i]);
            }
            gen = next;
        }
        var rem = new int[ecLen];
        foreach (var cw in codewords)
        {
            var factor = cw ^ rem[0];
            for (var j = 0; j < ecLen - 1; j++) rem[j] = rem[j + 1];
            rem[ecLen - 1] = 0;
            for (var j = 0; j < ecLen; j++) rem[j] ^= Mul(gen[j + 1], factor);
        }
        return rem.All(v => v == 0);
    }

    /// <summary>Decode a 1-bit grayscale PNG produced by QrPngWriter into a module matrix.</summary>
    public static bool[,] ReadPngMatrix(string path)
    {
        var png = File.ReadAllBytes(path);
        byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        if (!png.AsSpan(0, 8).SequenceEqual(sig)) throw new InvalidDataException("bad PNG signature");
        int width = 0, height = 0;
        var idat = new MemoryStream();
        var pos = 8;
        while (pos + 8 <= png.Length)
        {
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos, 4));
            var type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, len).ToArray();
            pos += 12 + len;
            if (type == "IHDR")
            {
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0, 4));
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
                if (data[8] != 1 || data[9] != 0 || data[12] != 0) throw new InvalidDataException("unsupported PNG format");
            }
            else if (type == "IDAT") idat.Write(data);
            else if (type == "IEND") break;
        }
        var z = idat.ToArray();
        if (z.Length < 6) throw new InvalidDataException("short IDAT");
        using var deflate = new DeflateStream(new MemoryStream(z, 2, z.Length - 6), CompressionMode.Decompress);
        using var rawStream = new MemoryStream();
        deflate.CopyTo(rawStream);
        var raw = rawStream.ToArray();
        var rowBytes = (width + 7) / 8;
        if (raw.Length != (rowBytes + 1) * height) throw new InvalidDataException("unexpected raw PNG size");
        bool Pixel(int x, int y)
        {
            var row = y * (rowBytes + 1);
            if (raw[row] != 0) throw new InvalidDataException("unsupported PNG filter");
            var bits = raw[row + 1 + (x >> 3)];
            var white = ((bits >> (7 - (x & 7))) & 1) != 0;
            return !white;
        }

        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (Pixel(x, y))
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
        if (maxX < 0) throw new InvalidDataException("blank PNG");
        var run = 0;
        while (minX + run < width && Pixel(minX + run, minY)) run++;
        if (run % 7 != 0 || run == 0) throw new InvalidDataException("cannot derive QR scale");
        var scale = run / 7;
        var modules = (maxX - minX + 1) / scale;
        if ((maxX - minX + 1) % scale != 0 || (maxY - minY + 1) % scale != 0)
            throw new InvalidDataException("module grid does not align");
        var heightModules = (maxY - minY + 1) / scale;
        if (modules != heightModules || (modules - 17) % 4 != 0) throw new InvalidDataException("bad QR module extent");
        var result = new bool[modules, modules];
        for (var r = 0; r < modules; r++)
            for (var c = 0; c < modules; c++)
                result[r, c] = Pixel(minX + c * scale + scale / 2, minY + r * scale + scale / 2);
        return result;
    }
}