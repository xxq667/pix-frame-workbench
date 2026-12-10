using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private async Task<FrameFlowTexture[]> PrecacheFlowMedia(FrameFlowDocument doc, CancellationToken token)
    {
        if (!FlowReplayReady) return [];
        var receipts = new List<FrameFlowTexture>();
        foreach (var parent in doc.Stages.SelectMany(s => doc.Presentation.Media(s).Main).Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (parent.Point is not { } point) continue;
            var channels = FrameFlowPanel.ChannelGroups(parent).Select(c => c.Channel == "rgb" ? "rgba" : c.Channel)
                .Where(c => c != parent.Channel).Distinct().ToArray();
            var slices = parent.VolumeDepth is > 1 and <= int.MaxValue and var count ?
                new[] { 0, (int)(count / 2), (int)(count - 1) }.Distinct().Where(z => z != point.Depth).ToArray() : [];
            if (channels.Length == 0 && slices.Length == 0) continue;
            try
            {
                var bindings = await GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(parent.Fact.Global).WaitAsync(token);
                var items = bindings?.Hr.Succeeded == true ? bindings.Items.Where(i => i.Resource?.EngineId == parent.Fact.Resource &&
                    i.ReferencePoint.EngineRecord.Bound != 0 && i.ReferencePoint.EngineRecord.Hr >= 0 && parent.Binding.Matches(i)).Take(2).ToArray() : [];
                if (items.Length != 1 || ExactFlowLocation(parent.Fact) == null) continue;
                var texture = await ReadTexture(parent.Fact.Global, items[0], point, token);
                foreach (string channel in channels) await Save(channel, point);
                foreach (int depth in slices)
                {
                    var slice = point with { Depth = depth };
                    var index = slice.Index;
                    if (texture.SelectTextureSlice(index, texture.SelectedSliceFormat.format).Succeeded &&
                        texture.SelectedSliceIndex.Equals(index))
                        await Save(parent.Channel, slice);
                }

                async Task Save(string channel, PixTexturePoint subresource)
                {
                    token.ThrowIfCancellationRequested();
                    var image = TextureBrowser.TextureReplay.RenderEvidence(texture, 640, 384, channel, parent.Range, out string mapping,
                        legacySrgb: parent.RendererVersion is > 0 and < 4);
                    if (image == null) return;
                    var png = ChatAnnotation.Encode(image);
                    string sha = ChatStore.Hash(png);
                    await WriteFlowAtomic(MediaFile(sha), png, token);
                    receipts.Add(parent with { Before = null, Channel = channel, Point = subresource, Mapping = mapping, Sha256 = sha });
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceInformation("PIX 流程图补充预览: {0}", e.Message); }
        }
        return receipts.DistinctBy(t => (t.Fact, t.Point, t.Channel, t.Range)).ToArray();
    }
}

internal sealed partial class FrameFlowPanel
{
    private void OpenVolume(FrameFlowDocument current, FrameFlowTexture texture, FrameworkElement anchor)
    {
        if (texture.VolumeDepth is not (> 1 and <= int.MaxValue) || texture.Point is not { } point ||
            !ReferenceEquals(current, diagram)) return;
        var panel = new StackPanel { Width = Math.Clamp(View.ActualWidth - 40, 270, 710) };
        ApplyFlowTheme(panel);
        var popup = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Center, StaysOpen = false, AllowsTransparency = true };
        var title = Text("", 15, bold: true);
        var surface = PreviewSurface(320);
        var image = new Image { Stretch = Stretch.Uniform };
        var status = Text("");
        var slider = new Slider { Minimum = 0, Maximum = (int)texture.VolumeDepth.Value - 1, Value = point.Depth,
            IsSnapToTickEnabled = true, TickFrequency = 1 };
        System.Windows.Automation.AutomationProperties.SetName(slider, "纹理深度切片");
        surface.Children.Add(image);
        panel.Children.Add(title);
        panel.Children.Add(surface);
        panel.Children.Add(status);
        panel.Children.Add(slider);
        var open = Button("在 PIX 中打开当前切片", "定位当前预览的纹理和精确深度", async () =>
        {
            using var target = CancellationTokenSource.CreateLinkedTokenSource(contextLifetime.Token);
            try { await navigation.OpenFlowTexture(current, Variant(), target.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { status.Text = ex.Message; }
            catch (OperationCanceledException) { }
        });
        panel.Children.Add(open);
        panel.Children.Add(Button("关闭", "关闭深度切片预览", () => popup.IsOpen = false));
        popup.Child = Card(panel);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(contextLifetime.Token);
        var registration = lifetime.Token.Register(() => _ = View.Dispatcher.BeginInvoke(() => popup.IsOpen = false));
        CancellationTokenSource? request = null;
        popup.Closed += (_, _) =>
        {
            request?.Cancel();
            registration.Dispose();
            lifetime.Dispose();
        };
        slider.ValueChanged += (_, _) => ReadSlice();
        popup.IsOpen = true;
        slider.Focus();
        ReadSlice();

        FrameFlowTexture Variant() => (int)slider.Value == point.Depth ? texture :
            texture with { Point = point with { Depth = (int)slider.Value }, Sha256 = null, Before = null };
        async void ReadSlice()
        {
            if (!popup.IsOpen) return;
            request?.Cancel();
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            request = pending;
            var variant = Variant();
            title.Text = $"{texture.Name} · 深度 {variant.Point!.Depth} / {slider.Maximum}";
            image.Source = null;
            status.Text = "正在读取切片…";
            try
            {
                var result = await GetPreview(current, variant, pending.Token);
                pending.Token.ThrowIfCancellationRequested();
                image.Source = result.Image;
                status.Text = result.Status ?? "";
            }
            catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(request, pending)) request = null; }
        }
    }
}
