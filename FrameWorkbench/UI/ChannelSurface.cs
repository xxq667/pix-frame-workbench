using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FrameWorkbench;

internal enum ChannelMode { Native, Code, Unorm, Snorm, Linear, Normal, ReconstructZ, Oct, Invert, Square, Field }
internal enum ChannelDomain { Auto, Unsigned, Signed }
internal sealed record ChannelRecipe(string Swizzle = "RGB", ChannelMode Mode = ChannelMode.Native,
    ChannelDomain Domain = ChannelDomain.Auto, bool FlipY = false, int Offset = 0, int Bits = 1, int? Highlight = null)
{
    internal string Formula => Mode switch
    {
        ChannelMode.Native => "视图数值",
        ChannelMode.Code => "原始分量码值 · 显示按位宽缩放",
        ChannelMode.Unorm => "无符号码 / (2ⁿ − 1)",
        ChannelMode.Snorm => "按补码解释 · max(−1, 有符号码 / (2ⁿ⁻¹ − 1))",
        ChannelMode.Linear => "sRGB 传输函数逆变换 · 从原始 UNORM 读取一次，A 不变",
        ChannelMode.Normal => "归一化 XYZ · 预览为 N × 0.5 + 0.5",
        ChannelMode.ReconstructZ => "Z = √max(0, 1 − X² − Y²) · 假设正半球",
        ChannelMode.Oct => "Z = 1 − |X| − |Y| · 折叠负半球后归一化",
        ChannelMode.Invert => "1 − 视图分量",
        ChannelMode.Square => "视图分量 × 视图分量",
        _ => $"无符号码右移 {Offset} 位 · 取低 {Bits} 位"
    };
    internal bool IsNormal => Mode is ChannelMode.Normal or ChannelMode.ReconstructZ or ChannelMode.Oct;
    internal string Label => $"{Swizzle} · {Formula}" + (IsNormal ? $" · {Domain}" + (FlipY ? " · 翻转 Y" : "") : "") +
        (Highlight is { } mask ? $" · 码值 {mask}" : "");
    // Keep the identity of a signal independent of controls left over from another mode.
    internal ChannelRecipe Canonical => this with
    {
        Domain = IsNormal ? Domain : ChannelDomain.Auto, FlipY = IsNormal && FlipY,
        Offset = Mode == ChannelMode.Field ? Offset : 0, Bits = Mode == ChannelMode.Field ? Bits : 1
    };
}

internal readonly record struct SampleArea(int X, int Y, int Width, int Height)
{
    public override string ToString() => $"({X}, {Y}) {Width} × {Height}";
    public bool Fits(int w, int h) => X >= 0 && Y >= 0 && Width > 0 && Height > 0 && Width <= w - X && Height <= h - Y;
}

internal record ChannelStatistics(int Total, int Valid, float Min, float Median, float Max, int[]? Counts);

