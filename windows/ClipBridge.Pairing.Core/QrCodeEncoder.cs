using System.Text;

namespace ClipBridge.Pairing;

public sealed class QrCode
{
    public int Version { get; }
    public int Size { get; }
    public int Mask { get; }
    public bool[,] Modules { get; }
    public string Text { get; }

    public QrCode(int version, int size, int mask, bool[,] modules, string text)
    {
        Version = version;
        Size = size;
        Mask = mask;
        Modules = modules;
        Text = text;
    }

    public bool IsDark(int row, int col) => Modules[row, col];
}

/// <summary>
/// Offline QR Code Model 2 encoder: Byte mode, error correction level M, versions 1..20,
/// automatic smallest version and optimal mask. No external dependencies.
/// </summary>
public static class QrCodeEncoder
{
    private const int EccFormatBitsM = 0; // Level M format bits

    private static readonly int[] TotalCodewords =
    {
        0, 26, 44, 70, 100, 134, 172, 196, 242, 292, 346,
        404, 466, 532, 581, 655, 733, 815, 901, 991, 1085,
    };

    private static readonly int[] EccCodewordsPerBlockM =
    {
        0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26,
        30, 22, 22, 24, 24, 28, 28, 26, 26, 26,
    };

    private static readonly int[] NumBlocksM =
    {
        0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5,
        5, 8, 9, 9, 10, 10, 11, 13, 14, 16,
    };

    private static readonly int[][] AlignmentPositions =
    {
        Array.Empty<int>(),
        Array.Empty<int>(),
        new[] { 6, 18 },
        new[] { 6, 22 },
        new[] { 6, 26 },
        new[] { 6, 30 },
        new[] { 6, 34 },
        new[] { 6, 22, 38 },
        new[] { 6, 24, 42 },
        new[] { 6, 26, 46 },
        new[] { 6, 28, 50 },
        new[] { 6, 30, 54 },
        new[] { 6, 32, 58 },
        new[] { 6, 34, 62 },
        new[] { 6, 26, 46, 66 },
        new[] { 6, 26, 48, 70 },
        new[] { 6, 26, 50, 74 },
        new[] { 6, 30, 54, 78 },
        new[] { 6, 30, 56, 82 },
        new[] { 6, 30, 58, 86 },
        new[] { 6, 34, 62, 90 },
    };

    public static QrCode EncodeText(string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        var data = Encoding.UTF8.GetBytes(text);
        var version = ChooseVersion(data.Length);
        var dataCodewords = GetDataCodewords(version);
        var bits = BuildDataBits(data, version, dataCodewords);
        var codewords = AddErrorCorrection(bits, version);
        var size = version * 4 + 17;

        var baseModules = new bool[size, size];
        var baseFunction = new bool[size, size];
        DrawFunctionPatterns(baseModules, baseFunction, version);
        PlaceData(baseModules, baseFunction, codewords, size);

        var bestPenalty = int.MaxValue;
        var bestMask = 0;
        bool[,]? best = null;
        for (var mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            ApplyMask(candidate, baseFunction, mask);
            DrawFormatBits(candidate, mask);
            var penalty = ComputePenalty(candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                best = candidate;
            }
        }
        return new QrCode(version, size, bestMask, best!, text);
    }

    private static int ChooseVersion(int byteLength)
    {
        for (var v = 1; v <= 20; v++)
        {
            var dataBits = GetDataCodewords(v) * 8;
            var countBits = v <= 9 ? 8 : 16;
            var needBits = 4 + countBits + byteLength * 8;
            if (needBits <= dataBits) return v;
        }
        throw new ArgumentException("配对内容过长，超出离线二维码容量上限。");
    }

    private static int GetDataCodewords(int version) =>
        TotalCodewords[version] - NumBlocksM[version] * EccCodewordsPerBlockM[version];

