using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FrameWorkbench;

internal static class PixRenderComparison
{
    private const int MaxPixels = 8_400_000;
    private const int MaxDimension = 8192;
    private const int MaxFileBytes = 150 * 1024 * 1024;
    private const int DdsHeader = 148;
    private const string NativePng = " · native PNG";

    internal enum PixelFormat { Bgra8, Rgba16Float, Rgba32Float, R11G11B10Float, Rgba8, R10G10B10A2, Rgba16Code }

    internal sealed record Input(PixExportReceipt Reference, string File, string Stage, string Context,
        int Width, int Height, int Left, int Top, int RegionWidth, int RegionHeight, PixelFormat Format)
    {
        internal bool Linear => Format is not (PixelFormat.Bgra8 or PixelFormat.Rgba16Code);
    }

    private static int Stride(PixelFormat format) => format switch
    {
        PixelFormat.Rgba16Float or PixelFormat.Rgba16Code => 8,
        PixelFormat.Rgba32Float => 16,
        _ => 4,
    };

    internal static void ValidateReference(PixExportReceipt reference, string stage)
    {
        string extension = Path.GetExtension(reference.FileName);
        if (reference.Kind != "texture" || reference.Bytes <= 0 || reference.Bytes > MaxFileBytes)
            throw new ArgumentException("请选择受支持大小的 PIX 原生纹理导出。");
        if (stage == "display-srgb")
        {
            string format = reference.Source.Format;
            if (extension != ".png" || !format.EndsWith(NativePng, StringComparison.Ordinal) ||
                format[..^NativePng.Length] is not ("R8G8B8A8_UNORM" or "R8G8B8A8_UNORM_SRGB" or
                    "B8G8R8A8_UNORM" or "B8G8R8A8_UNORM_SRGB" or "B8G8R8X8_UNORM" or "B8G8R8X8_UNORM_SRGB"
                    or "R10G10B10A2_UNORM" or "R16G16B16A16_UNORM"))
                throw new ArgumentException("显示对比需要已确认 SDR sRGB 的原生 8 位或 16 位颜色 PNG。");
        }
        else if (stage is not ("scene-linear" or "final-linear") || extension != ".dds")
            throw new ArgumentException("线性对比要求原生浮点 DDS 参考。");
    }