// A raw PIX DDS, never the color-mapped frame-flow PNG. Channel masks use the
// original field bits, even for signed or sRGB views. All pixel offsets are view-local.
internal sealed class ChannelSurface
{
    private enum Storage { Unorm, Srgb, Snorm, UInt, Half, Float, PackedFloat }
    private sealed record Layout(string Name, Storage Kind, params int[] Bits);
    private static readonly Dictionary<int, Layout> Formats = new()
    {
        [2] = new("R32G32B32A32_FLOAT", Storage.Float, 32,32,32,32),
        [10] = new("R16G16B16A16_FLOAT", Storage.Half, 16,16,16,16),
        [11] = new("R16G16B16A16_UNORM", Storage.Unorm, 16,16,16,16),
        [13] = new("R16G16B16A16_SNORM", Storage.Snorm, 16,16,16,16),
        [16] = new("R32G32_FLOAT", Storage.Float, 32,32),
        [24] = new("R10G10B10A2_UNORM", Storage.Unorm, 10,10,10,2),
        [26] = new("R11G11B10_FLOAT", Storage.PackedFloat, 11,11,10),
        [28] = new("R8G8B8A8_UNORM", Storage.Unorm, 8,8,8,8),
        [29] = new("R8G8B8A8_UNORM_SRGB", Storage.Srgb, 8,8,8,8),
        [30] = new("R8G8B8A8_UINT", Storage.UInt, 8,8,8,8),
        [31] = new("R8G8B8A8_SNORM", Storage.Snorm, 8,8,8,8),
        [34] = new("R16G16_FLOAT", Storage.Half, 16,16),
        [35] = new("R16G16_UNORM", Storage.Unorm, 16,16),
        [37] = new("R16G16_SNORM", Storage.Snorm, 16,16),
        [40] = new("D32_FLOAT", Storage.Float, 32),
        [41] = new("R32_FLOAT", Storage.Float, 32),
        [49] = new("R8G8_UNORM", Storage.Unorm, 8,8),
        [50] = new("R8G8_UINT", Storage.UInt, 8,8),
        [51] = new("R8G8_SNORM", Storage.Snorm, 8,8),
        [54] = new("R16_FLOAT", Storage.Half, 16),
        [55] = new("D16_UNORM", Storage.Unorm, 16),
        [56] = new("R16_UNORM", Storage.Unorm, 16),
        [57] = new("R16_UINT", Storage.UInt, 16),
        [61] = new("R8_UNORM", Storage.Unorm, 8),
        [62] = new("R8_UINT", Storage.UInt, 8),
        [63] = new("R8_SNORM", Storage.Snorm, 8),
    };
    private static readonly float[] Linear8 = Enumerable.Range(0, 256).Select(i => Srgb(i / 255f)).ToArray();
    private readonly byte[] bytes;
    private readonly Layout layout;
    private readonly int header, stride, pitch;
    private readonly int[] offsets;
    internal int Width { get; }
    internal int Height { get; }
    internal uint ResourceMip { get; init; }
    internal int ByteCount => bytes.Length;
    internal ReadOnlyMemory<byte> NativeDds => bytes;
    internal int Components => layout.Bits.Length;
    internal string Format => layout.Name;
    internal string ViewExplanation => layout.Kind switch
    {
        Storage.Srgb => "RGB 转线性，A 按 UNORM 读取",
        Storage.Snorm => "SNORM · 预览将 [−1,1] 映射为 [0,1]",
        Storage.Unorm => "UNORM · 码值 / (2ⁿ − 1)",
        Storage.UInt => "UINT · 预览按位宽缩放",
        _ => "浮点 · 预览裁剪到 [0,1]，读数保留原值"
    };
    internal int BitWidth(int channel) => layout.Bits[channel];
    internal bool HasCodes => layout.Kind is Storage.Srgb or Storage.Unorm or Storage.Snorm or Storage.UInt;
    internal bool IsSigned => layout.Kind is Storage.Snorm or Storage.Half or Storage.Float;
    internal string OriginalChannels => "RGB"[..Math.Min(3, Components)];
    internal SampleArea All => new(0, 0, Width, Height);

