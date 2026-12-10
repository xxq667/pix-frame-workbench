using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using Microsoft.PIX;
using Microsoft.PIX.Contracts;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;
using DXGI_FORMAT = Microsoft.PIX.DXGI_FORMAT;

namespace FrameWorkbench;

internal sealed record PixTexturePoint(int Mip, int Slice, int Depth, int Sample, int X, int Y)
{
    internal TextureSliceIndex Index => new() { mipmapLevel = Mip, arrayIndex = Slice, zSlice = Depth, sampleIndex = Sample };
}

internal sealed partial class EventNavigation
{
    private bool requestedPipelineStates;
    private static readonly JsonSerializerOptions RootSignatureJson = new()
    {
        IncludeFields = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private async Task WaitForPipelineStates(PsoManager manager, CancellationToken token)
    {
        if (manager.HasPipelineStates)
            return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Updated(object? sender, EventArgs args) => ready.TrySetResult();
        manager.PipelineStatesUpdated += Updated;
        try
        {
            if (!requestedPipelineStates)
            {
                requestedPipelineStates = true;
                if (!manager.RequiresAnalysis)
                    manager.RequestPsoList();
            }
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        }
        catch (TimeoutException) { }
        finally { manager.PipelineStatesUpdated -= Updated; }
    }

    private static object DescribePipelineState(PipelineStateSet pso, Mod mod, uint id)
    {
        var local = mod.IsLocalGpuIdValid && mod.LocalGpuId == id ? pso.LocalPipelineState : null;
        var effective = local ?? pso.GlobalPipelineState ?? pso.OriginalPipelineState;
        var source = local != null ? "local" : pso.GlobalPipelineState != null ? "global" : "captured";
        var apiObjectRef = pso.ApiObjectRef.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (effective.State is not GraphicsPipelineState { Desc: { } desc })
            return new { apiObjectRef, source, type = pso.PipelineStateType,
                rootSignature = DescribeRootSignature((effective.State as ComputePipelineState)?.Desc?.pRootSignature) };
        return new
        {
            apiObjectRef, source, type = pso.PipelineStateType, rootSignature = DescribeRootSignature(desc.pRootSignature),
            topologyType = desc.PrimitiveTopologyType.ToString(),
            inputs = desc.InputLayout?.pInputElementDescs?.Select(input => new
            {
                input.SemanticName, input.SemanticIndex, format = input.Format.ToString(), input.InputSlot,
                alignedByteOffset = input.AlignedByteOffset == uint.MaxValue ? (uint?)null : input.AlignedByteOffset,
                perInstance = input.InputSlotClass.ToString(), input.InstanceDataStepRate,
            }).ToArray(),
            targetFormats = desc.RTVFormats?.Take((int)Math.Min(desc.NumRenderTargets, 8)).Select(format => format.ToString()).ToArray(),
            depthFormat = desc.DSVFormat.ToString(),
            rasterizer = desc.RasterizerState is { } rasterizer ? new
            {
                fill = rasterizer.FillMode.ToString(), cull = rasterizer.CullMode.ToString(),
                rasterizer.FrontCounterClockwise, rasterizer.DepthClipEnable, rasterizer.DepthBias,
            } : null,
            depthStencil = desc.DepthStencilState is { } depth ? new
            {
                depth.DepthEnable, writeMask = depth.DepthWriteMask.ToString(), comparison = depth.DepthFunc.ToString(), depth.StencilEnable,
            } : null,
        };
    }

    private static JsonElement? DescribeRootSignature(D3D12_VERSIONED_ROOT_SIGNATURE_DESC? root)
    {
        object? Description<TParameter, TSampler>(IReadOnlyList<TParameter>? parameters, IReadOnlyList<TSampler>? samplers,
            D3D12_ROOT_SIGNATURE_FLAGS flags) => new
        {
            version = root!.Version.ToString(), flags = flags.ToString(),
            parameters = parameters?.Select((parameter, index) => new { index, parameter }).ToArray(),
            staticSamplers = samplers?.Take(32).ToArray(), staticSamplerCount = samplers?.Count,
        };
        object? description = root switch
        {
            { Desc_1_2: { } desc } => Description(desc.pParameters, desc.pStaticSamplers, desc.Flags),
            { Desc_1_1: { } desc } => Description(desc.pParameters, desc.pStaticSamplers, desc.Flags),
            { Desc_1_0: { } desc } => Description(desc.pParameters, desc.pStaticSamplers, desc.Flags),
            _ => null,
        };
        return description == null ? null : JsonSerializer.SerializeToElement(description, RootSignatureJson);
    }

    private static object? RootBinding(PipelineItem item)
    {
        var root = item.ReferencePoint.EngineRecord.Rs;
        if (root.Source != PixGpuResourceSource.PIX_FROM_RS) return null;
        return new
        {
            apiObjectId = root.RSApiObjectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            parameterIndex = root.ParameterIndex == uint.MaxValue ? (uint?)null : root.ParameterIndex,
            rangeIndex = root.RangeIndex == uint.MaxValue ? (uint?)null : root.RangeIndex,
            tableOffsetDwords = root.TableOffsetDW == uint.MaxValue ? (uint?)null : root.TableOffsetDW,
            descriptorHeapId = root.DescriptorHeapObjectId == 0 ? null : root.DescriptorHeapObjectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            descriptorHeapIndex = root.DescriptorHeapIndex < 0 ? (int?)null : root.DescriptorHeapIndex,
        };
    }

    private async Task<Dictionary<string, PixMeshAttribute>> ReadMeshAttributes(uint id, Mod mod, bool unrealLocal, CancellationToken token)
    {
        var manager = document.ModManager.PsoManager;
        await WaitForPipelineStates(manager, token);
        var states = manager.HasPipelineStates && manager.GetPsos(mod, out var list)
            ? list.Where(state => state.GpuIds?.Contains((GpuId)id) == true).Take(2).ToArray() : [];
        var result = new Dictionary<string, PixMeshAttribute>();
        if (states.Length != 1) return result;
        var pso = states[0];
        var local = mod.IsLocalGpuIdValid && mod.LocalGpuId == id ? pso.LocalPipelineState : null;
        var effective = local ?? pso.GlobalPipelineState ?? pso.OriginalPipelineState;
        if (effective.State is not GraphicsPipelineState { Desc.InputLayout.pInputElementDescs: { } layout })
            return result;
        var perVertex = layout.Where(input => input.InputSlotClass == D3D12_INPUT_CLASSIFICATION.D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA)
            .OrderBy(input => input.SemanticIndex);
        if (unrealLocal)
        {
            var unreal = perVertex.Where(input => string.Equals(input.SemanticName, "ATTRIBUTE", StringComparison.OrdinalIgnoreCase)).ToArray();
            var normal = await Optional(unreal.FirstOrDefault(input => input.SemanticIndex == 2));
            var tangent = await Optional(unreal.FirstOrDefault(input => input.SemanticIndex == 1));
            if (normal != null) result.Add("NORMAL", new(normal));
            if (normal != null && tangent != null) result.Add("TANGENT", new(tangent, TangentSign: normal));

            var slots = new HashSet<(int Slot, uint Offset)>();
            foreach (var input in unreal.Where(input => input.SemanticIndex is >= 4 and <= 7))
            {
                var mesh = await Optional(input);
                if (mesh == null) continue;
                var stream = mesh.VSInputMeshInfo;
                if (!slots.Add((stream.PositionSlot, stream.PositionOffset))) continue;
                uint uv = 2 * (input.SemanticIndex - 4);
                result.Add("TEXCOORD_" + uv, new(mesh));
                if ((DXGI_FORMAT)stream.PositionFormat is DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT or DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT)
                    result.Add("TEXCOORD_" + (uv + 1), new(mesh, FirstComponent: 2));
            }
            return result;
        }

        foreach (var input in perVertex)
        {
            string? attribute = input.SemanticName?.ToUpperInvariant() switch
            {
                "NORMAL" when input.SemanticIndex == 0 => "NORMAL",
                "TANGENT" when input.SemanticIndex == 0 => "TANGENT",
                "TEXCOORD" when input.SemanticIndex < 8 => "TEXCOORD_" + input.SemanticIndex,
                _ => null,
            };
            if (attribute == null || result.ContainsKey(attribute)) continue;
            if (await Optional(input) is { } mesh) result.Add(attribute, new(mesh));
        }
        return result;

        async Task<MeshRequest?> Optional(D3D12_INPUT_ELEMENT_DESC? input)
        {
            if (input?.SemanticName == null) return null;
            try { return await ReadMesh(id, input.SemanticName, input.SemanticIndex, token); }
            catch (InvalidOperationException) { return null; }
        }
    }

    private async Task<ShaderDataRequest> ReadShaderData(uint id, PipelineItem item, Mod mod, CancellationToken token)
    {
        var slot = item.ReferencePoint.EngineSlot;
        var record = document.ShaderManager.GetShaderRecord((GpuId)id, slot.Stage)
            ?? throw new InvalidOperationException("PIX 尚未提供该 Shader 的记录。");
        var request = new ShaderDataRequest(document, record.ID, slot.Index, (GpuId)id, slot.Stage, mod, null);
        token.ThrowIfCancellationRequested();
        document.RequestProcessor.Enqueue(request);
        try
        {
            await request.Task.WaitAsync(token);
            if (request.Result.Failed)
                throw new InvalidOperationException($"PIX 无法读取该 Shader 的元数据。HRESULT 0x{(int)request.Result:X8}");
            return request;
        }
        finally
        {
            if (!request.Task.IsCompleted) request.Cancel();
        }
    }

    private async Task<PixVsInputMeshInfo> ReadMeshInfo(uint id, string positionSemantic, CancellationToken token)
    {
        byte[] payload = new BlobBuilder().Append(id).AppendAsciiString(positionSemantic).Append(0u).ToBlob();
        var bytes = await Request(PixOpcode.PIX_OP_GET_MESH_INFO, payload, "PIX 未提供该事件的 IA 网格信息。", token);
        var parser = new BlobParser(bytes);
        if (!parser.ParseStruct<PixVsInputMeshInfo>(out var info))
            throw new InvalidDataException("PIX 返回的 IA 网格信息不完整。");
        return info;
    }

    private async Task<MeshRequest> ReadMesh(uint id, string semantic, uint semanticIndex, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new MeshRequest(document, (GpuId)id, semantic, semanticIndex, false, null);
        document.RequestProcessor.Enqueue(request);
        try
        {
            await request.Task.WaitAsync(token);
            if (request.Result.Failed || request.VSInputMeshInfo.PositionSlot is < 0 or >= 32)
                throw new InvalidOperationException("PIX 无法解析该位置语义的网格输入。");
            return request;
        }
        finally
        {
            if (!request.Task.IsCompleted) request.Cancel();
        }
    }

    private async Task<TextureObject3> ReadTexture(uint id, PipelineItem item, PixTexturePoint point, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = TextureBrowser.TextureReplay.Create(item, id);
        document.RequestProcessor.Enqueue(request);
        try
        {
            await request.Task.WaitAsync(token);
            if (request.Result.Failed || TextureBrowser.TextureReplay.GetTexture(request) is not { } texture || texture.Descriptor.IsEmpty)
                throw new InvalidOperationException($"PIX 无法读取该纹理绑定。HRESULT 0x{(int)request.Result:X8}");
            var format = texture.SelectedSliceFormat.format;
            var selected = texture.SelectTextureSlice(point.Index, format);
            if (selected.Failed || !texture.SelectedSliceIndex.Equals(point.Index))
                throw new ArgumentException("PIX 纹理 Mip、切片或样本超出绑定视图。");
            return texture;
        }
        finally
        {
            if (!request.Task.IsCompleted) request.Cancel();
        }
    }

    private static byte[] RenderTexturePng(TextureObject3 texture)
    {
        if (TextureBrowser.TextureReplay.Render(texture, 1200, 1200) is not BitmapSource bitmap)
            throw new InvalidOperationException("PIX 无法渲染该纹理格式的预览。");
        return ChatAnnotation.Encode(bitmap);
    }

    private static async Task<byte[]> SaveNativeTexture(TextureObject3 texture, bool png, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path = Path.Combine(Path.GetTempPath(), "PixFrameWorkbench-" + Guid.NewGuid().ToString("N") + (png ? ".png" : ".dds"));
        try
        {
            var result = texture.Save(path);
            if (result.Failed || !File.Exists(path) || new FileInfo(path).Length < (png ? 33 : 128) ||
                new FileInfo(path).Length > 128 * 1024 * 1024)
                throw new InvalidOperationException("PIX 无法在取证范围内保存此原生纹理视图。");
            var bytes = await File.ReadAllBytesAsync(path, token);
            if (png ? bytes[0] != 137 || !bytes.AsSpan(1, 7).SequenceEqual("PNG\r\n\u001a\n"u8)
                : !bytes.AsSpan(0, 4).SequenceEqual("DDS "u8))
                throw new InvalidDataException("PIX 导出的纹理文件头无效。");
            return bytes;
        }
        finally { File.Delete(path); }
    }

    private async Task<(PixPixelHistoryResultStatus Status, PixelModificationRecord[] Records)> ReadPixelHistory(
        uint id, PipelineItem item, PixTexturePoint point, CancellationToken token)
    {
        var image = item.ReferencePoint.EngineDesc.Image;
        // PIX texture-view indices are relative to the bound view. The replay pixel request uses resource indices.
        uint mip = checked(image.MostDetailedMip + (uint)point.Mip);
        uint slice = checked(image.FirstArraySlice + (uint)point.Slice);
        if (mip >= Math.Max(1u, image.MaxMipLevelCount) || (uint)point.Mip >= Math.Max(1u, image.VisibleMipCount)
            || (uint)point.Slice >= Math.Max(1u, image.VisibleArraySize)
            || (uint)point.Sample >= Math.Max(1u, image.MultisampleFragments)
            || (uint)point.Depth >= MipSize(image.ViewDepth, (uint)point.Mip)
            || (uint)point.X >= MipSize(image.Width, mip) || (uint)point.Y >= MipSize(image.Height, mip))
            throw new ArgumentException("像素坐标、Mip、切片或样本超出绑定视图。");
        var payload = new PixOpGetPixelHistory
        {
            GpuId = id, GpuResourceId = item.Resource!.EngineId, X = (uint)point.X, Y = (uint)point.Y, Z = (uint)point.Depth,
            mipLevel = mip, Slice = slice, Sample = (uint)point.Sample,
        };
        var response = await Request(PixOpcode.PIX_OP_GET_PIXEL_HISTORY, payload, "PIX 无法读取该像素的历史。", token);
        var parser = new BlobParser(response);
        if (!parser.ParseStruct<PixelHistoryHeader>(out var header) ||
            header.NumRecords > parser.BytesRemaining / Marshal.SizeOf<PixelModificationRecord>())
            throw new InvalidDataException("PIX 像素历史响应不完整。");
        var rows = new PixelModificationRecord[header.NumRecords];
        if (!parser.ParseStructArray(rows))
            throw new InvalidDataException("PIX 像素历史记录不完整。");
        return (header.ResultStatus, rows);

        static uint MipSize(uint size, uint mip) => Math.Max(1u, size >> (int)Math.Min(mip, 31));
    }

    private async Task<byte[]> ReadBuffer(uint id, PipelineItem item, CancellationToken token)
    {
        var reference = item.ReferencePoint;
        var desc = reference.EngineDesc;
        if (desc.Type != PixGpuResourceType.PIX_GPU_RESOURCE_BUFFER)
            throw new ArgumentException("该槽位没有可读取的 PIX 缓冲区。");
        bool constant = reference.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_CONSTANT;
        ulong viewBytes = (ulong)desc.Buffer.Stride * desc.Buffer.ElementCount;
        const int bufferLimit = 16 * 1024 * 1024;
        const int constantLimit = 64 * 1024;
        if (!constant && (viewBytes != 0 ? viewBytes : desc.SizeBytes) > bufferLimit)
            throw new ArgumentException("PIX 缓冲区绑定范围超过 16 MiB。");
        // PIX's native buffer viewer receives bytes starting at the bound view. A root CBV can
        // expose the remainder of its allocation, while one D3D12 constant buffer spans at most 64 KiB.
        var data = await Request(PixOpcode.PIX_OP_VIEW_BUFFER, new PixOpViewBuffer
        {
            GpuResourceId = desc.Id, ApiObjectId = desc.ApiRef, GpuId = id,
            Binding = reference.EngineSlot.Binding, Slot = reference.EngineSlot.Index,
        }, "PIX 无法读取该缓冲区绑定。", token);
        if (constant)
            return data.Length > constantLimit ? data[..constantLimit] : data;
        if (data.Length == 0 || data.Length > bufferLimit)
            throw new InvalidOperationException($"PIX 返回了 {data.Length:N0} 字节，超出缓冲区取证范围。");
        return data;
    }

    private Task<byte[]> Request<T>(PixOpcode opcode, T payload, string error, CancellationToken token) where T : struct
        => Request(opcode, new BlobBuilder().Append(payload).ToBlob(), error, token);

    private async Task<byte[]> Request(PixOpcode opcode, byte[] payload, string error, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new PixEvidenceRequest(document, opcode, payload);
        document.RequestProcessor.Enqueue(request);
        try
        {
            await request.Task.WaitAsync(token);
            if (request.Result.Failed || request.ResponseBlob is not { } data)
                throw new InvalidOperationException($"{error} HRESULT 0x{(int)request.Result:X8}");
            return data;
        }
        finally
        {
            if (!request.Task.IsCompleted) request.Cancel();
        }
    }

    private sealed class PixEvidenceRequest : EngineRequest<GpuBaseDocument>
    {
        internal PixEvidenceRequest(GpuBaseDocument document, PixOpcode opcode, byte[] payload) : base(document, isCacheCandidate: false)
        {
            RequestOpcode = opcode;
            RequestBlob = payload;
        }
    }
}
