using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FrameWorkbench;

internal sealed partial class ShaderWorkbenchPanel
{
    private enum PreviewMode { Edited, Variable, Replay }

    private sealed record PreviewRequest(string Revision, EventNavigation.ShaderWorkspaceSlot Slot, PreviewMode Mode,
        PixShaderSource.ValueSelection? Selection);

    private sealed record PreviewFrame(PixShaderSnapshot Snapshot, BitmapSource Before, BitmapSource After);

    private readonly RadioButton modifiedMode = PreviewChoice("修改效果");
    private readonly RadioButton variableMode = PreviewChoice("变量分布");
    private readonly RadioButton replayMode = PreviewChoice("回放与快照");
    private readonly RadioButton showBefore = PreviewChoice("原始画面");
    private readonly RadioButton showAfter = PreviewChoice("修改后");
    private readonly TextBlock previewContext = new() { Margin = new Thickness(6, 4, 6, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock previewStatus = new() { Height = 32, Margin = new Thickness(6, 4, 6, 2),
        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly Border imageArea = new() { Margin = new Thickness(3, 0, 3, 3) };
    private readonly Dictionary<PreviewMode, PreviewFrame> frames = new();
    private readonly Dictionary<PreviewMode, string> previewMessages = new();
    private Button savePreviewSnapshot = null!;
    private PreviewMode previewMode = PreviewMode.Edited;
    private PreviewRequest? requestedPreview;
    private CancellationTokenSource? renderingPreview;
    private PixShaderSnapshot? seenReplaySnapshot;
    private int replayImageRequest;

    private EventNavigation.ShaderWorkspaceSlot? SelectedSlot => slots.SelectedItem as EventNavigation.ShaderWorkspaceSlot;

    private GroupBox CreatePreviewPane()
    {
        var pane = new DockPanel();
        var modes = new WrapPanel { Margin = new Thickness(3, 0, 3, 0) };
        modes.Children.Add(modifiedMode);
        modes.Children.Add(variableMode);
        modes.Children.Add(replayMode);
        modes.Children.Add(slots);
        AutomationProperties.SetName(slots, "预览颜色 RT");
        AddTop(modes, pane);
        AddTop(previewContext, pane);

        var compare = new WrapPanel { Margin = new Thickness(3, 0, 3, 0) };
        compare.Children.Add(showBefore);
        compare.Children.Add(showAfter);
        savePreviewSnapshot = Button("保存快照", "保存当前画面与对照图", SavePreviewSnapshot);
        compare.Children.Add(savePreviewSnapshot);
        AddTop(compare, pane);
        AddTop(previewStatus, pane);
        imageArea.Child = image;
        pane.Children.Add(imageArea);
        AutomationProperties.SetName(image, "着色器预览画面");

        modifiedMode.Checked += (_, _) => SetPreviewMode(PreviewMode.Edited);
        variableMode.Checked += (_, _) => SetPreviewMode(PreviewMode.Variable);
        replayMode.Checked += (_, _) => SetPreviewMode(PreviewMode.Replay);
        showBefore.Checked += (_, _) => UpdatePreviewPane();
        showAfter.Checked += (_, _) => UpdatePreviewPane();
        modifiedMode.IsChecked = showAfter.IsChecked = true;
        return Section("画面预览", pane);
    }

    private void SetPreviewMode(PreviewMode mode)
    {
        if (previewMode != mode)
        {
            previewMode = mode;
            (mode == PreviewMode.Variable ? variableMode : mode == PreviewMode.Replay ? replayMode : modifiedMode).IsChecked = true;
            showAfter.IsChecked = true;
        }
        UpdatePreviewPane();
    }

    private void ResetPreviews()
    {
        AbandonPreview();
        replayImageRequest++;
        frames.Clear();
        previewMessages.Clear();
    }

    private void AbandonPreview()
    {
        if (requestedPreview is { } request) previewMessages.Remove(request.Mode);
        requestedPreview = null;
        renderingPreview?.Cancel();
    }

    private void ChangePreviewSlot()
    {
        ResetPreviews();
        if (previewMode == PreviewMode.Replay) SetPreviewMode(PreviewMode.Edited);
        if (current is not { } workspace || drafts[workspace.Id] is not { Dirty: false, Revision: { } revision } edit ||
            PreviewUnavailable(workspace) != null)
        {
            UpdatePreviewPane();
            return;
        }
        if (previewMode == PreviewMode.Variable)
        {
            PreviewVariable();
            return;
        }
        QueueSidePreview(workspace, edit, revision, PreviewMode.Edited, null);
    }

    private void PreviewVariable() => Run(() =>
    {
        SetPreviewMode(PreviewMode.Variable);
        try
        {
            var workspace = RequireSelection();
            if (PreviewUnavailable(workspace) is { } reason) throw new InvalidOperationException(reason);
            var selection = PixShaderSource.SelectPreviewValue(editor.Text, editor.SelectionStart, editor.SelectionLength);
            var edit = drafts[workspace.Id];
            string revision = SaveDraft(workspace, edit);
            QueueSidePreview(workspace, edit, revision, PreviewMode.Variable, selection);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
        {
            AbandonPreview();
            previewMessages[PreviewMode.Variable] = "变量预览未更新。 " + error.Message;
            UpdatePreviewPane();
            throw;
        }
    });

    private void QueueSidePreview(EventNavigation.ShaderWorkspaceState workspace, Edit edit, string revision,
        PreviewMode mode, PixShaderSource.ValueSelection? selection)
    {
        var request = RequestPreview(workspace, revision, mode, selection);
        if (request == null) return;
        // A slot change can replace the preview attached to a save that still needs compiling.
        bool compile = edit.Pending is { Compile: true } pending && pending.Revision == revision;
        edit.Pending = new(revision, compile, request);
        StartDraftWork(workspace, edit);
        UpdateStatus();
    }

    private PreviewRequest? RequestPreview(EventNavigation.ShaderWorkspaceState workspace, string revision,
        PreviewMode mode, PixShaderSource.ValueSelection? selection)
    {
        AbandonPreview();
        previewMessages.Remove(mode);
        SetPreviewMode(mode);
        if (PreviewUnavailable(workspace) != null || SelectedSlot is not { } slot) return null;
        var request = new PreviewRequest(revision, slot, mode, selection);
        requestedPreview = request;
        ReportPreview(request, workspace.Busy ? "等待当前着色器作业完成…" : "准备预览…");
        return request;
    }

    private bool IsCurrentPreview(PreviewRequest? request) => request != null && ReferenceEquals(requestedPreview, request) &&
        current != null && drafts[current.Id].Revision == request.Revision;

    private void ReportPreview(PreviewRequest? request, string message)
    {
        if (!IsCurrentPreview(request)) return;
        previewMessages[request!.Mode] = message;
        UpdatePreviewPane();
    }

    private async Task RenderPreview(EventNavigation.ShaderWorkspaceState workspace, PreviewRequest request, CancellationToken token)
    {
        if (!nav.HasShaderWorkspacePreviewCandidate(workspace, request.Revision))
        {
            ReportPreview(request, "预览未更新。请检查下方编译诊断及着色器接口。");
            return;
        }
        using var render = CancellationTokenSource.CreateLinkedTokenSource(token);
        renderingPreview = render;
        try
        {
            var snapshot = await nav.RenderShaderWorkspacePreview(workspace, request.Revision, request.Slot, request.Selection,
                message => ReportPreview(request, message), render.Token);
            var frame = await ReadPreviewFrame(workspace, snapshot, render.Token);
            if (!IsCurrentPreview(request)) return;
            frames[request.Mode] = frame;
            previewMessages.Remove(request.Mode);
            if (previewMode == request.Mode) showAfter.IsChecked = true;
            UpdatePreviewPane();
        }
        catch (OperationCanceledException) when (render.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(renderingPreview, render)) renderingPreview = null;
        }
    }

    private async Task<PreviewFrame> ReadPreviewFrame(EventNavigation.ShaderWorkspaceState workspace, PixShaderSnapshot snapshot, CancellationToken token)
    {
        var before = await nav.ReadShaderWorkspaceImage(workspace, snapshot.Before, token);
        var after = await nav.ReadShaderWorkspaceImage(workspace, snapshot.Preview, token);
        return await Task.Run(() => new PreviewFrame(snapshot, ChatAnnotation.Decode(before), ChatAnnotation.Decode(after)), token);
    }

    private void ShowReplaySnapshot(EventNavigation.ShaderWorkspaceState workspace, PixShaderSnapshot snapshot) =>
        TaskAction(() => OpenPreviewSnapshot(workspace, snapshot));

    private async Task OpenPreviewSnapshot(EventNavigation.ShaderWorkspaceState workspace, PixShaderSnapshot snapshot)
    {
        int request = ++replayImageRequest;
        previewMessages[PreviewMode.Replay] = "正在读取回放画面…";
        frames.Remove(PreviewMode.Replay);
        SetPreviewMode(PreviewMode.Replay);
        try
        {
            var frame = await ReadPreviewFrame(workspace, snapshot, lifetime.Token);
            if (workspace != current || request != replayImageRequest) return;
            frames[PreviewMode.Replay] = frame;
            previewMessages.Remove(PreviewMode.Replay);
            UpdatePreviewPane();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
        {
            if (workspace != current || request != replayImageRequest) return;
            previewMessages[PreviewMode.Replay] = error.Message;
            UpdatePreviewPane();
        }
    }

    private void SavePreviewSnapshot() => Run(() =>
    {
        if (current is not { } workspace || !frames.TryGetValue(previewMode, out var frame)) return;
        PixShaderWorkspaceStore.SaveSnapshot(workspace.Id, frame.Snapshot);
        snapshots.ItemsSource = PixShaderWorkspaceStore.Snapshots(workspace.Id);
        status.Text = "快照已保存。";
    });

    private void UpdatePreviewPane()
    {
        frames.TryGetValue(previewMode, out var frame);
        var snapshot = frame?.Snapshot;
        string? slot = snapshot?.Slot ?? SelectedSlot?.Slot;
        previewContext.Text = current == null ? "" : $"{(current.Anchor.Stage == "CS" ? "Dispatch" : "Draw")} {current.Anchor.GlobalId}" + (slot == null ? "" : $" · {slot}") +
            (snapshot == null ? "" : $" · {snapshot.Label}");
        replayMode.Visibility = previewMode == PreviewMode.Replay || frames.ContainsKey(PreviewMode.Replay) ? Visibility.Visible : Visibility.Collapsed;
        showBefore.Content = previewMode == PreviewMode.Variable ? "正常输出" : previewMode == PreviewMode.Replay ? "回放前" : "原始画面";
        showAfter.Content = previewMode == PreviewMode.Variable ? "变量分布" : previewMode == PreviewMode.Replay ? "回放结果" : "修改后";
        showBefore.IsEnabled = showAfter.IsEnabled = savePreviewSnapshot.IsEnabled = frame != null;
        image.Source = showBefore.IsChecked == true ? frame?.Before : frame?.After;
        imageArea.Background = frame == null ? null : Brushes.Black;

        string? message = previewMessages.GetValueOrDefault(previewMode);
        bool stale = snapshot != null && previewMode != PreviewMode.Replay && current is { } workspace &&
            (drafts[workspace.Id].Dirty || snapshot.Revision != drafts[workspace.Id].Revision);
        if (message == null && previewMode != PreviewMode.Replay)
            message = PreviewUnavailable(current);
        if (message == null && frame == null)
            message = previewMode == PreviewMode.Variable ? "在 HLSL 里选择变量，然后按 Ctrl+E。" : "按 Ctrl+S 保存并预览修改。";
        if (stale || frame != null && message != null && previewMode != PreviewMode.Replay)
            message = "显示上一次成功的画面。" + (message ?? " 当前草稿尚未出图。");
        previewStatus.Text = message?.Split('\n')[0] ?? "";
        previewStatus.ToolTip = message;
    }

    private string? PreviewUnavailable(EventNavigation.ShaderWorkspaceState? workspace)
    {
        if (workspace == null) return "打开一个 Draw 的像素着色器以查看画面。";
        if (workspace.Anchor.Stage != "PS" || !workspace.Anchor.Profile.Contains("_6_", StringComparison.Ordinal))
            return "右侧预览适用于 DXIL 像素着色器（PS）。";
        if (!PixIsolatedShaderReplay.Installed) return "当前构建未安装 PIX 隔离回放套件。";
        if (!EventNavigation.CanUseIsolatedReplay(workspace)) return "该 Draw 缺少可用于隔离回放的 VS 或颜色 RT。";
        if (SelectedSlot is not { } slot || workspace.Targets.Count(target => target.Index == slot.Index) != 1)
            return "请选择唯一绑定的颜色 RT。";
        if (string.IsNullOrWhiteSpace(drafts[workspace.Id].Text)) return "先恢复 HLSL 或填写草稿，再生成预览。";
        return null;
    }

    private static RadioButton PreviewChoice(string title) => new()
    {
        Content = title, Margin = new Thickness(4, 5, 5, 5), VerticalAlignment = VerticalAlignment.Center,
    };
}
