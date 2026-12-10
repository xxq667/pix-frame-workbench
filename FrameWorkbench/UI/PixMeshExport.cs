using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using Microsoft.PIX;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal sealed record PixMeshAttribute(MeshRequest Mesh, int FirstComponent = 0, MeshRequest? TangentSign = null);

internal static class PixMeshExport
{
    private const int D3DPrimitiveTriangleList = 4;

    internal static (byte[] Bytes, string[] Attributes, string[] Missing) CreateGlb(
        MeshRequest mesh, IReadOnlyDictionary<string, PixMeshAttribute> streams, CancellationToken token)
    {
        var info = mesh.VSInputMeshInfo;
        if (info.Primitive != D3DPrimitiveTriangleList
            || mesh.MeshData.PositionBuffer is not byte[] positions || info.VertexCount is 0 or > 500_000)
            throw new InvalidOperationException("当前网格导出需要 PIX 可读取的三角形列表和有效顶点数。");
        int components = (DXGI_FORMAT)info.PositionFormat switch
        {
            DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT => 3,
            DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => 4,
            _ => throw new InvalidOperationException("网格导出支持 float3 和 float4 位置输入。"),
        };
        uint stride = info.VertexBufferStrides[info.PositionSlot];
        uint positionBytes = (uint)(components * 4);
        if (info.PositionOffset + (ulong)positionBytes > stride ||
            (info.VertexCount - 1) * (ulong)stride + info.PositionOffset + positionBytes > (ulong)positions.Length)
            throw new InvalidDataException("PIX 位置流的字节范围不完整。");

        bool indexed = info.IndexBuffer != 0;
        uint indexCount = indexed ? info.IndexCount : 0;
        if ((indexed ? indexCount : info.VertexCount) % 3 != 0 || indexed && (indexCount is 0 or > 1_500_000))
            throw new InvalidOperationException("PIX 未提供完整的三角形列表索引。");

        float[] min = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];
        float[] max = [float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
        int vertexBytes = (int)info.VertexCount * 12;
        byte[] payload = new byte[vertexBytes + (int)indexCount * 4];
        for (uint v = 0; v < info.VertexCount; v++)
        {
            token.ThrowIfCancellationRequested();
            var point = positions.AsSpan((int)(v * (ulong)stride + info.PositionOffset), (int)positionBytes);
            if (components == 4 && BinaryPrimitives.ReadSingleLittleEndian(point[12..]) != 1.0f)
                throw new InvalidOperationException("float4 位置的 W 值需要显式转换后才能作为 GLB 位置。");
            for (int c = 0; c < 3; c++)
            {
                float coordinate = BinaryPrimitives.ReadSingleLittleEndian(point[(c * 4)..]);
                if (!float.IsFinite(coordinate))
                    throw new InvalidDataException("PIX 位置流含有非有限值。");
                min[c] = Math.Min(min[c], coordinate);
                max[c] = Math.Max(max[c], coordinate);
            }
            point[..12].CopyTo(payload.AsSpan((int)v * 12));
        }

        if (indexed)
        {
            uint indexStride = info.IndexStride;
            if (indexStride is not (2 or 4) || mesh.MeshData.IndexBuffer is not byte[] indices ||
                indexCount * indexStride > indices.Length)
                throw new InvalidDataException("PIX 索引流的字节范围不完整。");
            for (uint i = 0; i < indexCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var input = indices.AsSpan((int)(i * indexStride));
                uint index = indexStride == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(input) : BinaryPrimitives.ReadUInt32LittleEndian(input);
                if (index >= info.VertexCount)
                    throw new InvalidDataException("PIX 索引超出可验证的顶点范围。");
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(vertexBytes + (int)i * 4), index);
            }
        }

