using System.Buffers.Binary;
using System.Text;

namespace WallArchivist.Services;

/// <summary>
/// Immutable QR code module matrix (Size x Size, where true = dark module, false = light module).
/// </summary>
internal sealed record QrCodeMatrix(int Version, int Size, bool[] Modules)
{
    public bool GetModule(int x, int y) =>
        (uint)x < (uint)Size && (uint)y < (uint)Size && Modules[y * Size + x];

    /// <summary>
    /// Renders the QR matrix to a crisp, pixel-perfect BGRA32 bitmap buffer with a white quiet zone.
    /// </summary>
    public byte[] RenderBgraPixels(
        int modulePixelSize,
        int quietZoneModules,
        out int pixelWidth,
        out int pixelHeight,
        uint darkBgra = 0xFF111111u,
        uint lightBgra = 0xFFFFFFFFu)
    {
        int scale = Math.Clamp(modulePixelSize, 1, 32);
        int quiet = Math.Clamp(quietZoneModules, 0, 16);
        int totalModules = Size + quiet * 2;
        pixelWidth = totalModules * scale;
        pixelHeight = totalModules * scale;

        var pixels = new byte[pixelWidth * pixelHeight * 4];
        byte db = (byte)(darkBgra & 0xFF);
        byte dg = (byte)((darkBgra >> 8) & 0xFF);
        byte dr = (byte)((darkBgra >> 16) & 0xFF);
        byte da = (byte)((darkBgra >> 24) & 0xFF);

        byte lb = (byte)(lightBgra & 0xFF);
        byte lg = (byte)((lightBgra >> 8) & 0xFF);
        byte lr = (byte)((lightBgra >> 16) & 0xFF);
        byte la = (byte)((lightBgra >> 24) & 0xFF);

        for (int my = 0; my < totalModules; my++)
        {
            int qy = my - quiet;
            for (int mx = 0; mx < totalModules; mx++)
            {
                int qx = mx - quiet;
                bool dark = (uint)qx < (uint)Size && (uint)qy < (uint)Size && Modules[qy * Size + qx];
                byte b = dark ? db : lb;
                byte g = dark ? dg : lg;
                byte r = dark ? dr : lr;
                byte a = dark ? da : la;

                int startY = my * scale;
                int startX = mx * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int rowOffset = ((startY + dy) * pixelWidth + startX) * 4;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        int o = rowOffset + dx * 4;
                        pixels[o] = b;
                        pixels[o + 1] = g;
                        pixels[o + 2] = r;
                        pixels[o + 3] = a;
                    }
                }
            }
        }

        return pixels;
    }

    /// <summary>
    /// Encodes the QR matrix into an uncompressed 24-bit Windows BMP byte array (zero external dependencies,
    /// directly loadable by WinUI BitmapImage or saved to disk).
    /// </summary>
    public byte[] RenderBmpBytes(int modulePixelSize = 6, int quietZoneModules = 4)
    {
        int scale = Math.Clamp(modulePixelSize, 1, 32);
        int quiet = Math.Clamp(quietZoneModules, 0, 16);
        int totalModules = Size + quiet * 2;
        int width = totalModules * scale;
        int height = totalModules * scale;
        int stride = ((width * 3) + 3) & ~3;
        int pixelDataSize = stride * height;
        int fileSize = 54 + pixelDataSize;

        var bmp = new byte[fileSize];
        // BITMAPFILEHEADER (14 bytes)
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        // BITMAPINFOHEADER (40 bytes)
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), -height); // top-down DIB
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelDataSize);

        for (int my = 0; my < totalModules; my++)
        {
            int qy = my - quiet;
            for (int mx = 0; mx < totalModules; mx++)
            {
                int qx = mx - quiet;
                byte color = ((uint)qx < (uint)Size && (uint)qy < (uint)Size && Modules[qy * Size + qx])
                    ? (byte)0x11
                    : (byte)0xFF;

                int startY = my * scale;
                int startX = mx * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int rowStart = 54 + (startY + dy) * stride + startX * 3;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        int o = rowStart + dx * 3;
                        bmp[o] = color;
                        bmp[o + 1] = color;
                        bmp[o + 2] = color;
                    }
                }
            }
        }

        return bmp;
    }
}

