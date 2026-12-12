using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    internal (uint? queue, string action, string stage) ChatEvent(uint id)
    {
        if (Resolve(id) is not { } loc)
            return (null, "", "");
        var stage = flowDocument?.Stages.FirstOrDefault(s =>
            s.Queue == loc.Context.Id && loc.Index >= s.First && loc.Index <= s.Last
        );
        return (
            loc.Context.Id,
            GetData(loc.Context)?.GetEvent(loc.Index)?.Name ?? "",
            stage == null ? "" : $"{stage.Title} · {stage.Summary}"
        );
    }

    internal void ChatNavigate(uint id)
    {
        if (Resolve(id) is not { } loc)
            throw new InvalidOperationException("当前捕获中找不到此事件。");
        FollowEventRequested?.Invoke();
        GoTo(loc);
    }

    internal async Task<string> ChatEvidence(ChatTarget target, CancellationToken token)
    {
        if (!document.IsAnalysisRunning || target.Event is not uint id)
            return "PIX 回放尚未就绪，只有事件信息。";
        var bindings = await GpuResourceManager
            .GetInstance(document)
            .GetPipelineResourcesAsync(id)
            .WaitAsync(TimeSpan.FromSeconds(12), token);
        var facts =
            bindings?.Hr.Succeeded == true
                ? bindings
                    .Items.Where(i =>
                        i.Resource != null
                        && i.ReferencePoint.EngineRecord.Bound != 0
                        && i.ReferencePoint.EngineRecord.Hr >= 0
                    )
                    .Take(96)
                    .Select(i => new
                    {
                        resource = i.Resource.EngineId,
                        name = TextureBrowser.Name(i),
                        binding = SampleBinding.From(i),
                    })
                    .ToArray()
                : null;
        var history = target.Texture is { } texture
            ? await ReadUsageHistory(texture.Resource, token)
            : null;
        var uses = history
            ?.Where(u => Resolve(u.Id) is { } mapped && mapped.Context.Id == u.Target.Context.Id && mapped.Index == u.Target.Index)
            .OrderByDescending(u => u.Target.Context.Id == target.Queue)
            .ThenBy(u => Math.Abs((long)u.Id - id))
            .Take(24)
            .OrderBy(u => u.Id)
            .Select(u => new
            {
                global = u.Id,
                queue = u.Target.Context.Id,
                index = u.Target.Index,
                access = u.Kind.ToString(),
                u.Name,
                u.Slot,
            })
            .ToArray();
        return JsonSerializer.Serialize(new { bindings = facts, resourceHistory = uses });
    }
}

internal sealed partial class OutputWorkbench
{
    private ChatPanel? chat;
    private Window? chatWindow;
    internal bool ChatFloating => chatWindow != null;

    private void ShowChat()
    {
        if (chatWindow != null)
        {
            chatWindow.Activate();
            return;
        }
        for (
            DependencyObject? parent = view;
            parent != null;
            parent = VisualTreeHelper.GetParent(parent)
        )
        {
            if (parent is not Microsoft.PIX.Docking.PixDockingManager dock)
                continue;
            var pane = dock.ContentElements.FirstOrDefault(p =>
                p.Title == "AI 对话" || p.Content is PixViewFrame { ViewSource.Title: "AI 对话" }
            );
            if (pane == null)
            {
                var browser = dock.ContentElements.FirstOrDefault(p =>
                    p.Title == "纹理浏览"
                    || p.Content is PixViewFrame { ViewSource.Title: "纹理浏览" }
                );
                if (browser != null)
                {
                    browser.IsSelected = true;
                    browser.IsActive = true;
                }
                continue;
            }
            pane.IsSelected = true;
            pane.IsActive = true;
            return;
        }
        if (WorkbenchHooks.ShowChatInBrowser(view.Document, this))
            return;
        if (ChatPane is FrameworkElement { Parent: Border holder })
            holder.Child = null;
        chatWindow = new Window
        {
            Title = "AI 对话",
            Owner = Window.GetWindow(view),
            Content = ChatPane,
            Width = 460,
            Height = 680,
        };
        chatWindow.Closed += (_, _) =>
        {
            chatWindow!.Content = null;
            chatWindow = null;
        };
        chatWindow.Show();
    }

