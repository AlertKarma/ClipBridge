using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ClipBridge.Pairing;

public static class QrPngWriter
{
    public static void WritePng(QrCode qr, string path, int scale = 8, int quietZone = 4)
    {
        if (scale < 1) throw new ArgumentOutOfRangeException(nameof(scale));
        if (quietZone < 0) throw new ArgumentOutOfRangeException(nameof(quietZone));
        var modules = qr.Size + quietZone * 2;
        var width = modules * scale;
        var height = width;
        var rowBytes = (width + 7) / 8;
        var raw = new byte[(rowBytes + 1) * height];
        var pos = 0;
        for (var y = 0; y < height; y++)
        {
            raw[pos++] = 0; // filter type: None
            var rowStart = pos;
            for (var x = 0; x < width; x++)
            {
                var mx = x / scale - quietZone;
                var my = y / scale - quietZone;
                var dark = mx >= 0 && my >= 0 && mx < qr.Size && my < qr.Size && qr.Modules[my, mx];
                // 1-bit grayscale: 0 = black, 1 = white.
                if (!dark)
                {
                    var byteIndex = x >> 3;
                    raw[rowStart + byteIndex] |= (byte)(1 << (7 - (x & 7)));
                }
            }
            pos += rowBytes;
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            ms.WriteByte(0x78);
            ms.WriteByte(0x9C);
            using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(raw, 0, raw.Length);
            }
            var adler = Adler32(raw);
            Span<byte> tail = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(tail, adler);
            ms.Write(tail);
            compressed = ms.ToArray();
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 1; // bit depth
        ihdr[9] = 0; // grayscale
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(fs, "IHDR", ihdr.ToArray());
        WriteChunk(fs, "IDAT", compressed);
        WriteChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        stream.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crc = Crc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var x in a) crc = CrcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        foreach (var x in b) crc = CrcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint Adler32(byte[] data)
    {
        const uint mod = 65521;
        uint a = 1, b = 0;
        foreach (var x in data)
        {
            a = (a + x) % mod;
            b = (b + a) % mod;
        }
        return (b << 16) | a;
    }
}