    internal ChannelSurface(byte[] data, string? expected = null, long width = 0, long height = 0)
    {
        int I(int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
        if (data.Length < 128 || !data.AsSpan(0, 4).SequenceEqual("DDS "u8) || I(4) != 124 || I(76) != 32 ||
            (I(112) & 0x20fe00) != 0 || I(24) is < 0 or > 1 || I(28) is < 0 or > 1)
            throw new InvalidDataException("无法唯一定位二维单层 DDS。请使用 PIX 原生查看。");
        int dxgi;
        if (data.AsSpan(84, 4).SequenceEqual("DX10"u8))
        {
            header = 148;
            if (data.Length < header || (I(80) & 4) == 0 || I(132) != 3 || (I(136) & 4) != 0 || I(140) != 1)
                throw new InvalidDataException("无法唯一定位 DX10 DDS 的二维子资源。");
            dxgi = I(128);
        }
        else
        {
            // PIX writes legacy DDS headers where a lossless mapping exists. In
            // particular, RG8 uses L8A8 masks and RGBA16_SNORM is D3DFMT_Q16W16V16U16.
            header = 128;
            dxgi = (I(80), I(84), I(88), I(92), I(96), I(100), (uint)I(104)) switch
            {
                (0x20000, 0, 8, 0xff, 0, 0, 0) => 61,
                (0x20000, 0, 16, 0xffff, 0, 0, 0) => 56,
                (0x20001, 0, 16, 0xff, 0, 0, 0xff00) => 49,
                (0x41, 0, 32, 0xff, 0xff00, 0xff0000, 0xff000000) => 28,
                (4, 36, 0, 0, 0, 0, 0) => 11,
                (4, 110, 0, 0, 0, 0, 0) => 13,
                (4, 111, 0, 0, 0, 0, 0) => 54,
                (4, 112, 0, 0, 0, 0, 0) => 34,
                (4, 113, 0, 0, 0, 0, 0) => 10,
                (4, 114, 0, 0, 0, 0, 0) => 41,
                (4, 115, 0, 0, 0, 0, 0) => 16,
                (4, 116, 0, 0, 0, 0, 0) => 2,
                _ => throw new InvalidDataException("未识别的旧版 DDS 分量掩码或 FourCC，已停止解码。")
            };
        }
        if (!Formats.TryGetValue(dxgi, out var format))
            throw new InvalidDataException($"暂不支持该 DDS 格式（DXGI {dxgi}）。请用原生查看。");
        layout = format;
        if (expected != null && expected.Replace("DXGI_FORMAT_", "", StringComparison.Ordinal) != Format)
            throw new InvalidDataException($"绑定视图 {expected} 与 DDS {Format} 不一致，已停止解码。");
        bytes = data;
        Width = I(16);
        Height = I(12);
        if (Width is <= 0 or > 16384 || Height is <= 0 or > 16384 || (long)Width * Height > 16_777_216 ||
            width > 0 && width != Width || height > 0 && height != Height)
            throw new InvalidDataException("DDS 尺寸与绑定不符或超出 1677 万像素。");
        stride = layout.Bits.Sum() / 8;
        pitch = (I(8) & 8) != 0 ? I(20) : Width * stride;
        if (pitch < Width * stride || header + (long)pitch * Height != data.Length)
            throw new InvalidDataException("DDS 行距或像素长度与声明不符。");
        offsets = Enumerable.Range(0, Components).Select(i => layout.Bits.Take(i).Sum()).ToArray();
    }

    private static float Srgb(float x) => x <= .04045f ? x / 12.92f : MathF.Pow((x + .055f) / 1.055f, 2.4f);
    private uint Code(int p, int c)
    {
        int bits = layout.Bits[c], start = offsets[c];
        if ((bits & 7) != 0)
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p)) >> start & ((1u << bits) - 1);
        p += start >> 3;
        return bits switch
        {
            8 => bytes[p],
            16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(p)),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p))
        };
    }
    private static float Snorm(uint code, int bits)
    {
        int signed = (int)(code << (32 - bits)) >> (32 - bits);
        return Math.Max(-1, (float)signed / ((1 << (bits - 1)) - 1));
    }

    private float Value(int c, uint code, ChannelMode mode)
    {
        int bits = layout.Bits[c];
        if (mode == ChannelMode.Code) return code;
        if (mode == ChannelMode.Snorm) return Snorm(code, bits);
        if (mode == ChannelMode.Unorm) return (float)code / ((1 << bits) - 1);
        if (mode == ChannelMode.Linear || layout.Kind == Storage.Srgb)
        {
            float value = (float)code / ((1 << bits) - 1);
            return c == 3 ? value : bits == 8 ? Linear8[code] : Srgb(value);
        }
        return layout.Kind switch
        {
            Storage.Unorm => (float)code / ((1 << bits) - 1),
            Storage.Snorm => Snorm(code, bits),
            Storage.UInt => code,
            Storage.Half => (float)BitConverter.UInt16BitsToHalf((ushort)code),
            Storage.Float => BitConverter.UInt32BitsToSingle(code),
            // Unsigned 5-bit exponent, 6/5-bit mantissa, same bias as half.
            Storage.PackedFloat => (float)BitConverter.UInt16BitsToHalf((ushort)(code << (15 - bits))),
            _ => throw new InvalidDataException()
        };
    }

    internal sealed class Decoder
    {
        private readonly ChannelSurface surface;
        private readonly int first, second, third;
        private readonly bool signed, unsignedNormal;
        private readonly Vector3 divisor;
        internal ChannelRecipe Recipe { get; }
        internal int Levels { get; }
        internal int Channel => first;
        internal int Count => Recipe.IsNormal ? 3 : Recipe.Swizzle.Length;
        internal string Assumption => Recipe.IsNormal ? (unsignedNormal ? "输入 [0,1] × 2 − 1" : "输入 [−1,1]") : "";

        internal Decoder(ChannelSurface surface, ChannelRecipe recipe)
        {
            this.surface = surface;
            Recipe = recipe.Canonical;
            ChannelMode mode = recipe.Mode;
            if (!Enum.IsDefined(mode) || !Enum.IsDefined(recipe.Domain) || recipe.Swizzle is not { Length: > 0 and <= 3 } ||
                recipe.Swizzle.Any(c => !"RGBA"[..surface.Components].Contains(c)))
                throw new ArgumentException("请按当前视图选择 1 至 3 个分量，例如 R、BA、BGR。");
            int length = recipe.Swizzle.Length;
            if (mode == ChannelMode.Normal && length != 3 ||
                mode is ChannelMode.Oct or ChannelMode.ReconstructZ && length != 2 ||
                mode is ChannelMode.Field or ChannelMode.Invert or ChannelMode.Square && length != 1)
                throw new ArgumentException("RGB 法线需要三个分量，八面体和重建 Z 需要两个，位域、反相和平方需要一个。");
            if (!surface.HasCodes && mode is ChannelMode.Field or ChannelMode.Code or ChannelMode.Unorm or ChannelMode.Snorm or ChannelMode.Linear)
                throw new ArgumentException("该转换只适用于整数或定点分量。浮点纹理请选视图数值。");
            if (recipe.IsNormal && surface.layout.Kind == Storage.UInt)
                throw new ArgumentException("UINT 视图没有约定的法线输入范围，请先核实整数打包方式。");
            first = "RGBA".IndexOf(recipe.Swizzle[0]);
            second = length > 1 ? "RGBA".IndexOf(recipe.Swizzle[1]) : first;
            third = length > 2 ? "RGBA".IndexOf(recipe.Swizzle[2]) : first;
            int width = surface.BitWidth(first);
            if (mode == ChannelMode.Field && (recipe.Offset < 0 || recipe.Bits < 1 || recipe.Bits > width || recipe.Offset > width - recipe.Bits))
                throw new ArgumentException($"选中的分量只有 {width} 位。请调整起始位和位数。");
            Levels = mode == ChannelMode.Field ? 1 << recipe.Bits : surface.HasCodes && length == 1 ? 1 << width : 0;
            if (recipe.Highlight is { } code && (code < 0 || code >= Levels)) throw new ArgumentException("遮罩码值超出当前分量范围。");
            unsignedNormal = recipe.Domain == ChannelDomain.Unsigned || recipe.Domain == ChannelDomain.Auto && !surface.IsSigned;
            signed = recipe.IsNormal || mode == ChannelMode.Snorm || mode == ChannelMode.Native && surface.layout.Kind == Storage.Snorm;
            divisor = mode == ChannelMode.Field ? new Vector3(Levels - 1) :
                mode == ChannelMode.Code || surface.layout.Kind == Storage.UInt && mode == ChannelMode.Native
                ? new((1 << width) - 1, (1 << surface.BitWidth(second)) - 1, (1 << surface.BitWidth(third)) - 1)
                : Vector3.One;
        }

        private int CodeAt(int pos) => Recipe.Mode == ChannelMode.Field
            ? (int)(surface.Code(pos, first) >> Recipe.Offset) & (Levels - 1)
            : (int)surface.Code(pos, first);

        private float Get(int pos, int channel) => surface.Value(channel, surface.Code(pos, channel), Recipe.Mode);

        private float Scalar(float x) => Recipe.Mode switch
        {
            ChannelMode.Invert => 1 - x,
            ChannelMode.Square => x * x,
            _ => x
        };

        private Vector3 Decode(int pos)
        {
            if (Recipe.Mode == ChannelMode.Field) return new(CodeAt(pos));
            float x = Get(pos, first);
            if (Count == 1) return new(Scalar(x));
            float y = Get(pos, second), z = Recipe.Swizzle.Length == 3 ? Get(pos, third) : 0;
            if (!Recipe.IsNormal) return new(x, y, z);
            if (unsignedNormal) { x = 2 * x - 1; y = 2 * y - 1; z = 2 * z - 1; }
            if (Recipe.Mode == ChannelMode.ReconstructZ) z = MathF.Sqrt(Math.Max(0, 1 - x * x - y * y));
            if (Recipe.Mode == ChannelMode.Oct)
            {
                z = 1 - MathF.Abs(x) - MathF.Abs(y);
                float t = Math.Clamp(-z, 0f, 1f);
                x += x >= 0 ? -t : t;
                y += y >= 0 ? -t : t;
            }
            var n = new Vector3(x, Recipe.FlipY ? -y : y, z);
            return n.LengthSquared() > 0 ? Vector3.Normalize(n) : new(float.NaN);
        }

        internal Vector3 Sample(int x, int y) => Decode(surface.Address(x, y));
        internal string Inspect(int x, int y)
        {
            int p = surface.Address(x, y);
            string raw = string.Join("  ", Enumerable.Range(0, surface.Components).Select(i =>
            {
                uint bits = surface.Code(p, i);
                return $"{"RGBA"[i]}{surface.BitWidth(i)}={bits} (0x{bits:X})";
            }));
            Vector3 v = Decode(p);
            string decoded = string.Join("  ", Enumerable.Range(0, Count).Select(i => v[i].ToString("G7", CultureInfo.InvariantCulture)));
            if (Count == 1 && (Recipe.Mode == ChannelMode.Unorm ||
                Recipe.Mode == ChannelMode.Native && surface.layout.Kind == Storage.Unorm ||
                first == 3 && (Recipe.Mode == ChannelMode.Linear || Recipe.Mode == ChannelMode.Native && surface.layout.Kind == Storage.Srgb)))
                decoded = $"{surface.Code(p, first)} / {Levels - 1} = {decoded}";
            return $"({x}, {y})  {raw}\n{Recipe.Swizzle}  {decoded}";
        }

        internal BitmapSource Render(CancellationToken token, int exposure = 0)
        {
            token.ThrowIfCancellationRequested();
            if (exposure is < -12 or > 12) throw new ArgumentException("显示亮度应在 −12 至 +12 EV 之间。");
            float gain = MathF.ScaleB(1f, exposure);
            int w = surface.Width, h = surface.Height;
            byte[] result = GC.AllocateUninitializedArray<byte>(checked(w * h * 4));
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) };
            Parallel.For(0, h, options, y =>
            {
                int p = surface.header + y * surface.pitch, q = y * w * 4;
                for (int x = 0; x < w; x++, p += surface.stride, q += 4)
                {
                    Vector3 rgb;
                    if (Recipe.Highlight is { } mask) rgb = CodeAt(p) == mask ? Vector3.One : Vector3.Zero;
                    else
                    {
                        rgb = Decode(p) / divisor;
                        if (signed) rgb = rgb * .5f + new Vector3(.5f);
                        if (exposure != 0) rgb *= gain;
                        if (Count == 2) rgb.Z = 0;
                        if (!float.IsFinite(rgb.X) || !float.IsFinite(rgb.Y) || !float.IsFinite(rgb.Z)) rgb = new(1, 0, 1);
                    }
                    result[q] = Byte(rgb.Z); result[q + 1] = Byte(rgb.Y); result[q + 2] = Byte(rgb.X); result[q + 3] = 255;
                }
            });
            token.ThrowIfCancellationRequested();
            var output = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, result, w * 4);
            output.Freeze();
            return output;
            static byte Byte(float v) => (byte)Math.Clamp(v * 255 + .5f, 0f, 255f);
        }

        // Statistics always use unmasked decoded values. Discrete counts retain the original codes.
        internal ChannelStatistics Measure(SampleArea area, CancellationToken token)
        {
            if (!area.Fits(surface.Width, surface.Height)) throw new ArgumentException("选区超出当前纹理。");
            token.ThrowIfCancellationRequested();
            int total = area.Width * area.Height;
            // Half and packed floats also have a small, exact set of possible values.
            // Count their bit patterns internally without exposing float masks.
            if (surface.BitWidth(first) <= 16 && !Recipe.IsNormal) return MeasureCodes(area, total, token);
            var values = new float[total];
            int n = 0;
            for (int y = area.Y; y < area.Y + area.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                int pos = surface.Address(area.X, y);
                for (int x = 0; x < area.Width; x++, pos += surface.stride)
                {
                    float value = Decode(pos).X;
                    if (float.IsFinite(value)) values[n++] = value;
                }
            }
            if (n == 0) return new(total, 0, float.NaN, float.NaN, float.NaN, null);
            token.ThrowIfCancellationRequested();
            Array.Sort(values, 0, n);
            token.ThrowIfCancellationRequested();
            return new(total, n, values[0], (float)(((double)values[n / 2] + values[(n - 1) / 2]) / 2), values[n - 1], null);
        }

        // Rank the decoded levels, not the encoded bits. SNORM wraps at its sign bit,
        // while squaring or inverting a signal can change its ordering again.
        private ChannelStatistics MeasureCodes(SampleArea area, int total, CancellationToken token)
        {
            int[] counts = new int[Levels > 0 ? Levels : 1 << surface.BitWidth(first)];
            for (int y = area.Y; y < area.Y + area.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                int pos = surface.Address(area.X, y);
                for (int x = 0; x < area.Width; x++, pos += surface.stride)
                    counts[CodeAt(pos)]++;
            }
            var observed = new List<(float Value, int Count)>();
            int valid = 0;
            for (int code = 0; code < counts.Length; code++)
            {
                if (counts[code] == 0) continue;
                float value = Recipe.Mode == ChannelMode.Field ? code : Scalar(surface.Value(first, (uint)code, Recipe.Mode));
                if (!float.IsFinite(value)) continue;
                valid += counts[code];
                observed.Add((value, counts[code]));
            }
            if (valid == 0) return new(total, 0, float.NaN, float.NaN, float.NaN, null);
            observed.Sort(static (a, b) => a.Value.CompareTo(b.Value));
            token.ThrowIfCancellationRequested();
            int lower = (valid - 1) / 2, upper = valid / 2, before = 0;
            double median = 0;
            foreach (var (value, count) in observed)
            {
                if (before <= lower && lower < before + count) median = value;
                before += count;
                if (upper < before) { median = (median + value) / 2; break; }
            }
            return new(total, valid, observed[0].Value, (float)median, observed[^1].Value, Levels > 0 ? counts : null);
        }
    }
    private int Address(int x, int y)
    {
        if ((uint)x >= Width || (uint)y >= Height) throw new ArgumentOutOfRangeException(nameof(x));
        return header + y * pitch + x * stride;
    }
}
