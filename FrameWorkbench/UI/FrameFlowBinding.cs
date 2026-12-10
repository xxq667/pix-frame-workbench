using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace FrameWorkbench;

internal sealed record SlotPosition(string Binding, string Stage, long Space, long Index);
internal sealed record TextureViewRange(uint Mip, uint Mips, uint Slice, uint Slices, uint Samples);
internal sealed record BufferViewRange(ulong Offset, ulong Length);
internal sealed record SampleBinding(string Kind, string Slot, string Role, string Format, long Width, long Height,
    SlotPosition? Position = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    TextureViewRange? View = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    BufferViewRange? Bytes = null)
{
    public static SampleBinding From(PipelineItem item)
    {
        var native = item.ReferencePoint.EngineSlot;
        var slot = TextureBrowser.SlotName(native);
        var image = TextureBrowser.IsImage(item);
        var desc = item.ReferencePoint.EngineDesc;
        var view = desc.Image;
        bool imageView = image && (view.Dimension == ImageDimension.IMAGE_DIMENSION_2D ||
            view.Dimension == ImageDimension.IMAGE_DIMENSION_UNKNOWN && view.Width > 0 && view.Height > 0 &&
            view.Depth == 1 && view.MaxMipLevelCount == 1);
        return new(image ? "Texture" : "Buffer", slot, IsOutput(native.Binding) ? "Output" : "Input",
            TextureBrowser.Format(item), image ? Math.Max(1u, view.ViewWidth != 0 ? view.ViewWidth : view.Width) : 0,
            image ? Math.Max(1u, view.ViewHeight != 0 ? view.ViewHeight : view.Height) : 0,
            new(native.Binding.ToString(), native.Stage.Type.ToString(), (long)native.Space, (long)native.Index),
            imageView &&
                view.ViewDimension is ImageDimension.IMAGE_DIMENSION_2D or ImageDimension.IMAGE_DIMENSION_UNKNOWN &&
                (view.VisibleMipCount > 0 || view.MaxMipLevelCount == 1) && (view.VisibleArraySize > 0 || view.Depth <= 1)
                ? new(view.MostDetailedMip, Math.Max(1u, view.VisibleMipCount), view.FirstArraySlice,
                    Math.Max(1u, view.VisibleArraySize), Math.Max(1u, view.MultisampleFragments)) : null,
            !image && desc.Buffer.OffsetBytes >= 0 && desc.Buffer.Stride > 0 && desc.Buffer.ElementCount > 0
                ? new((ulong)desc.Buffer.OffsetBytes, (ulong)desc.Buffer.Stride * desc.Buffer.ElementCount) : null);
    }

    internal static bool IsOutput(PixBufferBinding binding) => binding is PixBufferBinding.PIX_BINDING_RTV
        or PixBufferBinding.PIX_BINDING_BACKBUFFER or PixBufferBinding.PIX_BINDING_DEPTH or PixBufferBinding.PIX_BINDING_UAV
        or PixBufferBinding.PIX_BINDING_UAV_FROM_DESCRIPTOR_HEAP or PixBufferBinding.PIX_BINDING_COPY_DST
        or PixBufferBinding.PIX_BINDING_RESOLVE_DST or PixBufferBinding.PIX_BINDING_STENCIL
        or PixBufferBinding.PIX_BINDING_STREAM_OUTPUT or PixBufferBinding.PIX_BINDING_BUILD_DST
        or PixBufferBinding.PIX_BINDING_UAV_COUNTER_BUFFER;

    internal static bool IsInput(PipelineItem item) => TextureBrowser.IsInput(item) ||
        item.ReferencePoint.EngineSlot.Binding is PixBufferBinding.PIX_BINDING_COPY_SRC or PixBufferBinding.PIX_BINDING_RESOLVE_SRC
            or PixBufferBinding.PIX_BINDING_BUILD_SRC or PixBufferBinding.PIX_BINDING_INDIRECT_ARGS or PixBufferBinding.PIX_BINDING_INDIRECT_COUNT ||
        item.ReferencePoint.EngineDesc.Type == PixGpuResourceType.PIX_GPU_RESOURCE_BUFFER &&
            item.ReferencePoint.EngineSlot.Binding is PixBufferBinding.PIX_BINDING_CONSTANT or PixBufferBinding.PIX_BINDING_CBV_FROM_DESCRIPTOR_HEAP;

    public bool Matches(PipelineItem item)
    {
        var actual = From(item);
        return Kind == actual.Kind && (Role == actual.Role || Role == "Output" && Position?.Binding == "PIX_BINDING_NONE") && Format == actual.Format &&
            (Position != null ? Position == actual.Position : Slot == actual.Slot) && (View == null || View == actual.View) &&
            (Bytes == null || Bytes == actual.Bytes);
    }
}