        var bufferViews = new List<object> { new { buffer = 0, byteOffset = 0, byteLength = vertexBytes, target = 34962 } };
        var accessors = new List<object> { new { bufferView = 0, componentType = 5126, count = info.VertexCount, type = "VEC3", min, max } };
        var attributes = new Dictionary<string, int> { ["POSITION"] = 0 };
        var primitive = new Dictionary<string, object> { ["attributes"] = attributes, ["mode"] = 4 };
        if (indexed)
        {
            bufferViews.Add(new { buffer = 0, byteOffset = vertexBytes, byteLength = (int)indexCount * 4, target = 34963 });
            accessors.Add(new { bufferView = 1, componentType = 5125, count = indexCount, type = "SCALAR" });
            primitive["indices"] = 1;
        }
        using var binary = new MemoryStream();
        binary.Write(payload);
        var missing = new List<string>();
        foreach (string name in new[] { "NORMAL", "TANGENT" }.Concat(Enumerable.Range(0, 8).Select(index => "TEXCOORD_" + index)))
        {
            if (!streams.TryGetValue(name, out var stream) || name == "TANGENT" && !attributes.ContainsKey("NORMAL") ||
                !TryAttribute(name, stream, info.VertexCount, token, out var attribute, out int width))
            {
                if (name is "NORMAL" or "TANGENT" or "TEXCOORD_0" || streams.ContainsKey(name)) missing.Add(name);
                continue;
            }
            attributes[name] = accessors.Count;
            accessors.Add(new { bufferView = bufferViews.Count, componentType = 5126, count = info.VertexCount, type = "VEC" + width });
            bufferViews.Add(new { buffer = 0, byteOffset = checked((int)binary.Length), byteLength = attribute.Length, target = 34962 });
            binary.Write(attribute);
        }
        payload = binary.ToArray();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            asset = new { version = "2.0", generator = "PIX Frame Workbench" }, scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } }, nodes = new[] { new { mesh = 0 } },
            meshes = new[] { new { primitives = new[] { primitive } } }, buffers = new[] { new { byteLength = payload.Length } },
            bufferViews, accessors, extras = new { missingAttributes = missing, source = "PIX input assembler", transforms = "not captured" },
        });
        int jsonBytes = (json.Length + 3) & ~3;
        using var output = new MemoryStream(28 + jsonBytes + payload.Length);
        using var writer = new BinaryWriter(output);
        writer.Write(0x46546C67u); // glTF
        writer.Write(2u);
        writer.Write(28 + jsonBytes + payload.Length);
        writer.Write(jsonBytes);
        writer.Write(0x4E4F534Au); // JSON
        writer.Write(json);
        for (int i = json.Length; i < jsonBytes; i++) writer.Write((byte)' ');
        writer.Write(payload.Length);
        writer.Write(0x004E4942u); // BIN
        writer.Write(payload);
        return (output.ToArray(), attributes.Keys.ToArray(), missing.ToArray());
    }

    private static bool TryAttribute(string name, PixMeshAttribute attribute, uint count, CancellationToken token,
        out byte[] bytes, out int width)
    {
        width = name == "TANGENT" ? 4 : name == "NORMAL" ? 3 : 2;
        bytes = [];
        int readWidth = attribute.TangentSign != null ? 3 : width;
        var stream = VertexStream.Read(attribute.Mesh, count, attribute.FirstComponent, readWidth);
        var sign = attribute.TangentSign == null ? null : VertexStream.Read(attribute.TangentSign, count, 3, 1);
        if (stream == null || attribute.TangentSign != null && sign == null)
            return false;
        var result = new byte[checked((int)count * width * sizeof(float))];
        Span<float> values = stackalloc float[4];
        for (uint vertex = 0; vertex < count; vertex++)
        {
            token.ThrowIfCancellationRequested();
            for (int component = 0; component < width; component++)
            {
                values[component] = sign != null && component == 3 ? sign.Component(vertex, 0) : stream.Component(vertex, component);
                if (!float.IsFinite(values[component])) return false;
            }
            if (width > 2)
            {
                float length = MathF.Sqrt(values[0] * values[0] + values[1] * values[1] + values[2] * values[2]);
                if (!(length > 0) || !float.IsFinite(length) || width == 4 && values[3] is not (-1f or 1f))
                    return false;
                for (int component = 0; component < 3; component++) values[component] /= length;
            }
            for (int component = 0; component < width; component++)
                BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(((int)vertex * width + component) * sizeof(float)), values[component]);
        }
        bytes = result;
        return true;
    }

    private sealed record VertexStream(byte[] Buffer, uint Stride, uint Offset, int ByteWidth, DXGI_FORMAT Format)
    {
        internal static VertexStream? Read(MeshRequest mesh, uint count, int first, int width)
        {
            var info = mesh.VSInputMeshInfo;
            if (info.VertexCount != count || info.PositionSlot is < 0 or >= 32 || mesh.MeshData.PositionBuffer is not byte[] buffer)
                return null;
            var format = (DXGI_FORMAT)info.PositionFormat;
            var (components, byteWidth) = format switch
            {
                DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT => (2, 4),
                DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT => (3, 4),
                DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => (4, 4),
                DXGI_FORMAT.DXGI_FORMAT_R16G16_FLOAT => (2, 2),
                DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT or DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_SNORM => (4, 2),
                DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_SNORM => (4, 1),
                _ => (0, 0),
            };
            uint stride = info.VertexBufferStrides[info.PositionSlot];
            uint size = (uint)((first + width) * byteWidth);
            if (components < first + width || info.PositionOffset + (ulong)size > stride ||
                (count - 1) * (ulong)stride + info.PositionOffset + size > (ulong)buffer.Length)
                return null;
            return new(buffer, stride, info.PositionOffset + (uint)(first * byteWidth), byteWidth, format);
        }

        internal float Component(uint vertex, int component)
        {
            var element = Buffer.AsSpan((int)(vertex * (ulong)Stride + Offset + (ulong)(component * ByteWidth)), ByteWidth);
            return Format switch
            {
                DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_SNORM => Math.Max(-1, unchecked((sbyte)element[0]) / 127f),
                DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_SNORM => Math.Max(-1, BinaryPrimitives.ReadInt16LittleEndian(element) / 32767f),
                _ when ByteWidth == 2 => (float)BinaryPrimitives.ReadHalfLittleEndian(element),
                _ => BinaryPrimitives.ReadSingleLittleEndian(element),
            };
        }
    }
}