    private static List<int> BuildDataBits(byte[] data, int version, int dataCodewords)
    {
        var bits = new List<bool>();
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, data.Length, version <= 9 ? 8 : 16);
        foreach (var b in data) AppendBits(bits, b, 8);
        var capacity = dataCodewords * 8;
        var terminator = Math.Min(4, capacity - bits.Count);
        for (var i = 0; i < terminator; i++) bits.Add(false);
        while (bits.Count % 8 != 0) bits.Add(false);
        var pad = 0xEC;
        while (bits.Count < capacity)
        {
            AppendBits(bits, pad, 8);
            pad = pad == 0xEC ? 0x11 : 0xEC;
        }
        var result = new List<int>(bits.Count / 8);
        for (var i = 0; i < bits.Count; i += 8)
        {
            var value = 0;
            for (var j = 0; j < 8; j++)
                if (bits[i + j]) value |= 1 << (7 - j);
            result.Add(value);
        }
        return result;
    }

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (var i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
    }

    private static List<int> AddErrorCorrection(List<int> data, int version)
    {
        var numBlocks = NumBlocksM[version];
        var ecLength = EccCodewordsPerBlockM[version];
        var totalData = data.Count;
        var shortBlockData = totalData / numBlocks;
        var longBlocks = totalData % numBlocks;
        var shortBlocks = numBlocks - longBlocks;

        var dataBlocks = new List<int>[numBlocks];
        var ecBlocks = new List<int>[numBlocks];
        var divisor = ReedSolomonDivisor(ecLength);
        var offset = 0;
        for (var b = 0; b < numBlocks; b++)
        {
            var len = b < shortBlocks ? shortBlockData : shortBlockData + 1;
            var block = data.GetRange(offset, len);
            offset += len;
            dataBlocks[b] = block;
            ecBlocks[b] = ReedSolomonRemainder(block, divisor, ecLength);
        }
        if (offset != totalData) throw new InvalidOperationException("QR block split mismatch");

        var result = new List<int>(TotalCodewords[version]);
        for (var i = 0; i < shortBlockData + 1; i++)
        {
            for (var b = 0; b < numBlocks; b++)
                if (i < dataBlocks[b].Count) result.Add(dataBlocks[b][i]);
        }
        for (var i = 0; i < ecLength; i++)
        {
            for (var b = 0; b < numBlocks; b++) result.Add(ecBlocks[b][i]);
        }
        if (result.Count != TotalCodewords[version])
            throw new InvalidOperationException("QR codeword count mismatch");
        return result;
    }

    private static int GfMultiply(int x, int y)
    {
        if (x == 0 || y == 0) return 0;
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return z;
    }

    private static int[] ReedSolomonDivisor(int degree)
    {
        var result = new int[degree];
        result[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < result.Length; j++)
            {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < result.Length) result[j] ^= result[j + 1];
            }
            root = GfMultiply(root, 0x02);
        }
        return result;
    }

    private static List<int> ReedSolomonRemainder(List<int> data, int[] divisor, int degree)
    {
        var rem = new int[degree];
        foreach (var b in data)
        {
            var factor = b ^ rem[0];
            for (var j = 0; j < degree - 1; j++) rem[j] = rem[j + 1];
            rem[degree - 1] = 0;
            for (var j = 0; j < degree; j++) rem[j] ^= GfMultiply(divisor[j], factor);
        }
        return rem.ToList();
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] function, int version)
    {
        var size = modules.GetLength(0);
        void SetFun(int x, int y, bool dark)
        {
            if (x < 0 || y < 0 || x >= size || y >= size) return;
            modules[y, x] = dark;
            function[y, x] = true;
        }

        for (var i = 0; i < size; i++)
        {
            SetFun(6, i, i % 2 == 0);
            SetFun(i, 6, i % 2 == 0);
        }
        DrawFinder(3, 3);
        DrawFinder(size - 4, 3);
        DrawFinder(3, size - 4);

        var align = AlignmentPositions[version];
        for (var i = 0; i < align.Length; i++)
        {
            for (var j = 0; j < align.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == align.Length - 1) || (i == align.Length - 1 && j == 0))
                    continue;
                DrawAlignment(align[i], align[j]);
            }
        }

        // Reserve format areas with a dummy mask; real format bits are drawn for each mask candidate.
        DrawFormatBits(modules, 0, markFunction: (x, y) => function[y, x] = true);
        if (version >= 7) DrawVersionBits(SetFun, version, size);
        return;

        void DrawFinder(int cx, int cy)
        {
            for (var dy = -4; dy <= 4; dy++)
            {
                for (var dx = -4; dx <= 4; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    var dark = dist != 2 && dist != 4;
                    SetFun(cx + dx, cy + dy, dark);
                }
            }
        }

        void DrawAlignment(int cx, int cy)
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFun(cx + dx, cy + dy, dist != 1);
                }
            }
        }
    }

    private static void DrawVersionBits(Action<int, int, bool> setFun, int version, int size)
    {
        var rem = version;
        for (var i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        var bits = (version << 12) | rem;
        for (var i = 0; i < 18; i++)
        {
            var bit = ((bits >> i) & 1) != 0;
            var a = size - 11 + i % 3;
            var b = i / 3;
            setFun(a, b, bit);
            setFun(b, a, bit);
        }
    }

    private static void DrawFormatBits(bool[,] modules, int mask, Action<int, int>? markFunction = null)
    {
        var size = modules.GetLength(0);
        var data = (EccFormatBitsM << 3) | mask;
        var rem = data;
        for (var i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        var bits = ((data << 10) | rem) ^ 0x5412;
        bool Bit(int i) => ((bits >> i) & 1) != 0;
        void Set(int x, int y, bool dark)
        {
            if (x < 0 || y < 0 || x >= size || y >= size) return;
            modules[y, x] = dark;
            markFunction?.Invoke(x, y);
        }

        for (var i = 0; i <= 5; i++) Set(8, i, Bit(i));
        Set(8, 7, Bit(6));
        Set(8, 8, Bit(7));
        Set(7, 8, Bit(8));
        for (var i = 9; i < 15; i++) Set(14 - i, 8, Bit(i));

        for (var i = 0; i < 8; i++) Set(size - 1 - i, 8, Bit(i));
        for (var i = 8; i < 15; i++) Set(8, size - 15 + i, Bit(i));
        Set(8, size - 8, true);
    }

    private static void PlaceData(bool[,] modules, bool[,] function, List<int> codewords, int size)
    {
        var bitIndex = 0;
        var totalBits = codewords.Count * 8;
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
                    var dark = false;
                    if (bitIndex < totalBits)
                    {
                        var cw = codewords[bitIndex >> 3];
                        dark = ((cw >> (7 - (bitIndex & 7))) & 1) != 0;
                    }
                    modules[y, x] = dark;
                    bitIndex++;
                }
            }
            upward = !upward;
            right -= 2;
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] function, int mask)
    {
        var size = modules.GetLength(0);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (function[y, x]) continue;
                var invert = mask switch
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
                if (invert) modules[y, x] = !modules[y, x];
            }
        }
    }

    private static int ComputePenalty(bool[,] modules)
    {
        var size = modules.GetLength(0);
        var penalty = 0;

        for (var y = 0; y < size; y++)
        {
            var runColor = modules[y, 0];
            var runLen = 1;
            for (var x = 1; x < size; x++)
            {
                if (modules[y, x] == runColor) runLen++;
                else
                {
                    if (runLen >= 5) penalty += 3 + (runLen - 5);
                    runColor = modules[y, x];
                    runLen = 1;
                }
            }
            if (runLen >= 5) penalty += 3 + (runLen - 5);
        }
        for (var x = 0; x < size; x++)
        {
            var runColor = modules[0, x];
            var runLen = 1;
            for (var y = 1; y < size; y++)
            {
                if (modules[y, x] == runColor) runLen++;
                else
                {
                    if (runLen >= 5) penalty += 3 + (runLen - 5);
                    runColor = modules[y, x];
                    runLen = 1;
                }
            }
            if (runLen >= 5) penalty += 3 + (runLen - 5);
        }

        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var c = modules[y, x];
                if (modules[y, x + 1] == c && modules[y + 1, x] == c && modules[y + 1, x + 1] == c)
                    penalty += 3;
            }
        }

        bool[] p1 = { true, false, true, true, true, false, true, false, false, false, false };
        bool[] p2 = { false, false, false, false, true, false, true, true, true, false, true };
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x <= size - 11; x++)
            {
                var m1 = true;
                var m2 = true;
                for (var k = 0; k < 11; k++)
                {
                    if (modules[y, x + k] != p1[k]) m1 = false;
                    if (modules[y, x + k] != p2[k]) m2 = false;
                }
                if (m1) penalty += 40;
                if (m2) penalty += 40;
            }
        }
        for (var x = 0; x < size; x++)
        {
            for (var y = 0; y <= size - 11; y++)
            {
                var m1 = true;
                var m2 = true;
                for (var k = 0; k < 11; k++)
                {
                    if (modules[y + k, x] != p1[k]) m1 = false;
                    if (modules[y + k, x] != p2[k]) m2 = false;
                }
                if (m1) penalty += 40;
                if (m2) penalty += 40;
            }
        }

        var dark = 0;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                if (modules[y, x]) dark++;
        var total = size * size;
        var balanceIndex = Math.Abs(dark * 20 - total * 10) / total;
        penalty += balanceIndex * 10;
        return penalty;
    }
}