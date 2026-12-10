using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace FrameWorkbench;

internal sealed partial class FrameFlowPanel
{
    private const int ExportWidth = 962;
    private const int ExportMaxHeight = 10_000;

    private async void Export()
    {
        if (exportRequest != null || diagram is not { } current || !navigation.IsCurrentFlow(current)) return;
        var dialog = new SaveFileDialog
        {
            Title = "保存帧渲染流程图", Filter = "PNG 图像 (*.png)|*.png", DefaultExt = ".png",
            FileName = Path.GetFileNameWithoutExtension(current.Name) + "-frame-flow.png",
        };
        if (dialog.ShowDialog(Window.GetWindow(View)) != true || !navigation.IsCurrentFlow(current)) return;
        var openTextures = mode == FrameFlowView.Full
            ? current.Stages.Where(stage => !moreCollapsedInFull.Contains(stage)).ToHashSet()
            : moreExpanded.ToHashSet();
        try { await ExportToFile(current, dialog.FileName, File.Exists(dialog.FileName), CancellationToken.None,
            mode, auxiliaryExpanded, expanded.ToHashSet(), openTextures); }
        catch (OperationCanceledException)
        { if (ReferenceEquals(current, diagram)) operationStatus.Text = "导出已取消"; }
        catch (Exception ex)
        { if (ReferenceEquals(current, diagram)) operationStatus.Text = $"导出失败 · {ex.Message}"; }
    }

