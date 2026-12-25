using System.Text;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace PulseEye.Services;

/// <summary>
/// Автономный генератор QR-кодов (ISO/IEC 18004, уровень коррекции L, режим Byte, версии 1–5 до 106 байт UTF-8).
/// Нужен для мгновенного подключения телефона / планшета к локальному Web SensorPanel без сторонних библиотек.
/// </summary>
public static class QrCodeGenerator
{
    private readonly record struct VersionSpec(int Version, int Size, int DataCodewords, int EccCodewords, int[] AlignCenters);

    private static readonly VersionSpec[] Specs =
    {
        new(1, 21, 19, 7, Array.Empty<int>()),
        new(2, 25, 34, 10, new[] { 6, 18 }),
        new(3, 29, 55, 15, new[] { 6, 22 }),
        new(4, 33, 80, 20, new[] { 6, 26 }),
        new(5, 37, 108, 26, new[] { 6, 30 }),
    };

    private static readonly byte[] ExpTable = BuildExpTable();
    private static readonly byte[] LogTable = BuildLogTable(ExpTable);

    /// <summary>Генерирует булеву матрицу QR-кода (true = тёмный модуль) для строки.</summary>
    public static bool[,] Encode(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text ?? "");
        // Byte mode: 4 bit mode (0100) + 8 bit count + 8*N data bits + 4 bit terminator
        int neededDataBytes = (int)Math.Ceiling((4 + 8 + data.Length * 8) / 8.0);
        var spec = Specs.FirstOrDefault(s => s.DataCodewords >= neededDataBytes);
        if (spec.Size == 0)
            throw new ArgumentException($"QR payload too long ({data.Length} bytes, max 106).");