    private ChatTarget? restoreTarget;
    public UIElement ChatPane => chat ??= new ChatPanel(this);
    internal string CapturePath =>
        string.IsNullOrWhiteSpace(view.Document.FullPath)
            ? view.Document.FileName
            : view.Document.FullPath;

    internal IDocumentManager? ChatDocuments => view.ServiceProvider?.GetService(typeof(IDocumentManager)) as IDocumentManager
        ?? view.ServiceProvider?.GetService(typeof(DocumentManager)) as DocumentManager;

    internal bool OwnsChatDocument(IDocument? document) => ReferenceEquals(document, view.Document);

    internal bool ChatDocumentActive => ChatDocuments is not { } documents || OwnsChatDocument(documents.ActiveDocument);

    internal ModManager ChatMods => view.Document.ModManager;

    internal bool ChatCurrent(string capture, ChatTarget target) =>
        !closed && !view.Document.IsClosed && ChatDocumentActive && string.Equals(capture, CapturePath, StringComparison.OrdinalIgnoreCase)
        && MatchesChatMod(target);

    private bool MatchesChatMod(ChatTarget target) =>
        target.MatchesReplay(ChatMods.ActiveMod?.ApplicationNumber ?? 0, ChatMods.ActiveMod?.Id);

    internal ChatTarget Snapshot(string identity)
    {
        if (inspector is { Opened: true, ActiveBinding: not null, Current: { } study } && inspector.View.IsVisible)
            return StudyTarget(identity, study, inspector.LockedSample);
        uint? id = CanvasEvent == uint.MaxValue ? null : CanvasEvent;
        var e = Navigation.ChatEvent(CanvasEvent);
        var tv =
            !waitingForOutput && ActiveViewer.CurrentViewer is TextureViewerCtrl ctrl
                ? ctrl.TextureViewer
                : null;
        var item = !waitingForOutput ? current : null;
        var binding =
            item?.Resource == null
                ? null
                : new ChatBinding(
                    item.Resource.EngineId,
                    TextureBrowser.SlotName(item.ReferencePoint.EngineSlot),
                    TextureBrowser.Name(item),
                    TextureBrowser.Format(item)
                );
        return new(
            identity,
            id,
            eventId == uint.MaxValue ? null : eventId,
            e.queue,
            e.action,
            tv == null || item == null || !TextureBrowser.IsImage(item) ? null : binding,
            tv?.SelectedMip ?? 0,
            tv?.SelectedArray ?? 0,
            tv?.SelectedDepth ?? 0,
            tv?.SelectedSample ?? 0,
            view.Document.ModManager.ActiveMod?.ApplicationNumber ?? 0,
            e.stage,
            tv?.ImageHistogram.HistogramParameters is { } histogram
                ? string.Join(
                    " ",
                    Enumerable
                        .Range(0, 4)
                        .Where(i => histogram[i]?.Enabled == true)
                        .Select(i => $"{"RGBA"[i]}[{histogram[i].Min:G5},{histogram[i].Max:G5}]")
                )
                : "",
            tv != null && textureControls.Pixel.IsVisible ? textureControls.Pixel.Text : "",
            binding,
            ChatMods.ActiveMod?.Id
        );
    }