    internal async Task<string[]> ExportToFile(FrameFlowDocument current, string path, bool replaceSingle,
        CancellationToken cancellation, FrameFlowView view = FrameFlowView.Full, bool includeAuxiliary = false,
        HashSet<FrameFlowStage>? expandedDetails = null, HashSet<FrameFlowStage>? expandedTextures = null)
    {
        if (exportRequest != null) throw new InvalidOperationException("当前流程图已有导出作业。");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(contextLifetime.Token, cancellation);
        exportRequest = request;
        visibleRequest?.Cancel();
        save.IsEnabled = false;
        cancelExport.Visibility = Visibility.Visible;
        var temporary = new List<string>();
        var presentation = current.Presentation;
        bool full = view == FrameFlowView.Full;
        var stages = presentation.Stages(current, view, includeAuxiliary).ToArray();
        try
        {
            var token = request.Token;
            var page = NewPage();
            bool auxiliaryHeaderAdded = false;
            uint? priorQueue = null;
            foreach (var (index, stage) in stages.Index())
            {
                token.ThrowIfCancellationRequested();
                operationStatus.Text = $"导出中 · 阶段 {index + 1}/{stages.Length}";
                bool auxiliary = !full && presentation.IsAuxiliary(stage);
                bool technical = full || expandedDetails?.Contains(stage) == true;
                var (main, more) = presentation.Media(stage);
                bool includeMore = expandedTextures?.Contains(stage) ?? full;
                var transfer = FrameFlowPresentation.ProcessEdges(stage).Length == 0 ? presentation.Transformation(current, stage) : null;
                if (transfer is { } pair && !main.Contains(pair.Output)) transfer = null;
                if (transfer is { } transform)
                {
                    main = main.Where(t => t != transform.Input && t != transform.Output).ToArray();
                    more = more.Where(t => t != transform.Input).ToArray();
                }

                var sections = main.Select(t => (Texture: t, Main: true))
                    .Concat((includeMore ? more : []).Select(t => (Texture: t, Main: false))).Chunk(8).ToArray();
                if (sections.Length == 0) sections = [[]];
                foreach (var (part, chunk) in sections.Index())
                {
                    var primary = chunk.Where(t => t.Main).Select(t => t.Texture).ToArray();
                    var textures = chunk.Where(t => !t.Main).Select(t => t.Texture).ToArray();
                    bool startsQueue = auxiliary && !auxiliaryHeaderAdded || priorQueue != stage.Queue;
                    var (block, arrow) = await ExportStage(stage, primary, textures, part,
                        more.Length, technical, startsQueue, !startsQueue && part == 0, index + 1,
                        part == 0 ? transfer : null, token);
                    if (auxiliary && !auxiliaryHeaderAdded)
                    {
                        var group = new StackPanel();
                        group.Children.Add(AuxiliaryBlock());
                        group.Children.Add(block);
                        block = group;
                        auxiliaryHeaderAdded = true;
                    }
                    if (page.Children.Count > 1 && Measure(page, ExportWidth) + Measure(block, ExportWidth) > ExportMaxHeight)
                    {
                        await StagePage(page, token);
                        page = NewPage();
                        if (arrow != null) arrow.Visibility = Visibility.Collapsed;
                    }
                    page.Children.Add(block);
                    priorQueue = stage.Queue;
                }
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
            if (!full && presentation.AuxiliaryStages > 0 && !auxiliaryHeaderAdded)
            {
                var block = AuxiliaryBlock();
                if (page.Children.Count > 1 && Measure(page, ExportWidth) + Measure(block, ExportWidth) > ExportMaxHeight)
                {
                    await StagePage(page, token);
                    page = NewPage();
                }
                page.Children.Add(block);
            }
            await StagePage(page, token);
            token.ThrowIfCancellationRequested();

            string[] targets = temporary.Count == 1 ? [path] : PagePaths(path, temporary.Count);
            var committed = new List<string>();
            try
            {
                foreach (var (index, file) in temporary.Index())
                {
                    string target = targets[index];
                    File.Move(file, target, overwrite: temporary.Count == 1 && replaceSingle);
                    committed.Add(target);
                }
            }
            catch
            {
                if (temporary.Count > 1) foreach (var file in committed) DeleteTemporary(file);
                throw;
            }
            if (ReferenceEquals(current, diagram)) operationStatus.Text = targets.Length == 1
                ? $"已保存 · {targets[0]}" : $"已保存 {targets.Length} 张图 · {targets[0]}";
            return targets;
        }
        finally
        {
            foreach (var file in temporary) DeleteTemporary(file);
            cancelExport.Visibility = Visibility.Collapsed;
            exportRequest = null;
            save.IsEnabled = diagram != null;
            QueueVisiblePreviews();
        }

        StackPanel NewPage()
        {
            var page = new StackPanel();
            ApplyFlowTheme(page);
            var header = new StackPanel { Margin = new(16, 11, 16, 8) };
            header.Children.Add(Text(current.Title ?? current.Name, 21, bold: true));
            var summary = full ? current.Summary : FrameFlowPresentation.Outcome(current);
            if (summary is { Length: > 0 }) header.Children.Add(Text(summary));
            header.Children.Add(Text("原生动作覆盖 · " + presentation.Coverage(current, view, includeAuxiliary) + $" · 第 {temporary.Count + 1} 页"));
            header.Children.Add(Text(current.ReviewLabel, 13, bold: true));
            if (!current.AnalysisComplete)
                foreach (var finding in (current.Review ?? []).Take(3))
                    header.Children.Add(Muted($"队列 {finding.Queue} · 行 {finding.Index} · {finding.Message}"));
            if (presentation.Gaps.Length > 0) header.Children.Add(Text(string.Join("  ·  ", presentation.Gaps)));
            page.Children.Add(header);
            return page;
        }

        Border AuxiliaryBlock()
        {
            var block = Card(BuildAuxiliaryText(current));
            block.Margin = new(16, 2, 16, 5);
            return block;
        }

        async Task<(FrameworkElement Block, FrameworkElement? Arrow)> ExportStage(FrameFlowStage stage,
            FrameFlowTexture[] main, FrameFlowTexture[] textures, int part, int extra, bool technical, bool startsQueue,
            bool showArrow, int number, (FrameFlowTexture Input, FrameFlowTexture Output)? transfer, CancellationToken token)
        {
            var section = StageSection();
            var arrow = showArrow ? FlowArrow() : null;
            if (arrow != null) section.Children.Add(arrow);
            if (part > 0) section.Children.Add(Text($"GPU 队列 {stage.Queue} · {stage.Title}（续）", 13, bold: true));
            else if (startsQueue) section.Children.Add(Text($"GPU 队列 {stage.Queue}", 13, bold: true));

            var content = part == 0 ? BuildStageText(current, stage, full, number) : new StackPanel();
            var graph = part == 0 ? BuildFlowProcess(stage) : null;
            if (graph != null) content.Children.Add(graph);
            var previews = main.Concat(textures);
            if (transfer is { } pair) previews = previews.Concat([pair.Input, pair.Output]);
            var images = new Dictionary<FrameFlowTexture, FrameFlowPreview>();
            foreach (var item in previews.SelectMany(t => t.Before is { } before ? new[] { t, before } : [t]).Distinct())
            {
                token.ThrowIfCancellationRequested();
                var result = previewCache.GetValueOrDefault(item);
                if (result?.Image == null)
                {
                    result = await GetPreview(current, item, token);
                    if (result.Image != null) Remember(item, result);
                }
                images.Add(item, result);
            }

            if (transfer is { } process) content.Children.Add(TransferGrid(Visualize(process.Input, 218), Visualize(process.Output, 218)));
            AddMedia(content, main, Visualize);
            if (extra > 0)
            {
                var title = Muted($"更多纹理（{extra}）", 13);
                title.FontWeight = FontWeights.SemiBold;
                content.Children.Add(title);
                AddMedia(content, textures, Visualize);
            }
            if (part == 0 && technical)
            {
                AddTechnicalText(content, current, stage, full);
                AddHandoffs(content, current, stage);
                foreach (var proof in presentation.EvidenceActions(stage)) content.Children.Add(Muted(EvidenceActionLabel(proof)));
            }
            if (part == 0 && !full && transfer == null && graph == null) AddHandoffs(content, current, stage, showDetails: false);
            section.Children.Add(Card(content));
            return (section, arrow);

            FrameworkElement Visualize(FrameFlowTexture texture, int height) => TextureCard(texture, height,
                (snapshot, surface, image, status) => Paint(new Media(snapshot, surface, image, status), images[snapshot]));
        }

        async Task StagePage(StackPanel page, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int height = checked((int)Math.Ceiling(Measure(page, ExportWidth)));
            page.Arrange(new Rect(0, 0, ExportWidth, height));
            page.UpdateLayout();
            for (int top = 0; top < height; top += ExportMaxHeight)
            {
                token.ThrowIfCancellationRequested();
                int slice = Math.Min(height - top, ExportMaxHeight);
                var bitmap = new RenderTargetBitmap(ExportWidth, slice, 96, 96, PixelFormats.Pbgra32);
                if (slice == height) bitmap.Render(page);
                else
                {
                    var tile = new DrawingVisual();
                    using (var dc = tile.RenderOpen())
                        dc.DrawRectangle(new VisualBrush(page) { ViewboxUnits = BrushMappingMode.Absolute,
                            Viewbox = new Rect(0, top, ExportWidth, slice), Stretch = Stretch.Fill }, null,
                            new Rect(0, 0, ExportWidth, slice));
                    bitmap.Render(tile);
                }
                bitmap.Freeze();
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                temporary.Add(temp);
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = new FileStream(temp, FileMode.CreateNew);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    encoder.Save(stream);
                }, token);
            }
        }
    }

    private static double Measure(FrameworkElement element, double width)
    {
        element.Measure(new Size(width, double.PositiveInfinity));
        return element.DesiredSize.Height;
    }

    private static string[] PagePaths(string path, int count)
    {
        string stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var paths = Names(stem);
        return paths.Any(File.Exists) ? Names(stem + "-" + Guid.NewGuid().ToString("N")[..8]) : paths;

        string[] Names(string prefix) => Enumerable.Range(1, count).Select(i => $"{prefix}-{i:D3}.png").ToArray();
    }

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("PIX 流程图导出清理: {0}", ex.Message); }
    }
}