    internal static async Task<Input> Stage(string folder, PixExportReceipt reference, JsonObject arguments, CancellationToken token)
    {
        string stage = arguments["stage"]!.GetValue<string>();
        ValidateReference(reference, stage);
        string name = stage == "display-srgb" ? "reference-native.png" : "reference-native.dds";
        string file = Path.Combine(folder, name);
        await PixExportStore.CopyVerified(Path.Combine(PixExportStore.Folder(reference.JobId), reference.FileName),
            file, reference, token).ConfigureAwait(false);
        await using var stream = System.IO.File.OpenRead(file);
        byte[] header = new byte[stage == "display-srgb" ? 29 : DdsHeader];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int width, height;
        var format = PixelFormat.Bgra8;
        if (stage == "display-srgb")
        {
            bool highPrecision = reference.Source.Format is "R10G10B10A2_UNORM · native PNG" or "R16G16B16A16_UNORM · native PNG";
            if (header[0] != 0x89 || !header.AsSpan(1, 7).SequenceEqual("PNG\r\n\u001a\n"u8) ||
                !header.AsSpan(12, 4).SequenceEqual("IHDR"u8) || header[24] != (highPrecision ? 16 : 8) || header[25] is not (2 or 6))
                throw new InvalidDataException("PNG 通道或存储位深与原生导出视图不符。");
            if (highPrecision) format = PixelFormat.Rgba16Code;
            width = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4));
        }
        else
        {
            int Field(int position) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(position, 4));
            width = Field(16);
            height = Field(12);
            format = Field(128) switch
            {
                2 => PixelFormat.Rgba32Float,
                10 => PixelFormat.Rgba16Float,
                26 => PixelFormat.R11G11B10Float,
                _ => PixelFormat.Bgra8,
            };
            if (!header.AsSpan(0, 4).SequenceEqual("DDS "u8) || Field(4) != 124 || Field(76) != 32 ||
                !header.AsSpan(84, 4).SequenceEqual("DX10"u8) || Field(132) != 3 || (Field(136) & 4) != 0 ||
                Field(140) != 1 || format == PixelFormat.Bgra8 || ((Field(8) & 8) != 0 && Field(20) != (long)width * Stride(format)))
                throw new InvalidDataException("线性参考要求单张 2D RGBA16F、RGBA32F 或 R11G11B10_FLOAT DDS，读取基准 mip。");
        }
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension || (long)width * height > MaxPixels)
            throw new InvalidDataException("对比支持最多 840 万像素。请检查参考图的尺寸。");
        if (stage != "display-srgb" && stream.Length < DdsHeader + (long)width * height * Stride(format))
            throw new InvalidDataException("DDS 的基准 mip 数据不完整。");
        int[] region = arguments["region"] is JsonArray bounds
            ? bounds.Select(value => value!.GetValue<int>()).ToArray() : [0, 0, width, height];
        if (region[2] < 1 || region[3] < 1 || region[0] + region[2] > width || region[1] + region[3] > height)
            throw new ArgumentException("对比区域超出参考图的像素范围。");
        return new Input(reference, name, stage, arguments["referenceContext"]!.GetValue<string>(), width, height,
            region[0], region[1], region[2], region[3], format);
    }

    internal static async Task<JsonObject> Compare(Input input, string folder, JsonObject receipt, CancellationToken token)
    {
        string nativeRender = input.Linear ? "observed.rgba32f" : "observed.png";
        var render = receipt["observation"] as JsonObject;
        if (render?["file"]?.GetValue<string>() != nativeRender || render["stage"]?.GetValue<string>() != input.Stage ||
            render["width"]?.GetValue<int>() != input.Width || render["height"]?.GetValue<int>() != input.Height)
            throw new InvalidDataException("UE 出图回执与所选阶段或尺寸不符。");
        string observedPath = Path.Combine(folder, nativeRender);
        await using var observed = System.IO.File.OpenRead(observedPath);
        if (observed.Length is <= 0 or > MaxFileBytes || Convert.ToHexString(await SHA256.HashDataAsync(observed, token)) !=
            render["sha256"]?.GetValue<string>()?.ToUpperInvariant())
            throw new InvalidDataException("UE 出图文件与回执不符。");
        observed.Position = 0;
        await using var reference = System.IO.File.OpenRead(Path.Combine(folder, input.File));
        if (Convert.ToHexString(await SHA256.HashDataAsync(reference, token)) != input.Reference.Sha256)
            throw new InvalidDataException("对比参考的原生导出已变化。");
        reference.Position = input.Linear ? DdsHeader : 0;
        byte[] before, after;
        if (!input.Linear)
        {
            before = DecodePng(reference, input.Width, input.Height, input.Format == PixelFormat.Rgba16Code);
            after = DecodePng(observed, input.Width, input.Height);
        }
        else
        {
            int pixels = input.Width * input.Height;
            if (observed.Length != pixels * 16L)
                throw new InvalidDataException("UE 线性 RGBA32F 数据长度与回执不符。");
            before = new byte[pixels * Stride(input.Format)];
            after = new byte[pixels * 16];
            await reference.ReadExactlyAsync(before, token).ConfigureAwait(false);
            await observed.ReadExactlyAsync(after, token).ConfigureAwait(false);
        }
        return Measure(input, before, after, folder, token);
    }

    private readonly record struct Rgb(float R, float G, float B)
    {
        internal bool Finite => float.IsFinite(R) && float.IsFinite(G) && float.IsFinite(B);
    }

    private static JsonObject Measure(Input input, byte[] before, byte[] after, string folder, CancellationToken token)
    {
        int count = input.RegionWidth * input.RegionHeight;
        var errors = new double[count];
        var reference = new byte[count * 4];
        var rendered = new byte[count * 4];
        var difference = new byte[count * 4];
        int valid = 0, worstX = input.Left, worstY = input.Top;
        double sum = 0, squares = 0, worst = -1;
        bool linear = input.Linear;
        var observedFormat = linear ? PixelFormat.Rgba32Float : PixelFormat.Bgra8;
        double heatScale = linear ? 1.0 : 0.25;
        for (int y = 0; y < input.RegionHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < input.RegionWidth; x++)
            {
                int pixel = (y + input.Top) * input.Width + x + input.Left;
                int target = (y * input.RegionWidth + x) * 4;
                Rgb left = Pixel(before, pixel, input.Format);
                Rgb right = Pixel(after, pixel, observedFormat);
                PreviewRgb(reference, target, left, linear);
                PreviewRgb(rendered, target, right, linear);
                if (!left.Finite || !right.Finite)
                {
                    Paint(difference, target, 255, 0, 255);
                    continue;
                }
                double r = Math.Abs((double)left.R - right.R), g = Math.Abs((double)left.G - right.G),
                    b = Math.Abs((double)left.B - right.B);
                double maximum = Math.Max(r, Math.Max(g, b));
                errors[valid++] = maximum;
                sum += r + g + b;
                squares += r * r + g * g + b * b;
                if (maximum > worst)
                {
                    worst = maximum;
                    worstX = x + input.Left;
                    worstY = y + input.Top;
                }
                double intensity = Math.Min(maximum / heatScale, 1.0);
                Paint(difference, target, (byte)(255 * Math.Min(2 * intensity, 1.0)), (byte)(255 * Math.Max(2 * intensity - 1.0, 0)), 0);
            }
        }
        Array.Sort(errors, 0, valid);
        var images = new JsonObject();
        foreach (var (name, rgb) in new[] { ("reference", reference), ("render", rendered), ("difference", difference) })
        {
            token.ThrowIfCancellationRequested();
            var source = BitmapSource.Create(input.RegionWidth, input.RegionHeight, 96, 96, PixelFormats.Bgra32,
                null, rgb, input.RegionWidth * 4);
            byte[] png = ChatAnnotation.Encode(source);
            string nameOnDisk = name + ".png";
            System.IO.File.WriteAllBytes(Path.Combine(folder, nameOnDisk), png);
            images[name] = new JsonObject { ["file"] = nameOnDisk, ["sha256"] = ChatStore.Hash(png) };
        }
        return JsonSerializer.SerializeToNode(new
        {
            input.Stage, input.Context, input.Width, input.Height, region = new[] { input.Left, input.Top, input.RegionWidth, input.RegionHeight },
            reference = input.Reference, referenceFile = input.File, referenceFormat = input.Format.ToString(), images,
            metricSpace = linear ? "recorded-linear-rgb" : "srgb-code-values-0-to-1",
            displayPrecision = linear ? null : new { referenceContainerBits = input.Format == PixelFormat.Rgba16Code ? 16 : 8,
                observedBits = 8, encoding = "reported-by-caller", transferApplied = false },
            alignment = "reported-by-caller", channels = "RGB", validPixels = valid, nonFinitePixels = count - valid,
            meanAbsoluteError = valid == 0 ? (double?)null : sum / (3.0 * valid),
            rootMeanSquareError = valid == 0 ? (double?)null : Math.Sqrt(squares / (3.0 * valid)),
            maxAbsoluteError = valid == 0 ? (double?)null : worst,
            p95PixelMaxRgbError = Percentile(errors, valid, .95), p99PixelMaxRgbError = Percentile(errors, valid, .99),
            worstPixel = valid == 0 ? null : new[] { worstX, worstY },
            differenceScale = heatScale, differenceLegend = "black zero, red midway, yellow at or above scale, magenta non-finite",
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
    }

    private static double? Percentile(double[] sorted, int count, double fraction)
    {
        if (count == 0) return null;
        double position = (count - 1) * fraction;
        int lower = (int)position;
        return sorted[lower] + (sorted[(int)Math.Ceiling(position)] - sorted[lower]) * (position - lower);
    }

    private static Rgb Pixel(byte[] pixels, int index, PixelFormat format, int offset = 0)
    {
        int position = offset + index * Stride(format);
        if (format == PixelFormat.Rgba16Code)
            return new Rgb(BitConverter.ToUInt16(pixels, position) / 65535f, BitConverter.ToUInt16(pixels, position + 2) / 65535f,
                BitConverter.ToUInt16(pixels, position + 4) / 65535f);
        if (format == PixelFormat.Rgba32Float)
            return new Rgb(BitConverter.ToSingle(pixels, position), BitConverter.ToSingle(pixels, position + 4),
                BitConverter.ToSingle(pixels, position + 8));
        if (format == PixelFormat.Rgba16Float)
            return new Rgb((float)BitConverter.ToHalf(pixels, position), (float)BitConverter.ToHalf(pixels, position + 2),
                (float)BitConverter.ToHalf(pixels, position + 4));
        if (format == PixelFormat.R11G11B10Float)
        {
            var rgb = DecodeR11G11B10(BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(position, 4)));
            return new Rgb(rgb.R, rgb.G, rgb.B);
        }
        if (format == PixelFormat.Rgba8)
            return new Rgb(pixels[position] / 255f, pixels[position + 1] / 255f, pixels[position + 2] / 255f);
        if (format == PixelFormat.R10G10B10A2)
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(position, 4));
            return new Rgb((bits & 1023) / 1023f, ((bits >> 10) & 1023) / 1023f, ((bits >> 20) & 1023) / 1023f);
        }
        return new Rgb(pixels[position + 2] / 255f, pixels[position + 1] / 255f, pixels[position] / 255f);
    }

    internal static byte[] PreviewColorTargetDds(byte[] dds, CancellationToken token)
    {
        int Field(int position) => BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(position, 4));
        if (dds.Length < DdsHeader || dds.Length > MaxFileBytes || !dds.AsSpan(0, 4).SequenceEqual("DDS "u8) ||
            Field(4) != 124 || Field(76) != 32 || !dds.AsSpan(84, 4).SequenceEqual("DX10"u8) ||
            Field(132) != 3 || (Field(136) & 4) != 0 || Field(140) != 1)
            throw new InvalidDataException("RT 预览需要单张 2D DX10 DDS。");
        int dxgi = Field(128), height = Field(12), width = Field(16);
        var format = dxgi switch
        {
            2 => PixelFormat.Rgba32Float,
            10 => PixelFormat.Rgba16Float,
            24 => PixelFormat.R10G10B10A2,
            26 => PixelFormat.R11G11B10Float,
            28 or 29 => PixelFormat.Rgba8,
            87 or 88 or 91 or 93 => PixelFormat.Bgra8,
            _ => throw new InvalidDataException($"RT 预览暂未支持 DXGI 格式 {dxgi}。"),
        };
        int stride = Stride(format);
        long pixels = (long)width * height;
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension || pixels > MaxPixels ||
            ((Field(8) & 8) != 0 && Field(20) != (long)width * stride) || dds.Length < DdsHeader + pixels * stride)
            throw new InvalidDataException("RT 的 DDS 基准 Mip 尺寸或数据无效。");
        bool linear = dxgi is not (29 or 91 or 93);
        var mapped = new byte[pixels * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int pixel = y * width + x;
                PreviewRgb(mapped, pixel * 4, Pixel(dds, pixel, format, DdsHeader), linear);
            }
        }
        return ChatAnnotation.Encode(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, mapped, width * 4));
    }

    internal sealed record TargetDelta(int ChangedPixels, int PixelCount, int MaxRgbCodeDelta)
    {
        internal bool DisplayMatches => ChangedPixels <= PixelCount / 10_000 && MaxRgbCodeDelta <= 4;
    }

    internal static TargetDelta CompareTargetPreviews(byte[] expected, byte[] actual, CancellationToken token)
    {
        var reference = ChatAnnotation.Decode(expected);
        int width = reference.PixelWidth, height = reference.PixelHeight;
        using var expectedPng = new MemoryStream(expected, writable: false);
        using var observedPng = new MemoryStream(actual, writable: false);
        byte[] a = DecodePng(expectedPng, width, height), b = DecodePng(observedPng, width, height);
        int changed = 0, largest = 0;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                int max = Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2])));
                if (max > 0) changed++;
                largest = Math.Max(max, largest);
            }
        }
        return new(changed, width * height, largest);
    }

    internal static (float R, float G, float B) DecodeR11G11B10(uint bits)
    {
        // DXGI R11G11B10_FLOAT uses the unsigned half-float exponent with 6/6/5 fraction bits.
        static float Channel(uint value, int fractionBits)
        {
            uint mask = (1u << (fractionBits + 5)) - 1;
            ushort half = (ushort)((value & mask) << (10 - fractionBits));
            return (float)BitConverter.UInt16BitsToHalf(half);
        }
        return (Channel(bits, 6), Channel(bits >> 11, 6), Channel(bits >> 22, 5));
    }

    private static void PreviewRgb(byte[] pixels, int index, Rgb color, bool linear)
    {
        if (!color.Finite) { Paint(pixels, index, 255, 0, 255); return; }
        byte Channel(float value)
        {
            double clipped = Math.Clamp(value, 0, 1);
            double code = !linear ? clipped : clipped <= .0031308 ? 12.92 * clipped : 1.055 * Math.Pow(clipped, 1 / 2.4) - .055;
            return (byte)Math.Round(code * 255);
        }
        Paint(pixels, index, Channel(color.R), Channel(color.G), Channel(color.B));
    }

    private static void Paint(byte[] pixels, int index, byte r, byte g, byte b)
    {
        pixels[index] = b;
        pixels[index + 1] = g;
        pixels[index + 2] = r;
        pixels[index + 3] = 255;
    }

    internal static byte[] DecodePng(Stream source, int width, int height, bool highPrecision = false)
    {
        var decoder = new PngBitmapDecoder(source, BitmapCreateOptions.IgnoreColorProfile |
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count != 1 || decoder.Frames[0].PixelWidth != width || decoder.Frames[0].PixelHeight != height)
            throw new InvalidDataException("出图与参考图的分辨率不一致。");
        var frame = decoder.Frames[0];
        if (highPrecision)
        {
            if (frame.Format != PixelFormats.Rgba64 && frame.Format != PixelFormats.Rgb48)
                throw new InvalidDataException("PNG 解码未保留原始 16 位通道。");
            var rgba = new byte[checked(width * height * 8)];
            if (frame.Format == PixelFormats.Rgba64) frame.CopyPixels(rgba, width * 8, 0);
            else
            {
                var rgb = new byte[checked(width * height * 6)];
                frame.CopyPixels(rgb, width * 6, 0);
                for (int i = 0; i < width * height; i++)
                {
                    Buffer.BlockCopy(rgb, i * 6, rgba, i * 8, 6);
                    rgba[i * 8 + 6] = rgba[i * 8 + 7] = 255;
                }
            }
            return rgba;
        }
        if (frame.Format.BitsPerPixel > 32)
            throw new InvalidDataException("检测到高位深 PNG，无法作为 8 位图对比。");
        var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[width * height * 4];
        image.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    internal static byte[] Preview(string folder, JsonObject result, string image, CancellationToken token)
    {
        var selected = result["comparison"]?["images"]?[image];
        string name = image + ".png";
        if (image is not ("reference" or "render" or "difference") || selected?["file"]?.GetValue<string>() != name)
            throw new ArgumentException("找不到该对比预览。");
        using var source = System.IO.File.OpenRead(Path.Combine(folder, name));
        if (source.Length is <= 0 or > MaxFileBytes || Convert.ToHexString(SHA256.HashData(source)) != selected["sha256"]?.GetValue<string>())
            throw new InvalidDataException("对比预览与作业回执不符。");
        token.ThrowIfCancellationRequested();
        source.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = source;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        var region = result["comparison"]!["region"]!;
        if (region[2]!.GetValue<int>() >= region[3]!.GetValue<int>()) bitmap.DecodePixelWidth = Math.Min(1400, region[2]!.GetValue<int>());
        else bitmap.DecodePixelHeight = Math.Min(1400, region[3]!.GetValue<int>());
        bitmap.EndInit();
        return ChatAnnotation.Encode(bitmap);
    }
}
