using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

public static class WorkbenchHooks
{
    private static readonly ConditionalWeakTable<PipelineView, OutputWorkbench> Workbenches = new();
    private static readonly ConditionalWeakTable<PixelHistoryView, OutputWorkbench> EmbeddedPixelHistories = new();
    private static readonly ConditionalWeakTable<GpuBaseDocument, BrowserHost> BrowserHosts = new();
    private static readonly ConditionalWeakTable<TextureViewer, TextureKey> PresentedTextures = new();
    private static readonly ConditionalWeakTable<GpuResourceView, PipelineItem> TrackedResources = new();

    private sealed class BrowserHost
    {
        public Dictionary<string, Border> Holders { get; } = new();
        public OutputWorkbench? Owner { get; set; }

        public void Connect()
        {
            foreach (var (title, holder) in Holders)
                holder.Child = title switch
                {
                    "纹理浏览" => Owner?.Browser.View,
                    "事件浏览器" => Owner?.Navigation.EventView,
                    "资源时间线" => Owner?.Navigation.TimelineView,
                    _ => null
                };
        }
    }

    public static bool IsWorkbenchPane(StateView view) =>
        view.ViewSource?.Title is "纹理浏览" or "事件浏览器" or "资源时间线";

    public static void AttachWorkbenchPane(StateView view)
    {
        if (!IsWorkbenchPane(view) || OutputWorkbench.FindTemplateGrid(view) is not { } grid)
            return;
        var title = view.ViewSource.Title;
        var host = BrowserHosts.GetOrCreateValue(view.Document);
        if (host.Holders.TryGetValue(title, out var previous))
        {
            if (previous.Parent == grid) return;
            previous.Child = null;
        }
        if (view.TopToolBars != null) view.TopToolBars.Visibility = Visibility.Collapsed;
        if (view.BottomToolBars != null) view.BottomToolBars.Visibility = Visibility.Collapsed;
        foreach (UIElement element in grid.Children) element.Visibility = Visibility.Collapsed;
        var holder = new Border();
        holder.SetResourceReference(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        Grid.SetRowSpan(holder, Math.Max(1, grid.RowDefinitions.Count));
        Grid.SetColumnSpan(holder, Math.Max(1, grid.ColumnDefinitions.Count));
        grid.Children.Add(holder);
        host.Holders[title] = holder;
        host.Connect();
    }

    internal static void DetachBrowser(GpuBaseDocument document, OutputWorkbench workbench)
    {
        if (BrowserHosts.TryGetValue(document, out var host) && ReferenceEquals(host.Owner, workbench))
        {
            host.Owner = null;
            host.Connect();
        }
    }

    public static void TexturePresented(TextureViewer viewer, TextureKey key)
    {
        PresentedTextures.Remove(viewer);
        if (key != null) PresentedTextures.Add(viewer, key);
    }

    internal static bool IsCurrentTexture(TextureViewer viewer, uint gpuId, PipelineItem item) =>
        PresentedTextures.TryGetValue(viewer, out var key) && (uint)key.GpuId == gpuId &&
        key.ApiObjId == item.ReferencePoint.EngineDesc.Id && key.Binding == item.ReferencePoint.EngineSlot.Binding;

    internal static void TrackResource(GpuResourceView viewer, PipelineItem? item)
    {
        TrackedResources.Remove(viewer);
        if (item != null) TrackedResources.Add(viewer, item);
    }

    public static object? GetTrackedFactory(GpuResourceView viewer, object? factory) =>
        factory ?? (TrackedResources.TryGetValue(viewer, out var item) ? item : null);

    internal static void RegisterPixelHistory(PixelHistoryView view, OutputWorkbench owner) => EmbeddedPixelHistories.Add(view, owner);
    public static bool IsEmbeddedPixelHistory(PixelHistoryView view) => EmbeddedPixelHistories.TryGetValue(view, out _);

    public static bool NavigatePixelHistory(PixelHistoryView view, uint gpuId, PixGpuResourceSlot slot, Tuple<ulong, uint>? pixel)
    {
        if (!EmbeddedPixelHistories.TryGetValue(view, out var owner)) return false;
        if (gpuId != uint.MaxValue && view.Document.GpuWorkCollection[gpuId] != null)
            owner.NavigatePixelHistory(gpuId, slot, pixel);
        return true;
    }

    public static void Attach(PipelineView view)
    {
        if (view.ViewSource?.Title != "输出（Output）" || view.Document is not GpuCaptureDocument)
            return;

        if (!Workbenches.TryGetValue(view, out var workbench))
        {
            workbench = new OutputWorkbench(view);
            Workbenches.Add(view, workbench);
            var host = BrowserHosts.GetOrCreateValue(view.Document);
            foreach (var holder in host.Holders.Values) holder.Child = null;
            host.Owner = workbench;
            host.Connect();
        }
        workbench.InstallTemplate();
    }

    public static void SelectionChanged(PipelineView view)
    {
        if (Workbenches.TryGetValue(view, out var workbench))
            workbench.SelectionChanged();
    }

    public static void ResourcesReady(PipelineView view, ActiveResourceListRequest request)
    {
        if (Workbenches.TryGetValue(view, out var workbench))
            workbench.ResourcesReady(request);
    }

    public static void NavigateToSlot(PipelineView view, PixGpuResourceSlot slot)
    {
        if (Workbenches.TryGetValue(view, out var workbench))
            workbench.NavigateToSlot(slot);
    }

    public static void BindingSelected(PipelineView view, GpuPipelineResource? resource)
    {
        if (resource != null && !view.IsWorkInProgress && Workbenches.TryGetValue(view, out var workbench))
            workbench.BindingSelected(resource.Slot);
    }
}