/// <summary>
/// Pure C# ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level M, Versions 1..14)
/// for completely offline, zero-dependency QR rendering (e.g. official Bilibili Web QR login).
/// </summary>
internal static class QrCodeEncoder
{
    private const int EcFormatBitsM = 0b00; // EC level M = 00 in ISO/IEC 18004 Table 25

    // Per-version parameters for Error Correction Level M (Versions 1..14, covers up to 362 UTF-8 bytes)
    private readonly record struct VersionSpec(
        int Version,
        int TotalCodewords,
        int EcCodewordsPerBlock,
        int Group1Blocks,
        int Group1DataCodewords,
        int Group2Blocks,
        int Group2DataCodewords);

    private static readonly VersionSpec[] SpecsM =
    [
        new(1,   26, 10, 1, 16, 0,  0),
        new(2,   44, 16, 1, 28, 0,  0),
        new(3,   70, 26, 1, 44, 0,  0),
        new(4,  100, 18, 2, 32, 0,  0),
        new(5,  134, 24, 2, 43, 0,  0),
        new(6,  172, 16, 4, 27, 0,  0),
        new(7,  196, 18, 4, 31, 0,  0),
        new(8,  242, 22, 2, 38, 2, 39),
        new(9,  292, 22, 3, 36, 2, 37),
        new(10, 346, 26, 4, 43, 1, 44),
        new(11, 404, 30, 1, 50, 4, 51),
        new(12, 466, 22, 6, 36, 2, 37),
        new(13, 532, 22, 8, 37, 1, 38),
        new(14, 581, 24, 4, 40, 5, 41)
    ];