    internal byte[] SnapshotImage(ChatTarget target)
    {
        if (target.Texture == null || target != Snapshot(target.Capture))
            throw new InvalidOperationException("请先选择已完成回放的纹理。");
        ImageSource image;
        int w, h;
        if (inspector?.Opened == true && inspector.View.IsVisible)
        {
            if (inspector.DecodedImage is not { } decoded)
                throw new InvalidOperationException("请先选择已完成解码的纹理。");
            image = decoded;
            w = decoded.PixelWidth;
            h = decoded.PixelHeight;
        }
        else
        {
            if (ActiveViewer.CurrentViewer is not TextureViewerCtrl ctrl || ctrl.TextureViewer.RenderTarget is not ImageSource native)
                throw new InvalidOperationException("请先选择已完成回放的纹理。");
            image = native;
            w = Math.Max(1, ctrl.TextureViewer.SelectedImageDesc.width);
            h = Math.Max(1, ctrl.TextureViewer.SelectedImageDesc.height);
        }
        double scale = Math.Min(1, 1536d / Math.Max(w, h));
        w = Math.Max(1, (int)(w * scale));
        h = Math.Max(1, (int)(h * scale));
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
            dc.DrawImage(image, new Rect(0, 0, w, h));
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        return ChatAnnotation.Encode(bitmap);
    }

    internal async Task OpenChatTarget(ChatTarget target, bool texture, CancellationToken token)
    {
        if (
            target.Event is not uint id
            || !MatchesChatMod(target)
        )
            throw new InvalidOperationException("捕获的回放版本已变化，无法打开此引用。");
        HideStudy();
        Navigation.ChatNavigate(id);
        if (!texture || target.Texture == null)
            return;
        if (!view.Document.IsAnalysisRunning)
            throw new InvalidOperationException("已定位事件。开始回放后可打开纹理。");
        var result = await GpuResourceManager
            .GetInstance(view.Document)
            .GetPipelineResourcesAsync(id)
            .WaitAsync(TimeSpan.FromSeconds(12), token);
        var item =
            result?.Hr.Succeeded == true
                ? result.Items.FirstOrDefault(i =>
                    IsBound(i)
                    && i.Resource?.EngineId == target.Texture.Resource
                    && TextureBrowser.SlotName(i.ReferencePoint.EngineSlot) == target.Texture.Slot
                    && TextureBrowser.Format(i) == target.Texture.Format
                )
                : null;
        if (item == null || closed)
            throw new InvalidOperationException("此槽位的纹理已不可用。");
        ShowPreview(item, id, $"对话引用 · {target.Label}");
        restoreTarget = target;
    }

    internal async Task OpenShader(
        ChatTarget target,
        ulong resource,
        string stage,
        CancellationToken token
    )
    {
        await OpenChatTarget(target, false, token);
        if (!view.Document.IsAnalysisRunning)
            throw new InvalidOperationException("已定位事件。开始回放后可查看 Shader。");
        uint id = target.Event!.Value;
        var bindings = await GpuResourceManager
            .GetInstance(view.Document)
            .GetPipelineResourcesAsync(id)
            .WaitAsync(TimeSpan.FromSeconds(12), token);
        var shader = bindings?.Items.FirstOrDefault(i =>
            IsBound(i)
            && i.Resource?.EngineId == resource
            && i.ReferencePoint.EngineSlot.Binding.ToString() == "PIX_BINDING_SHADER"
            && i.ReferencePoint.EngineSlot.Stage.Type.ToString() == stage
        );
        if (
            shader == null
            || closed
            || !MatchesChatMod(target)
        )
            throw new InvalidOperationException("该事件的 Shader 绑定已失效。");
        ShowPreview(shader, id, $"{stage} Shader · 事件 {id}");
    }

    private void RestoreChatSlice(TextureViewer tv)
    {
        if (
            restoreTarget is not { } t
            || CanvasEvent != t.Event
            || current?.Resource?.EngineId != t.Texture?.Resource
        )
            return;
        restoreTarget = null;
        tv.SelectedMip = t.Mip;
        tv.SelectedArray = t.Slice;
        tv.SelectedDepth = t.Depth;
        tv.SelectedSample = t.Sample;
    }
}