        // 1. Поток битов + паддинг 0xEC / 0x11
        var bits = new List<bool>(spec.DataCodewords * 8);
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, data.Length, 8);
        foreach (byte b in data) AppendBits(bits, b, 8);
        int maxBits = spec.DataCodewords * 8;
        int term = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, term);
        while (bits.Count % 8 != 0) bits.Add(false);

        var codewords = new byte[spec.DataCodewords];
        for (int i = 0; i < bits.Count / 8; i++)
        {
            byte v = 0;
            for (int b = 0; b < 8; b++) v = (byte)((v << 1) | (bits[i * 8 + b] ? 1 : 0));
            codewords[i] = v;
        }
        int filled = bits.Count / 8;
        for (int i = filled; i < spec.DataCodewords; i++)
            codewords[i] = (i - filled) % 2 == 0 ? (byte)0xEC : (byte)0x11;

        // 2. Код Рида-Соломона (1 блок для всех версий 1..5 уровня L!)
        byte[] ecc = ComputeReedSolomon(codewords, spec.EccCodewords);
        var allBytes = new byte[codewords.Length + ecc.Length];
        Array.Copy(codewords, 0, allBytes, 0, codewords.Length);
        Array.Copy(ecc, 0, allBytes, codewords.Length, ecc.Length);

        // 3. Базовая матрица с функциональными узорами
        int n = spec.Size;
        var modules = new bool[n, n];
        var isFunction = new bool[n, n];
        DrawFunctionPatterns(modules, isFunction, spec);
        PlaceDataBits(modules, isFunction, allBytes, n);

        // 4. Подбор лучшей маски (0..7)
        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,] bestMatrix = modules;
        for (int mask = 0; mask < 8; mask++)
        {
            var cand = (bool[,])modules.Clone();
            ApplyMask(cand, isFunction, n, mask);
            DrawFormatBits(cand, n, mask);
            int pen = PenaltyScore(cand, n);
            if (pen < bestPenalty)
            {
                bestPenalty = pen;
                bestMask = mask;
                bestMatrix = cand;
            }
        }
        _ = bestMask;
        return bestMatrix;
    }

    /// <summary>Создаёт чёткий WPF DrawingImage из QR-матрицы с quiet-zone рамкой 4 модуля.</summary>
    public static DrawingImage CreateWpfImage(string text, Color? fgColor = null, Color? bgColor = null)
    {
        var matrix = Encode(text);
        int n = matrix.GetLength(0);
        const int quiet = 4;
        int total = n + quiet * 2;
        var fg = new SolidColorBrush(fgColor ?? Color.FromRgb(10, 18, 30));
        var bg = new SolidColorBrush(bgColor ?? Colors.White);
        fg.Freeze(); bg.Freeze();

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(bg, null, new RectangleGeometry(new Rect(0, 0, total, total))));

        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++)
                {
                    if (!matrix[y, x]) continue;
                    double rx = x + quiet, ry = y + quiet;
                    ctx.BeginFigure(new Point(rx, ry), true, true);
                    ctx.LineTo(new Point(rx + 1, ry), false, false);
                    ctx.LineTo(new Point(rx + 1, ry + 1), false, false);
                    ctx.LineTo(new Point(rx, ry + 1), false, false);
                }
            }
        }
        geom.Freeze();
        group.Children.Add(new GeometryDrawing(fg, null, geom));
        group.Freeze();
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private static void AppendBits(List<bool> bits, int val, int len)
    {
        for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0);
    }

    private static void DrawFunctionPatterns(bool[,] m, bool[,] fn, VersionSpec spec)
    {
        int n = spec.Size;
        // Timing patterns
        for (int i = 0; i < n; i++)
        {
            SetFn(m, fn, 6, i, i % 2 == 0);
            SetFn(m, fn, i, 6, i % 2 == 0);
        }
        // Finder patterns (3 угла)
        DrawFinder(m, fn, 3, 3, n);
        DrawFinder(m, fn, n - 4, 3, n);
        DrawFinder(m, fn, 3, n - 4, n);

        // Alignment patterns (V2..V5)
        foreach (int cy in spec.AlignCenters)
        {
            foreach (int cx in spec.AlignCenters)
            {
                if ((cx == 6 && cy == 6) || (cx == 6 && cy == n - 7) || (cx == n - 7 && cy == 6)) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        SetFn(m, fn, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        }

        // Резервируем зоны format info
        for (int i = 0; i <= 8; i++)
        {
            if (i < n) { fn[8, i] = true; fn[i, 8] = true; }
        }
        for (int i = 0; i < 8; i++)
        {
            fn[8, n - 1 - i] = true;
            fn[n - 1 - i, 8] = true;
        }
        SetFn(m, fn, 8, n - 8, true); // Dark module
    }

    private static void DrawFinder(bool[,] m, bool[,] fn, int cx, int cy, int n)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx, y = cy + dy;
                if (x < 0 || y < 0 || x >= n || y >= n) continue;
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                bool dark = dist != 2 && dist != 4;
                SetFn(m, fn, x, y, dark);
            }
        }
    }

    private static void SetFn(bool[,] m, bool[,] fn, int x, int y, bool dark)
    {
        m[y, x] = dark;
        fn[y, x] = true;
    }

    private static void PlaceDataBits(bool[,] m, bool[,] fn, byte[] data, int n)
    {
        int bitIdx = 0;
        int totalBits = data.Length * 8;
        bool upward = true;
        for (int right = n - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int step = 0; step < n; step++)
            {
                int y = upward ? n - 1 - step : step;
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    if (fn[y, x]) continue;
                    bool dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    m[y, x] = dark;
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(bool[,] m, bool[,] fn, int n, int mask)
    {
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                if (fn[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                    _ => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                };
                if (invert) m[y, x] = !m[y, x];
            }
        }
    }

    private static void DrawFormatBits(bool[,] m, int n, int mask)
    {
        // Level L = 01 (bits 4..3), mask = bits 2..0
        int data = (0b01 << 3) | (mask & 7);
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        // Первая копия вокруг левого-верхнего finder
        for (int i = 0; i <= 5; i++) m[i, 8] = GetBit(bits, i);
        m[7, 8] = GetBit(bits, 6);
        m[8, 8] = GetBit(bits, 7);
        m[8, 7] = GetBit(bits, 8);
        for (int i = 9; i < 15; i++) m[8, 14 - i] = GetBit(bits, i);

        // Вторая копия
        for (int i = 0; i < 8; i++) m[8, n - 1 - i] = GetBit(bits, i);
        for (int i = 8; i < 15; i++) m[n - 15 + i, 8] = GetBit(bits, i);
        m[n - 8, 8] = true;
    }

    private static bool GetBit(int v, int idx) => ((v >> idx) & 1) != 0;

    private static int PenaltyScore(bool[,] m, int n)
    {
        int penalty = 0;
        for (int y = 0; y < n; y++)
        {
            int run = 1;
            for (int x = 1; x < n; x++)
            {
                if (m[y, x] == m[y, x - 1]) { run++; if (run == 5) penalty += 3; else if (run > 5) penalty++; }
                else run = 1;
            }
        }
        for (int x = 0; x < n; x++)
        {
            int run = 1;
            for (int y = 1; y < n; y++)
            {
                if (m[y, x] == m[y - 1, x]) { run++; if (run == 5) penalty += 3; else if (run > 5) penalty++; }
                else run = 1;
            }
        }
        for (int y = 0; y < n - 1; y++)
            for (int x = 0; x < n - 1; x++)
                if (m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1])
                    penalty += 3;
        return penalty;
    }

    private static byte[] ComputeReedSolomon(byte[] data, int eccLen)
    {
        byte[] gen = new byte[eccLen + 1];
        gen[0] = 1;
        for (int i = 0; i < eccLen; i++)
        {
            byte factor = ExpTable[i];
            for (int j = i + 1; j >= 1; j--)
                gen[j] = (byte)(gen[j] ^ GfMul(gen[j - 1], factor));
        }

        byte[] rem = new byte[eccLen];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, eccLen - 1);
            rem[eccLen - 1] = 0;
            for (int i = 0; i < eccLen; i++)
                rem[i] = (byte)(rem[i] ^ GfMul(gen[i + 1], factor));
        }
        return rem;
    }

    private static byte[] BuildExpTable()
    {
        var exp = new byte[512];
        int v = 1;
        for (int i = 0; i < 255; i++)
        {
            exp[i] = (byte)v;
            v <<= 1;
            if ((v & 0x100) != 0) v ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) exp[i] = exp[i - 255];
        return exp;
    }

    private static byte[] BuildLogTable(byte[] exp)
    {
        var log = new byte[256];
        for (int i = 0; i < 255; i++) log[exp[i]] = (byte)i;
        return log;
    }

    private static byte GfMul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : ExpTable[LogTable[a] + LogTable[b]];
}