    private static readonly int[][] AlignmentPositions =
    [
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34],
        [6, 22, 38],
        [6, 24, 42],
        [6, 26, 46],
        [6, 28, 50],
        [6, 30, 54],
        [6, 32, 58],
        [6, 34, 62],
        [6, 26, 46, 66]
    ];

    public static QrCodeMatrix Encode(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        byte[] utf8 = Encoding.UTF8.GetBytes(text);

        VersionSpec? chosen = null;
        foreach (var spec in SpecsM)
        {
            int dataCap = spec.Group1Blocks * spec.Group1DataCodewords + spec.Group2Blocks * spec.Group2DataCodewords;
            int headerBits = 4 + (spec.Version <= 9 ? 8 : 16);
            int requiredBytes = (headerBits + utf8.Length * 8 + 7) / 8;
            if (requiredBytes <= dataCap)
            {
                chosen = spec;
                break;
            }
        }

        if (chosen is null)
            throw new ArgumentException($"QR payload too long ({utf8.Length} bytes; max supported is 362 bytes).", nameof(text));

        var specVal = chosen.Value;
        int totalDataCodewords = specVal.Group1Blocks * specVal.Group1DataCodewords
            + specVal.Group2Blocks * specVal.Group2DataCodewords;

        // 1. Encode Byte-mode bitstream
        byte[] dataCodewords = BuildDataCodewords(utf8, specVal.Version, totalDataCodewords);

        // 2. Split into RS blocks, compute EC codewords, and interleave
        byte[] finalCodewords = BuildInterleavedCodewords(dataCodewords, specVal);

        // 3. Build function patterns and place data bits
        int size = specVal.Version * 4 + 17;
        var baseModules = new bool[size * size];
        var isFunction = new bool[size * size];

        DrawFunctionPatterns(baseModules, isFunction, specVal.Version, size);
        DrawCodewords(baseModules, isFunction, size, finalCodewords);

        // 4. Evaluate masks 0..7 and select lowest penalty per ISO/IEC 18004
        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[]? bestModules = null;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[])baseModules.Clone();
            ApplyMask(candidate, isFunction, size, mask);
            DrawFormatBits(candidate, size, EcFormatBitsM, mask);
            if (specVal.Version >= 7)
                DrawVersionBits(candidate, size, specVal.Version);

            int penalty = ComputePenalty(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = candidate;
            }
        }

        return new QrCodeMatrix(specVal.Version, size, bestModules!);
    }

    private static byte[] BuildDataCodewords(byte[] utf8, int version, int totalDataCodewords)
    {
        var bits = new List<bool>(totalDataCodewords * 8);

        void AppendBits(int value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
                bits.Add(((value >> i) & 1) != 0);
        }

        // Mode indicator: Byte = 0100
        AppendBits(0b0100, 4);
        // Character count indicator: 8 bits for V1..V9, 16 bits for V10..V26
        AppendBits(utf8.Length, version <= 9 ? 8 : 16);
        foreach (byte b in utf8)
            AppendBits(b, 8);

        int capacityBits = totalDataCodewords * 8;
        int terminator = Math.Min(4, capacityBits - bits.Count);
        AppendBits(0, terminator);

        while (bits.Count % 8 != 0)
            bits.Add(false);

        var codewords = new byte[totalDataCodewords];
        int byteIndex = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (int j = 0; j < 8; j++)
            {
                if (bits[i + j])
                    val |= (byte)(1 << (7 - j));
            }
            codewords[byteIndex++] = val;
        }

        // Pad codewords alternating 0xEC and 0x11
        bool toggle = true;
        while (byteIndex < totalDataCodewords)
        {
            codewords[byteIndex++] = toggle ? (byte)0xEC : (byte)0x11;
            toggle = !toggle;
        }

        return codewords;
    }

    private static byte[] BuildInterleavedCodewords(byte[] dataCodewords, VersionSpec spec)
    {
        int totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
        var dataBlocks = new byte[totalBlocks][];
        var ecBlocks = new byte[totalBlocks][];
        byte[] generator = ComputeRsGenerator(spec.EcCodewordsPerBlock);

        int offset = 0;
        int maxDataLen = 0;
        for (int i = 0; i < totalBlocks; i++)
        {
            int len = i < spec.Group1Blocks ? spec.Group1DataCodewords : spec.Group2DataCodewords;
            maxDataLen = Math.Max(maxDataLen, len);
            var block = new byte[len];
            Array.Copy(dataCodewords, offset, block, 0, len);
            offset += len;
            dataBlocks[i] = block;
            ecBlocks[i] = ComputeRsRemainder(block, generator);
        }

        var result = new byte[spec.TotalCodewords];
        int pos = 0;
        for (int i = 0; i < maxDataLen; i++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                if (i < dataBlocks[b].Length)
                    result[pos++] = dataBlocks[b][i];
            }
        }
        for (int i = 0; i < spec.EcCodewordsPerBlock; i++)
        {
            for (int b = 0; b < totalBlocks; b++)
                result[pos++] = ecBlocks[b][i];
        }

        return result;
    }

    private static byte[] ComputeRsGenerator(int degree)
    {
        var poly = new byte[degree];
        poly[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                poly[j] = GfMultiply(poly[j], root);
                if (j + 1 < degree)
                    poly[j] ^= poly[j + 1];
            }
            root = GfMultiply(root, 0x02);
        }
        return poly;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] generator)
    {
        int degree = generator.Length;
        var rem = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, degree - 1);
            rem[degree - 1] = 0;
            for (int i = 0; i < degree; i++)
                rem[i] ^= GfMultiply(generator[i], factor);
        }
        return rem;
    }

    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static void DrawFunctionPatterns(bool[] modules, bool[] isFunction, int version, int size)
    {
        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunction(modules, isFunction, size, 6, i, (i & 1) == 0);
            SetFunction(modules, isFunction, size, i, 6, (i & 1) == 0);
        }

        // 3 Finder patterns + 1-module light separators
        DrawFinderPattern(modules, isFunction, size, 3, 3);
        DrawFinderPattern(modules, isFunction, size, size - 4, 3);
        DrawFinderPattern(modules, isFunction, size, 3, size - 4);

        // Alignment patterns
        int[] centers = AlignmentPositions[version - 1];
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                bool overlapsFinder = (i == 0 && j == 0)
                    || (i == 0 && j == centers.Length - 1)
                    || (i == centers.Length - 1 && j == 0);
                if (!overlapsFinder)
                    DrawAlignmentPattern(modules, isFunction, size, centers[i], centers[j]);
            }
        }

        // Reserve format info areas (filled after mask selection)
        DrawFormatBits(modules, size, EcFormatBitsM, 0, isFunction);
        // Dark module
        SetFunction(modules, isFunction, size, 8, size - 8, true);

        // Reserve version info areas for V7+
        if (version >= 7)
            DrawVersionBits(modules, size, version, isFunction);
    }

    private static void DrawFinderPattern(bool[] modules, bool[] isFunction, int size, int cx, int cy)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx;
                int y = cy + dy;
                if ((uint)x >= (uint)size || (uint)y >= (uint)size) continue;
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                bool dark = dist != 2 && dist != 4;
                SetFunction(modules, isFunction, size, x, y, dark);
            }
        }
    }

    private static void DrawAlignmentPattern(bool[] modules, bool[] isFunction, int size, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunction(modules, isFunction, size, cx + dx, cy + dy, dist != 1);
            }
        }
    }

    private static void DrawFormatBits(bool[] modules, int size, int ecBits, int mask, bool[]? markFunction = null)
    {
        int data = (ecBits << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        // First copy around top-left finder
        for (int i = 0; i <= 5; i++) SetBit(8, i, ((bits >> i) & 1) != 0);
        SetBit(8, 7, ((bits >> 6) & 1) != 0);
        SetBit(8, 8, ((bits >> 7) & 1) != 0);
        SetBit(7, 8, ((bits >> 8) & 1) != 0);
        for (int i = 9; i < 15; i++) SetBit(14 - i, 8, ((bits >> i) & 1) != 0);

        // Second copy around bottom-left and top-right finders
        for (int i = 0; i < 8; i++) SetBit(size - 1 - i, 8, ((bits >> i) & 1) != 0);
        for (int i = 8; i < 15; i++) SetBit(8, size - 15 + i, ((bits >> i) & 1) != 0);
        SetBit(8, size - 8, true);

        void SetBit(int x, int y, bool dark)
        {
            int idx = y * size + x;
            modules[idx] = dark;
            if (markFunction is not null) markFunction[idx] = true;
        }
    }

    private static void DrawVersionBits(bool[] modules, int size, int version, bool[]? markFunction = null)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        int bits = (version << 12) | rem;

        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            int a = size - 11 + (i % 3);
            int b = i / 3;
            int idx1 = b * size + a;
            int idx2 = a * size + b;
            modules[idx1] = dark;
            modules[idx2] = dark;
            if (markFunction is not null)
            {
                markFunction[idx1] = true;
                markFunction[idx2] = true;
            }
        }
    }

    private static void DrawCodewords(bool[] modules, bool[] isFunction, int size, byte[] data)
    {
        int bitIdx = 0;
        int totalBits = data.Length * 8;
        bool upward = true;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5; // skip vertical timing column
            for (int vert = 0; vert < size; vert++)
            {
                int y = upward ? size - 1 - vert : vert;
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    int idx = y * size + x;
                    if (isFunction[idx]) continue;

                    bool dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    modules[idx] = dark;
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(bool[] modules, bool[] isFunction, int size, int mask)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int idx = y * size + x;
                if (isFunction[idx]) continue;
                bool invert = mask switch
                {
                    0 => ((x + y) & 1) == 0,
                    1 => (y & 1) == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (((y / 2) + (x / 3)) & 1) == 0,
                    5 => ((x * y) & 1) + (x * y) % 3 == 0,
                    6 => ((((x * y) & 1) + (x * y) % 3) & 1) == 0,
                    7 => ((((x + y) & 1) + (x * y) % 3) & 1) == 0,
                    _ => false
                };
                if (invert) modules[idx] = !modules[idx];
            }
        }
    }

    private static int ComputePenalty(bool[] m, int size)
    {
        int penalty = 0;

        // Rule 1: Runs of >= 5 same-color modules in rows & columns
        for (int y = 0; y < size; y++)
        {
            int run = 1;
            bool prev = m[y * size];
            for (int x = 1; x < size; x++)
            {
                bool cur = m[y * size + x];
                if (cur == prev) run++;
                else
                {
                    if (run >= 5) penalty += 3 + (run - 5);
                    run = 1;
                    prev = cur;
                }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int x = 0; x < size; x++)
        {
            int run = 1;
            bool prev = m[x];
            for (int y = 1; y < size; y++)
            {
                bool cur = m[y * size + x];
                if (cur == prev) run++;
                else
                {
                    if (run >= 5) penalty += 3 + (run - 5);
                    run = 1;
                    prev = cur;
                }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }

        // Rule 2: 2x2 solid blocks
        for (int y = 0; y < size - 1; y++)
        {
            for (int x = 0; x < size - 1; x++)
            {
                bool c = m[y * size + x];
                if (c == m[y * size + x + 1] && c == m[(y + 1) * size + x] && c == m[(y + 1) * size + x + 1])
                    penalty += 3;
            }
        }

        // Rule 3: Finder-like 1:1:3:1:1 patterns with 4 light modules on either side
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x <= size - 11; x++)
            {
                int row = y * size + x;
                if (MatchesFinderLikeRow(m, row)) penalty += 40;
            }
        }
        for (int x = 0; x < size; x++)
        {
            for (int y = 0; y <= size - 11; y++)
            {
                if (MatchesFinderLikeCol(m, size, x, y)) penalty += 40;
            }
        }

        // Rule 4: Dark/light balance deviation from 50%
        int dark = 0;
        for (int i = 0; i < m.Length; i++) if (m[i]) dark++;
        int total = size * size;
        int k = Math.Abs(dark * 20 - total * 10) / total;
        penalty += k * 10;

        return penalty;
    }

    private static bool MatchesFinderLikeRow(bool[] m, int o) =>
        (m[o] && !m[o + 1] && m[o + 2] && m[o + 3] && m[o + 4] && !m[o + 5] && m[o + 6]
            && !m[o + 7] && !m[o + 8] && !m[o + 9] && !m[o + 10])
        || (!m[o] && !m[o + 1] && !m[o + 2] && !m[o + 3] && m[o + 4] && !m[o + 5]
            && m[o + 6] && m[o + 7] && m[o + 8] && !m[o + 9] && m[o + 10]);

    private static bool MatchesFinderLikeCol(bool[] m, int size, int x, int y)
    {
        bool At(int dy) => m[(y + dy) * size + x];
        return (At(0) && !At(1) && At(2) && At(3) && At(4) && !At(5) && At(6)
                && !At(7) && !At(8) && !At(9) && !At(10))
            || (!At(0) && !At(1) && !At(2) && !At(3) && At(4) && !At(5)
                && At(6) && At(7) && At(8) && !At(9) && At(10));
    }

    private static void SetFunction(bool[] modules, bool[] isFunction, int size, int x, int y, bool dark)
    {
        int idx = y * size + x;
        modules[idx] = dark;
        isFunction[idx] = true;
    }
}
