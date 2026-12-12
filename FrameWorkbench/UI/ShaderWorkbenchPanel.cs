using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FrameWorkbench;

internal sealed partial class ShaderWorkbenchPanel : DockPanel
{
    private sealed class Edit(string? revision, string text)
    {
        internal string? Revision { get; set; } = revision;
        internal string Text { get; set; } = text;
        internal bool Dirty { get; set; }
        internal DraftWork? Pending { get; set; }
    }

    private sealed record DraftWork(string Revision, bool Compile, PreviewRequest? Preview);

    private readonly EventNavigation nav;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, Edit> drafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EventNavigation.ShaderWorkspaceState> workspaces = new(StringComparer.Ordinal);
    private readonly ListBox list = new();
    private readonly ComboBox stages = new() { MinWidth = 62, Margin = new Thickness(3) };
    private readonly ComboBox slots = new() { MinWidth = 72, Margin = new Thickness(3), DisplayMemberPath = "Slot" };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 3, 6, 4) };
    private readonly TextBlock anchor = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 8, 6, 5) };
    private readonly TextBox editor = CodeBox(false);
    private readonly TextBox il = CodeBox(true);
    private readonly TextBox capture = CodeBox(true);
    private readonly ComboBox files = new() { Margin = new Thickness(4), DisplayMemberPath = "Name" };
    private readonly ListBox bindings = new();
    private readonly ListBox diagnostics = new() { MaxHeight = 134, MinHeight = 42 };
    private readonly TreeView outline = new();
    private readonly ListBox directory = new();
    private readonly ListBox snapshots = new() { DisplayMemberPath = "Label" };
    private readonly TabControl tabs = new();
    private readonly Button recover;
    private readonly Button apply;
    private readonly Button restore;
    private readonly Button probe;
    private readonly Button viewVariable;
    private readonly Button stopProbe;
    private readonly Button watch;
    private readonly CheckBox auto = new() { Content = "外部保存后应用", ToolTip = "监视外部 HLSL 文件时，保存并编译通过后应用",
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) };
    private EventNavigation.ShaderWorkspaceState? current;
    private bool refreshing;
    private bool opening;

    internal ShaderWorkbenchPanel(EventNavigation navigation)
    {
        nav = navigation;
        LastChildFill = true;
        var controls = new WrapPanel { Margin = new Thickness(3) };
        AddTop(controls, this);
        ConnectStudyNavigation(controls);
        controls.Children.Add(Button("读取所选事件", "从 PIX 当前事件列出实际绑定的 Shader 阶段", () => OpenCurrent()));
        controls.Children.Add(stages);
        controls.Children.Add(Button("保存并预览", "Ctrl+S · 编译通过后刷新右侧画面", SaveCurrent));
        controls.Children.Add(Button("全部保存", "保存并排队编译打开的修改稿", SaveAll));
        controls.Children.Add(Button("刷新", "从当前观察点或所选 PIX 事件重新读取绑定", () => OpenStage(stages.SelectedItem as string)));
        recover = Button("恢复 HLSL", "用本机 RenoDX 生成单独的 HLSL 草稿", Recover);
        controls.Children.Add(recover);
        apply = Button("使用编译后的 HLSL", "核对候选及本次回放的影响范围", Apply);
        controls.Children.Add(apply);
        restore = Button("切回原始着色器", "恢复这份工作区的原始指令", () => Restore(false));
        controls.Children.Add(restore);
        probe = Button("输出到 RT", "把 HLSL 中选中的变量输出到 PIX 回放；结束后可恢复", ProbeReplay);
        controls.Children.Add(probe);
        stopProbe = Button("恢复调试前回放", "Ctrl+Shift+E", () => Restore(true));
        controls.Children.Add(stopProbe);
        watch = Button("监视外部编辑器", "监视工作区管理的外部 HLSL 文件", Watch);
        controls.Children.Add(watch);
        controls.Children.Add(auto);
        auto.Click += (_, _) => Run(() =>
        {
            if (current != null) auto.IsChecked = nav.WorkspaceAutoApply(current, auto.IsChecked == true);
        });
        AddTop(anchor, this);
        SetDock(status, Dock.Bottom);
        Children.Add(status);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(150), MinWidth = 100 });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1.2, GridUnitType.Star), MinWidth = 180 });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star), MinWidth = 170 });
        var tools = new DockPanel { Margin = new Thickness(2) };
        var toolNames = new ComboBox { Margin = new Thickness(3),
            ItemsSource = new[] { "已打开的着色器", "渲染目录", "调用流程", "调试快照" } };
        AutomationProperties.SetName(toolNames, "着色器工具");
        var toolContent = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch };
        UIElement[] toolViews = [list, directory, outline, snapshots];
        toolNames.SelectionChanged += (_, _) =>
        {
            toolContent.Content = toolNames.SelectedIndex < 0 ? null : toolViews[toolNames.SelectedIndex];
        };
        toolNames.SelectedIndex = 0;
        AddTop(toolNames, tools);
        tools.Children.Add(toolContent);
        Add(grid, tools, 0);
        Add(grid, Splitter(), 1);
        var center = new DockPanel { Margin = new Thickness(2, 0, 2, 0) };
        var issues = Section("编译诊断", diagnostics);
        SetDock(issues, Dock.Bottom);
        center.Children.Add(issues);
        center.Children.Add(tabs);
        Add(grid, center, 2);
        Add(grid, Splitter(), 3);
        Add(grid, CreatePreviewPane(), 4);
        Children.Add(grid);

        var sourceEditor = new DockPanel();
        var sourceTools = new WrapPanel { Margin = new Thickness(3) };
        viewVariable = Button("查看变量分布", "Ctrl+E · 光标放在变量名内，或选中变量及单个分量。有修改时一并保存草稿。", PreviewVariable);
        sourceTools.Children.Add(viewVariable);
        AddTop(sourceTools, sourceEditor);
        sourceEditor.Children.Add(editor);
        tabs.Items.Add(new TabItem { Header = "HLSL 草稿", Content = sourceEditor });
        tabs.Items.Add(new TabItem { Header = "IL", Content = il });
        var sources = new DockPanel();
        AddTop(files, sources);
        sources.Children.Add(capture);
        tabs.Items.Add(new TabItem { Header = "捕获源码", Content = sources });
        tabs.Items.Add(new TabItem { Header = "绑定与输出", Content = bindings });
        tabs.SelectedIndex = 0;

        AutomationProperties.SetName(editor, "HLSL 草稿编辑器");
        list.SelectionChanged += (_, _) => { if (!refreshing && list.SelectedItem is ListBoxItem { Tag: EventNavigation.ShaderWorkspaceState item }) Select(item); };
        files.SelectionChanged += (_, _) => capture.Text = (files.SelectedItem as EventNavigation.ShaderWorkspaceFile)?.Text ?? "";
        stages.SelectionChanged += (_, _) => { if (!refreshing && !opening && stages.SelectedItem is string stage) OpenStage(stage); };
        slots.SelectionChanged += (_, _) => { if (!refreshing) Run(ChangePreviewSlot); };
        editor.TextChanged += (_, _) =>
        {
            if (refreshing || current == null) return;
            var edit = drafts[current.Id];
            edit.Text = editor.Text;
            edit.Dirty = true;
            UpdateStatus();
        };
        diagnostics.MouseDoubleClick += (_, _) =>
        {
            if (diagnostics.SelectedItem is not string line) return;
            var location = System.Text.RegularExpressions.Regex.Match(line, @"\((?<line>\d+)(?:,(?<column>\d+))?\)|:(?<line>\d+):(?<column>\d+):");
            if (location.Success && int.TryParse(location.Groups["line"].Value, out int lineNumber))
                Jump(lineNumber, 0, int.TryParse(location.Groups["column"].Value, out int column) ? column : 1);
        };
        outline.SelectedItemChanged += (_, _) => { if (outline.SelectedItem is TreeViewItem { Tag: PixShaderSource.OutlineItem item }) Jump(item.Line, current?.Manifest.Revision == null ? 1 : 0); };
        directory.MouseDoubleClick += (_, _) =>
        {
            if (directory.SelectedItem is ListBoxItem { Tag: PixShaderSource.OutlineItem item })
                Jump(item.Line, current?.Manifest.Revision == null && editor.Text.Length == 0 ? 1 : 0);
        };
        snapshots.MouseDoubleClick += (_, _) =>
        {
            if (current is { } item && snapshots.SelectedItem is PixShaderSnapshot snapshot)
                TaskAction(() => OpenPreviewSnapshot(item, snapshot));
        };
        PreviewKeyDown += (_, args) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            if (args.Key == Key.S) { if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) SaveAll(); else SaveCurrent(); }
            else if (args.Key == Key.E) { if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) Restore(true); else PreviewVariable(); }
            else return;
            args.Handled = true;
        };
        nav.ShaderWorkspaceChanged += OnChanged;
        nav.ShaderWorkspaceSelected += Select;
        UpdateStatus();
    }

    internal void OpenCurrent(string? stage = null) => TaskAction(async () =>
    {
        if (opening) return;
        var selected = nav.SelectedShaderWorkspaceEvent() ?? throw new InvalidOperationException("请选择一个已回放的 Draw 或 Dispatch。");
        opening = true;
        try
        {
            var available = await nav.ShaderWorkspaceStages(selected.Id, lifetime.Token);
            if (available.Length == 0) throw new InvalidOperationException("所选事件没有可读的 Shader 绑定。");
            var preferred = available.Contains(stage) ? stage! : available.Contains("PS") ? "PS" : available.Contains("CS") ? "CS" : available[0];
            stages.ItemsSource = available;
            stages.SelectedItem = preferred;
            Select(await nav.OpenShaderWorkspace(selected.Id, preferred, selected.Queue, selected.Index, lifetime.Token));
        }
        finally { opening = false; }
    });

    private void Select(EventNavigation.ShaderWorkspaceState workspace)
    {
        if (lifetime.IsCancellationRequested) return;
        ClearStudyNavigation();
        if (!workspaces.ContainsKey(workspace.Id))
        {
            workspaces.Add(workspace.Id, workspace);
            list.Items.Add(new ListBoxItem { Content = $"{workspace.Anchor.Stage} {workspace.Anchor.EntryPoint}\nGlobal ID {workspace.Anchor.GlobalId}", Tag = workspace });
            drafts.Add(workspace.Id, new(workspace.Manifest.Revision, PixShaderWorkspaceStore.Source(workspace.Manifest)));
        }
        else if (!ReferenceEquals(workspace, workspaces[workspace.Id]))
        {
            workspaces[workspace.Id] = workspace;
            list.Items.Cast<ListBoxItem>().Single(item => item.Tag is EventNavigation.ShaderWorkspaceState previous && previous.Id == workspace.Id).Tag = workspace;
        }
        var previousSlot = SelectedSlot;
        bool changed = !ReferenceEquals(current, workspace);
        if (changed)
        {
            ResetPreviews();
            seenReplaySnapshot = null;
            if (previewMode == PreviewMode.Replay) SetPreviewMode(PreviewMode.Edited);
        }
        current = workspace;
        refreshing = true;
        try
        {
            list.SelectedItem = list.Items.Cast<ListBoxItem>().First(item => ReferenceEquals(item.Tag, workspace));
            RefreshSource(workspace);
            files.ItemsSource = workspace.Files;
            files.SelectedIndex = workspace.Files.Length == 0 ? -1 : 0;
            il.Text = workspace.Il;
            slots.ItemsSource = workspace.Targets.OrderBy(slot => slot.Index).ToArray();
            slots.SelectedItem = !changed && workspace.Targets.Contains(previousSlot)
                ? previousSlot : workspace.Targets.MinBy(slot => slot.Index);
            RefreshDetails(workspace);
        }
        finally { refreshing = false; }
    }

    private void RefreshSource(EventNavigation.ShaderWorkspaceState workspace)
    {
        var edit = drafts[workspace.Id];
        if (!edit.Dirty && edit.Revision != workspace.Manifest.Revision)
        {
            edit.Revision = workspace.Manifest.Revision;
            edit.Text = PixShaderWorkspaceStore.Source(workspace.Manifest);
            if (requestedPreview?.Revision != edit.Revision) AbandonPreview();
        }
        if (editor.Text != edit.Text) editor.Text = edit.Text;
    }

    private void OnChanged(EventNavigation.ShaderWorkspaceState workspace)
    {
        if (!drafts.TryGetValue(workspace.Id, out var edit)) return;
        Run(() =>
        {
            if (workspace == current)
            {
                refreshing = true;
                try { RefreshSource(workspace); RefreshDetails(workspace); }
                finally { refreshing = false; }
            }
            StartDraftWork(workspace, edit);
        });
    }

    private void RefreshDetails(EventNavigation.ShaderWorkspaceState workspace)
    {
        anchor.Text = $"队列 {workspace.Anchor.Queue} · Global ID {workspace.Anchor.GlobalId} · {workspace.Anchor.Profile} · {workspace.Manifest.Origin switch
        { "capture-source" => "捕获源码", "recovered-renodx" => "RenoDX 恢复稿", "user-draft" => "自备草稿", _ => "等待 HLSL，已读取 IL" }}";
        diagnostics.ItemsSource = workspace.Diagnostics.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        bindings.ItemsSource = workspace.Bindings.Concat(workspace.Targets).Select(binding =>
        {
            string? alias = workspace.Manifest.Review?["aliases"]?.AsArray().FirstOrDefault(row =>
                row?["slot"]?.ToString() == binding.Slot && row?["resourceId"]?.ToString() == binding.ResourceId)?["name"]?.ToString();
            return $"{binding.Slot}  #{binding.ResourceId}  {alias ?? binding.Name}  {binding.Format}";
        }).ToArray();
        var functions = PixShaderSource.Outline(editor.Text.Length > 0 ? editor.Text : workspace.Il, editor.Text.Length == 0);
        outline.Items.Clear();
        directory.Items.Clear();
        var review = drafts[workspace.Id].Dirty ? null : workspace.Manifest.Review;
        if (review?["summary"]?.ToString() is { Length: > 0 } description)
            directory.Items.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(5) });
        foreach (var function in functions.OrderByDescending(item => item.Name == workspace.Anchor.EntryPoint))
        {
            var part = review?["sections"]?.AsArray().FirstOrDefault(item => item?["function"]?.ToString() == function.Name);
            directory.Items.Add(new ListBoxItem { Content = part?["title"]?.ToString() ?? function.Name,
                ToolTip = part?["summary"]?.ToString() ?? $"第 {function.Line} 行", Tag = function });
            var node = new TreeViewItem { Header = $"{function.Name}  ·  第 {function.Line} 行", Tag = function, IsExpanded = function.Name == workspace.Anchor.EntryPoint };
            foreach (string call in function.Calls)
            {
                var target = functions.Single(item => item.Name == call);
                node.Items.Add(new TreeViewItem { Header = target.Name, Tag = target });
            }
            outline.Items.Add(node);
        }
        snapshots.ItemsSource = PixShaderWorkspaceStore.Snapshots(workspace.Id);
        UpdateStatus();
        if (workspace.Preview != seenReplaySnapshot)
        {
            seenReplaySnapshot = workspace.Preview;
            if (seenReplaySnapshot != null) ShowReplaySnapshot(workspace, seenReplaySnapshot);
            else
            {
                frames.Remove(PreviewMode.Replay);
                if (previewMode == PreviewMode.Replay) SetPreviewMode(PreviewMode.Edited);
            }
        }
    }

    private void UpdateStatus()
    {
        var workspace = current;
        bool ready = workspace is { Busy: false };
        bool canApply = workspace != null && (workspace.SourceEditable || EventNavigation.CanUseIsolatedReplay(workspace));
        auto.IsEnabled = ready && canApply;
        auto.IsChecked = workspace != null && nav.WorkspaceAutoApplyEnabled(workspace);
        recover.IsEnabled = ready && workspace!.Anchor.Profile.Contains("_6_", StringComparison.Ordinal) && PixShaderWorkspaceCompiler.RecoveryInstalled;
        apply.IsEnabled = ready && canApply && !drafts[workspace!.Id].Dirty &&
            workspace.CandidateRevision == drafts[workspace.Id].Revision && workspace.Candidate?.Source.InterfaceMatches == true;
        restore.IsEnabled = ready && workspace != null && nav.WorkspaceApplied(workspace);
        stopProbe.IsEnabled = ready && workspace != null && nav.WorkspacePreviewActive(workspace);
        probe.IsEnabled = ready && canApply && workspace!.Anchor.Stage == "PS" && workspace.Targets.Length > 0 && !stopProbe.IsEnabled;
        viewVariable.Content = workspace != null && drafts[workspace.Id].Dirty ? "保存并查看变量分布" : "查看变量分布";
        watch.IsEnabled = ready && workspace!.Manifest.Revision != null;
        watch.Content = workspace?.Watch == null ? "监视外部编辑器" : "停止监视";
        UpdatePreviewPane();
        status.Text = workspace == null ? "先在事件浏览器中选 Draw 或 Dispatch。" : workspace.Busy ? "正在处理着色器作业…" :
            drafts[workspace.Id].Dirty ? "草稿有未保存修改。" : workspace.Diagnostics.Length > 0 ? workspace.Diagnostics.Split('\n')[0] :
            !canApply ? "当前可读取代码并编译候选。此绑定没有可用的本机回放替换路径。" :
            stopProbe.IsEnabled ? (nav.IsolatedWorkspaceApplied(workspace) ? "RT 调试已在隔离 PIX 回放生效。" : "RT 调试已生效。") :
            restore.IsEnabled ? (nav.IsolatedWorkspaceApplied(workspace) ? "候选已在隔离 PIX 回放生效。" : "候选已在当前 PIX 回放生效。") :
            workspace.Candidate != null ? "编译候选已生成。" : "编辑完成后按 Ctrl+S 保存并编译。";
    }

    private void SaveCurrent() => Run(() => Save(RequireSelection()));
    private void SaveAll() => Run(() =>
    {
        foreach (var workspace in workspaces.Values.Where(item => drafts[item.Id].Dirty)) Save(workspace);
    });

    private void Save(EventNavigation.ShaderWorkspaceState workspace)
    {
        var edit = drafts[workspace.Id];
        string revision = SaveDraft(workspace, edit);
        var request = workspace == current ? RequestPreview(workspace, revision, PreviewMode.Edited, null) : null;
        edit.Pending = new(revision, true, request);
        StartDraftWork(workspace, edit);
        UpdateStatus();
    }

    private string SaveDraft(EventNavigation.ShaderWorkspaceState workspace, Edit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.Text)) throw new InvalidOperationException("请先填写 HLSL 草稿或使用已验证的恢复入口。");
        if (edit.Dirty)
        {
            nav.SaveShaderWorkspace(workspace, edit.Revision, edit.Text);
            edit.Revision = workspace.Manifest.Revision;
            edit.Dirty = false;
        }
        return edit.Revision ?? throw new InvalidOperationException("请先保存草稿。");
    }

    private void StartDraftWork(EventNavigation.ShaderWorkspaceState workspace, Edit edit)
    {
        if (workspace.Busy || edit.Pending is not { } work) return;
        edit.Pending = null;
        _ = nav.QueueShaderWorkspaceJob(workspace, work.Compile ? "compile" : "side-preview", async token =>
        {
            JsonNode result = new JsonObject();
            try
            {
                if (work.Compile || IsCurrentPreview(work.Preview) && !nav.HasShaderWorkspacePreviewCandidate(workspace, work.Revision))
                {
                    ReportPreview(work.Preview, "正在编译 HLSL…");
                    result = await nav.CompileShaderWorkspaceRevision(workspace, work.Revision, token);
                }
                if (work.Preview is { } preview && IsCurrentPreview(preview))
                    await RenderPreview(workspace, preview, token);
                return result;
            }
            catch (InvalidOperationException) when (edit.Revision != work.Revision)
            {
                return result;
            }
            catch (Exception error)
            {
                ReportPreview(work.Preview, error is OperationCanceledException ? "预览已取消。" : error.Message);
                throw;
            }
        }, requestToken: lifetime.Token);
    }

    private void Recover() => Run(() =>
    {
        var workspace = RequireSelection();
        var edit = drafts[workspace.Id];
        if (edit.Dirty) throw new InvalidOperationException("当前编辑器有未保存的修改，请先保存。");
        if (edit.Revision != null && MessageBox.Show("用新的 RenoDX 恢复稿作为当前版本？已有版本仍可查验。", "着色器工作区",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _ = nav.QueueShaderWorkspaceJob(workspace, "recover", token => nav.RecoverShaderWorkspace(workspace, edit.Revision, token));
        UpdateStatus();
    });
    private void Apply() => Run(() =>
    {
        var workspace = RequireSelection();
        var edit = drafts[workspace.Id];
        if (edit.Dirty || edit.Revision == null || workspace.Candidate is not { } candidate)
            throw new InvalidOperationException("请保存并重新编译当前源码。");
        _ = nav.QueueShaderWorkspaceJob(workspace, "apply", token => nav.ApplyShaderWorkspaceCandidate(workspace, edit.Revision, candidate.JobId, token));
        UpdateStatus();
    });

    private void ProbeReplay() => Run(() =>
    {
        var workspace = RequireSelection();
        var edit = drafts[workspace.Id];
        if (edit.Dirty || edit.Revision == null) throw new InvalidOperationException("请先保存当前源码，再选择要预览的变量。");
        var slot = SelectedSlot ?? throw new InvalidOperationException("请选择一个颜色 RT 槽。");
        var selection = PixShaderSource.SelectPreviewValue(editor.Text, editor.SelectionStart, editor.SelectionLength);
        string revision = edit.Revision;
        _ = nav.QueueShaderWorkspaceJob(workspace, "preview",
            token => nav.PreviewShaderWorkspace(workspace, revision, selection.Offset, selection.Length, slot.Index, token));
        UpdateStatus();
    });

    private void Restore(bool preview) => Run(() =>
    {
        var workspace = RequireSelection();
        _ = nav.QueueShaderWorkspaceJob(workspace, "restore", token => nav.RestoreShaderWorkspace(workspace, preview, token));
        UpdateStatus();
    });

    private void Watch() => Run(() =>
    {
        var workspace = RequireSelection();
        bool start = workspace.Watch == null;
        _ = nav.WatchShaderWorkspace(workspace, start ? "start" : "stop");
        if (start && workspace.Watch is { } watcher)
            Process.Start(new ProcessStartInfo(Path.GetDirectoryName(watcher.FilePath)!) { UseShellExecute = true });
    });

    private void Jump(int line, int tab, int column = 1)
    {
        if (tab == 0 && current is { } workspace && drafts[workspace.Id].Dirty)
        {
            status.Text = "先保存草稿以更新源码定位。";
            return;
        }
        var text = tab == 0 ? editor : il;
        if (line < 1 || line > text.LineCount) return;
        tabs.SelectedIndex = tab;
        text.Focus();
        int start = text.GetCharacterIndexFromLineIndex(line - 1);
        text.Select(start + Math.Min(Math.Max(0, column - 1), text.GetLineLength(line - 1)), 0);
        text.ScrollToLine(line - 1);
    }

    private EventNavigation.ShaderWorkspaceState RequireSelection() => current ?? throw new InvalidOperationException("请先打开一个 Shader。");

    internal void Close()
    {
        lifetime.Cancel();
        nav.ShaderWorkspaceChanged -= OnChanged;
        nav.ShaderWorkspaceSelected -= Select;
        nav.StudyShaderReady -= SetStudyNavigation;
        nav.StudyReset -= ClearStudyNavigation;
        lifetime.Dispose();
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or TimeoutException)
        { status.Text = error.Message; }
    }

    private async void TaskAction(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or TimeoutException)
        { status.Text = error.Message; }
    }

    private static TextBox CodeBox(bool readOnly) => new() { IsReadOnly = readOnly, AcceptsReturn = true, AcceptsTab = true,
        FontFamily = new FontFamily("Consolas"), FontSize = 13, BorderThickness = new Thickness(0), Padding = new Thickness(7),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private static GridSplitter Splitter() => new()
    {
        Width = 6, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        Background = SystemColors.ControlDarkBrush, Cursor = Cursors.SizeWE, ToolTip = "拖动调整宽度",
    };
    private static Button Button(string title, string tooltip, Action click) => OutputWorkbench.MakeButton(title, tooltip, click);
    private static GroupBox Section(string title, UIElement child) => new() { Header = title, Content = child, Margin = new Thickness(3, 0, 3, 3) };
    private static void AddTop(UIElement element, DockPanel panel) { SetDock(element, Dock.Top); panel.Children.Add(element); }
    private static void Add(Grid grid, UIElement element, int column) { Grid.SetColumn(element, column); grid.Children.Add(element); }
}
