using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class ChatPanel : DockPanel
{
    private readonly OutputWorkbench pix;
    private readonly Button allThreads, more;
    private readonly TextBlock threadTitle = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly FrameworkElement empty;
    private readonly ComboBox models = new(),
        efforts = new();
    private readonly TextBox input = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 43,
        MaxHeight = 120,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    private readonly TextBlock status = Caption("正在读取连接…"),
        context = Caption("");
    private readonly StackPanel transcript = new(),
        queue = new();
    private readonly WrapPanel chips = new();
    private readonly ScrollViewer scroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, CancellationTokenSource> running = [];
    private readonly Dictionary<ChatTurn, (Panel answer, TextBlock activity, TextBlock waiting, TextBlock progress)> liveRows = [];
    private readonly Dictionary<ChatTurn, ChatRunProgress> activeProgress = [];
    private DateTime nextCheckpoint = DateTime.UtcNow;
    private static int activeTasks;
    private static event Action? CapacityAvailable;
    private readonly DispatcherTimer tick;
    private readonly Button attach,
        annotate,
        send,
        stop,
        mention;
    private ChatStore? store;
    private IDocumentManager? documents;
    private ChatThread? thread;
    private CodexChatModel[] choices = [];
    private bool checking;
    private CodexChatModel? Model => models.SelectedItem as CodexChatModel;
    private CodexChatModel? DefaultModel => choices.FirstOrDefault(m => m.IsDefault) ?? choices.FirstOrDefault();
    private bool syncing,
        dirty,
        renderPending,
        closing,
        composing;
    private Window? monitor;
    private TextBox? monitorText;
    private ChatTurn? editing;
    private readonly Dictionary<string, PixUnrealScriptGrant> unrealScriptGrants = new();
    private readonly Dictionary<string, PixUnrealImport> unrealImports = new(StringComparer.Ordinal);

    private void RevokeUnrealGrants()
    {
        foreach (var grant in unrealScriptGrants.Values) grant.Revoke();
        unrealScriptGrants.Clear();
    }

    private static TextBlock Line(string s) =>
        new()
        {
            Text = s,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2),
        };

    private static Button Button(string s, string tip, Action click) =>
        OutputWorkbench.MakeButton(s, tip, click);

    private static void Add(Panel p, params UIElement[] children)
    {
        foreach (var c in children)
            p.Children.Add(c);
    }

    private void Top(UIElement item)
    {
        SetDock(item, Dock.Top);
        Children.Add(item);
    }

    private void Bottom(UIElement item)
    {
        SetDock(item, Dock.Bottom);
        Children.Add(item);
    }

    internal ChatPanel(OutputWorkbench workbench)
    {
        pix = workbench;
        LastChildFill = true;
        InitializeAppearance();
        AutomationProperties.SetName(input, "AI 消息");
        AutomationProperties.SetHelpText(input, "Enter 发送，Shift+Enter 换行");
        AutomationProperties.SetName(models, "模型");
        AutomationProperties.SetName(efforts, "推理强度");
        var header = new StackPanel { Margin = new Thickness(12, 8, 12, 8), MaxWidth = ReadingWidth };
        var head = new DockPanel();
        var create = ChatButton("＋", "新建对话", NewThread);
        create.FontSize = 16;
        AutomationProperties.SetName(create, "新建对话");
        more = ChatButton("⋯", "更多操作", ShowMore);
        more.FontSize = 18;
        AutomationProperties.SetName(more, "更多操作");
        SetDock(more, Dock.Right);
        SetDock(create, Dock.Right);
        allThreads = ChatButton("新对话", "切换对话（Alt+↓）", ShowAllThreads);
        allThreads.HorizontalAlignment = HorizontalAlignment.Left;
        allThreads.FontSize = 14;
        allThreads.FontWeight = FontWeights.SemiBold;
        allThreads.Padding = new Thickness(2, 2, 6, 2);
        var current = new DockPanel();
        var chevron = Caption("⌄");
        chevron.Margin = new Thickness(6, 0, 0, 0);
        chevron.VerticalAlignment = VerticalAlignment.Center;
        SetDock(chevron, Dock.Right);
        Add(current, chevron, threadTitle);
        allThreads.Content = current;
        Add(head, more, create, allThreads);
        Add(header, head, context, status);
        context.Margin = new Thickness(2, 2, 2, 0);
        status.Margin = new Thickness(2, 3, 2, 0);
        foreach (var line in new[] { context, status })
            line.SetBinding(ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = line });
        var divider = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) };
        divider.SetResourceReference(Border.BorderBrushProperty, "ChatBorder");
        Top(divider);
        PreviewKeyDown += (_, e) =>
        {
            if (e.SystemKey == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt)
            {
                ShowAllThreads();
                e.Handled = true;
            }
        };
        var prompt = Line("快速分析");
        prompt.FontWeight = FontWeights.SemiBold;
        prompt.FontSize = 15;
        prompt.Margin = new Thickness(0, 0, 0, 10);
        var quick = new WrapPanel();
        Add(quick,
            Chip("绘制帧渲染流程图", "在对话中发送整帧绘图请求", DraftFrameFlow),
            Chip("整理当前 Shader", "根据当前事件的着色器阶段和绑定提问", AnalyzeShader));
        var welcome = new StackPanel { Margin = new Thickness(0, 24, 0, 12) };
        Add(welcome, prompt, quick);
        empty = welcome;

        var composer = new StackPanel { Margin = new Thickness(12, 5, 12, 12), MaxWidth = ReadingWidth };
        Bottom(composer);
        var pending = new StackPanel();
        Add(pending, queue, chips);
        composer.Children.Add(new ScrollViewer
        {
            Content = pending,
            MaxHeight = 94,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        var box = new StackPanel();
        composer.Children.Add(new Border
        {
            Style = (Style)Resources["ChatComposer"],
            Padding = new Thickness(8, 6, 6, 5),
            Child = box,
        });
        var editor = new Grid();
        input.Style = (Style)Resources["ChatInput"];
        var hint = Caption("询问当前捕获…");
        hint.FontSize = 13;
        hint.VerticalAlignment = VerticalAlignment.Top;
        hint.IsHitTestVisible = false;
        hint.Margin = new Thickness(3, 2, 0, 0);
        input.TextChanged += (_, _) =>
            hint.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Add(editor, input, hint);
        box.Children.Add(editor);
        var toolbar = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        var controls = new WrapPanel();
        ConfigureSelector(models, "模型", 76, 136);
        ConfigureSelector(efforts, "推理强度", 72, 95);
        models.ItemTemplate = (DataTemplate)Resources["ChatModel"];
        efforts.ItemTemplate = (DataTemplate)Resources["ChatEffort"];
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 4, 0) };
        attach = ChatButton("附件", "添加图片或文件", ChooseFiles);
        annotate = ChatButton("标注 RT", "在当前纹理上标记问题", () => Guard(Annotate));
        mention = ChatButton("@", "选择 PIX Skill", Mentions);
        foreach (var button in new[] { attach, annotate, mention })
            button.Padding = new Thickness(5, 3, 5, 3);
        AutomationProperties.SetName(mention, "选择 PIX Skill");
        send = ChatButton("发送", "Enter 发送，Shift+Enter 换行", Submit, "ChatSend");
        stop = ChatButton("停止", "停止当前会话任务", () =>
        {
            if (thread != null && running.TryGetValue(thread.Id, out var c))
                c.Cancel();
        });
        var submit = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        SetDock(submit, Dock.Right);
        Add(submit, stop, send);
        Add(tools, attach, annotate, mention);
        Add(controls, tools, models, efforts);
        Add(toolbar, submit, controls);
        box.Children.Add(toolbar);
        transcript.Margin = new Thickness(14, 12, 14, 4);
        transcript.MaxWidth = ReadingWidth;
        scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        scroll.Content = transcript;
        Children.Add(scroll);
        UpdateComposerActions();
        models.SelectionChanged += (_, _) =>
        {
            if (!syncing && thread != null && Model is { } model)
            {
                thread.Model = model.Id;
                PopulateEfforts();
                dirty = true;
            }
            UpdateComposerActions();
        };
        efforts.SelectionChanged += (_, _) =>
        {
            if (!syncing && thread != null)
            {
                thread.Effort = efforts.SelectedItem as string ?? "";
                dirty = true;
            }
        };
        input.TextChanged += (_, _) =>
        {
            if (!syncing && thread != null)
            {
                thread.Draft = input.Text;
                dirty = true;
            }
            UpdateComposerActions();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(input, (_, _) => composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(input, (_, _) => composing = false);
        input.LostKeyboardFocus += (_, _) => composing = false;
        input.PreviewKeyDown += (_, e) =>
        {
            if (!composing && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                Submit();
            }
        };
        input.PreviewTextInput += (_, e) =>
        {
            if (e.Text == "@")
                Dispatcher.BeginInvoke(new Action(Mentions));
        };
        AllowDrop = true;
        PreviewDragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                Guard(() => Import(paths));
                e.Handled = true;
            }
        };
        DataObject.AddPastingHandler(input, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.FileDrop) is string[] paths)
            {
                e.CancelCommand();
                Guard(() => Import(paths));
            }
            else if (
                e.DataObject.GetData(DataFormats.Bitmap)
                is System.Windows.Media.Imaging.BitmapSource bmp
            )
            {
                e.CancelCommand();
                Guard(() => AddFile("粘贴的图片.png", ChatAnnotation.Encode(bmp), "image/png"));
            }
        });
        tick = new DispatcherTimer(
            TimeSpan.FromMilliseconds(300),
            DispatcherPriority.Background,
            (_, _) => Pulse(),
            Dispatcher
        );
        Loaded += (_, _) =>
        {
            if (store == null)
                Guard(Initialize);
            tick.Start();
        };
        Unloaded += (_, _) =>
        {
            if (running.Count == 0)
                tick.Stop();
            Save();
        };
    }

    private void ConfigureSelector(ComboBox combo, string title, double minWidth, double maxWidth)
    {
        combo.Style = (Style)Resources["ChatSelector"];
        combo.ToolTip = title;
        combo.MinWidth = minWidth;
        combo.MaxWidth = maxWidth;
        combo.FontSize = 11;
        combo.Margin = new Thickness(0, 2, 5, 2);
        combo.MinHeight = 24;
        combo.VerticalContentAlignment = VerticalAlignment.Center;
    }

    internal void DraftStudy(StudyPlace place, string question)
    {
        Guard(() =>
        {
            if (store == null) Initialize();
            if (store == null || thread == null || !pix.Navigation.StudyActive) return;
            if (editing != null) throw new InvalidOperationException("请先完成排队消息的编辑，再加入专题问题。");
            var target = pix.StudyTarget(store.Identity, place);
            if (!pix.ChatCurrent(store.CapturePath, target)) return;
            // This attachment anchors the turn even if the native output is still on a different event.
            AddFile("观察点定位.txt", System.Text.Encoding.UTF8.GetBytes($"{target.Label} · 原生行 {place.Index}"), "text/plain", target);
            if (input.Text.Length != 0) input.AppendText(Environment.NewLine + Environment.NewLine);
            input.AppendText(question);
            input.CaretIndex = input.Text.Length;
            input.Focus();
        });
    }

    private void DraftFrameFlow()
    {
        if (string.IsNullOrWhiteSpace(input.Text)) input.Text = "请绘制当前捕获的整帧渲染流程图。";
        input.Focus();
        input.CaretIndex = input.Text.Length;
    }

    private void AnalyzeShader()
    {
        input.Text = "请整理当前 Shader 的阶段、输入输出和用途，并指出还缺哪些源码证据。";
        Submit();
    }

    private void UpdateComposerActions()
    {
        attach.IsEnabled = Model != null;
        stop.Visibility = thread != null && running.ContainsKey(thread.Id) ? Visibility.Visible : Visibility.Collapsed;
        send.IsEnabled = Model != null && input.Text.Trim().Length > 0;
    }

    private void Initialize()
    {
        store = new ChatStore(pix.CapturePath);
        documents = pix.ChatDocuments;
        if (documents != null)
            documents.ActiveDocumentChanged += ActiveDocumentChanged;
        pix.ChatMods.ActiveModChanged += ReplayChanged;
        pix.ChatMods.ActiveModApplied += ReplayChanged;
        CapacityAvailable += Pump;
        if (store.Threads.Count == 0)
            NewThread();
        else
            Select(store.Threads.FirstOrDefault(t => t.Id == store.Selected) ?? store.Threads[0]);
        _ = LoadModels();
    }

    private void ActiveDocumentChanged(object? sender, ActiveDocumentChangedEventArgs change)
    {
        if (store == null || closing)
            return;
        if (pix.OwnsChatDocument(change.NewDocument))
            Pump();
        else if (pix.OwnsChatDocument(change.OldDocument))
        {
            RevokeUnrealGrants();
            StopShaderWatch();
            InterruptStaleTurns(documentChanged: true);
        }
    }

    private void ReplayChanged(object? sender, object? change)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => ReplayChanged(sender, change));
            return;
        }
        if (store != null && !closing)
        {
            if (watchedTarget is { } target && !pix.ChatCurrent(store.CapturePath, target))
                StopShaderWatch();
            InterruptStaleTurns();
        }
    }

    private static FrameworkElement Picker(string title, ComboBox combo)
    {
        var row = new DockPanel { Margin = new Thickness(3, 0, 0, 0) };
        row.Children.Add(
            new Label
            {
                Content = title,
                Target = combo,
                Padding = new Thickness(2),
                VerticalContentAlignment = VerticalAlignment.Center,
            }
        );
        row.Children.Add(combo);
        return row;
    }

    private async Task LoadModels()
    {
        if (checking || closing)
            return;
        checking = true;
        status.Text = "正在检测 Codex 订阅…";
        try
        {
            choices = await CodexChatClient.Models(lifetime.Token);
            if (closing)
                return;
            PopulateSelectors();
            status.Text = choices.Length == 0 ? "Codex 已登录，暂未返回可用模型。" : "Codex 订阅已连接";
        }
        catch (Exception ex)
        {
            if (!closing)
                status.Text = ex is OperationCanceledException ? "检测 Codex 订阅超时。" : ex.Message;
        }
        finally
        {
            checking = false;
        }
    }

    private void PopulateSelectors()
    {
        if (thread == null)
            return;
        syncing = true;
        models.ItemsSource = choices;
        models.SelectedItem = choices.FirstOrDefault(m => m.Id == thread.Model) ?? DefaultModel;
        if (Model is { } model)
            thread.Model = model.Id;
        syncing = false;
        PopulateEfforts();
    }

    private void PopulateEfforts()
    {
        if (thread == null)
            return;
        var values = new[] { "" }.Concat(Model?.Efforts ?? []).ToArray();
        syncing = true;
        efforts.ItemsSource = values;
        if (Model != null && !values.Contains(thread.Effort))
            thread.Effort = "";
        efforts.SelectedItem = values.Contains(thread.Effort) ? thread.Effort : "";
        efforts.IsEnabled = values.Length > 1;
        syncing = false;
    }

    private void NewThread()
    {
        if (store == null)
            return;
        var t = new ChatThread();
        store.Threads.Add(t);
        Select(t);
        Save();
    }

    private void Delete()
    {
        if (thread == null || store == null)
            return;
        if (
            MessageBox.Show(
                Window.GetWindow(this),
                "删除这个对话及其消息？",
                "AI 对话",
                MessageBoxButton.YesNo
            ) != MessageBoxResult.Yes
        )
            return;
        var old = thread;
        if (unrealScriptGrants.Remove(old.Id, out var grant)) grant.Revoke();
        if (running.TryGetValue(old.Id, out var c))
            c.Cancel();
        Guard(() =>
        {
            store.Delete(old);
            thread = null;
            if (store.Threads.Count == 0)
                NewThread();
            else
                Select(store.Threads[0]);
        });
    }

    private void UpdateThreadTitle()
    {
        threadTitle.Text = thread?.ToString() ?? "新对话";
        allThreads.ToolTip = threadTitle.Text + " · 切换对话（Alt+↓）";
        AutomationProperties.SetName(allThreads, "切换对话 · " + threadTitle.Text);
    }

    private void ShowAllThreads()
    {
        if (store == null)
            return;
        var entries = store.Threads.OrderByDescending(t => t.Pinned).Select(item =>
        {
            var entry = new MenuItem
            {
                Header = item + (running.ContainsKey(item.Id) ? " · 运行中" : ""),
                IsCheckable = true,
                IsChecked = item == thread,
            };
            entry.Click += (_, _) => Select(item);
            return entry;
        }).ToArray();
        OpenMenu(allThreads, entries);
    }

    private void ShowMore()
    {
        var items = new List<object>
        {
            MenuAction("任务监视器", Monitor),
            MenuAction("设置", Settings),
        };
        if (thread is { } item)
        {
            items.Add(new Separator());
            items.Add(MenuAction("绘制帧渲染流程图", DraftFrameFlow));
            items.Add(MenuAction("整理当前 Shader", AnalyzeShader));
            items.Add(new Separator());
            items.Add(MenuAction(item.Pinned ? "取消置顶" : "置顶对话", () =>
            {
                item.Pinned = !item.Pinned;
                Save(item);
                UpdateThreadTitle();
            }));
            items.Add(MenuAction("删除对话", Delete));
        }
        OpenMenu(more, [.. items]);
    }

    private void Select(ChatThread t)
    {
        bool changed = t != thread;
        Save();
        editing = t.Turns.FirstOrDefault(m => m.State == "编辑中");
        thread = t;
        store!.Selected = t.Id;
        UpdateThreadTitle();
        syncing = true;
        input.Text = t.Draft;
        syncing = false;
        PopulateSelectors();
        Render(followLatest: changed);
        dirty = true;
    }

    private void Save(ChatThread? t = null)
    {
        t ??= thread;
        if (store == null || t == null || !store.Threads.Contains(t))
            return;
        try
        {
            store.Save(t);
            if (t == thread)
                dirty = false;
        }
        catch (Exception e)
        {
            status.Text = "保存对话失败 · " + e.Message;
        }
    }

    private void Guard(Action f)
    {
        try
        {
            f();
        }
        catch (Exception e)
        {
            status.Text = e.Message;
        }
    }

    private void Pulse()
    {
        if (closing || store == null)
            return;
        InterruptStaleTurns();
        if (IsVisible)
        {
            var target = pix.Snapshot(store.Identity);
            context.Text = Path.GetFileName(pix.CapturePath) + " · " + target.Label;
            bool images = Model?.Images == true;
            annotate.IsEnabled = images && target.Texture != null;
            annotate.ToolTip = !images ? "当前模型未报告图像输入能力" : "标注当前纹理";
        }
        foreach (var (turn, row) in liveRows)
            if (activeProgress.TryGetValue(turn, out var progress))
                row.progress.Text = progress.Summary;
        if (renderPending)
        {
            bool follow = AtEnd;
            foreach (var (turn, row) in liveRows)
            {
                if (row.answer.Tag as string != turn.Answer)
                {
                    row.answer.Children.Clear();
                    RenderAnswerBody(row.answer, turn, streaming: true);
                    row.answer.Tag = turn.Answer;
                }
                row.waiting.Visibility = turn.Answer.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                row.activity.Text = string.Join("\n", turn.Activities);
            }
            if (follow)
                scroll.ScrollToEnd();
            renderPending = false;
            if (DateTime.UtcNow >= nextCheckpoint)
            {
                foreach (var active in store.Threads.Where(t => running.ContainsKey(t.Id)))
                    Save(active);
                nextCheckpoint = DateTime.UtcNow.AddSeconds(3);
            }
        }
        if (dirty)
            Save();
        if (monitorText != null && store != null)
            monitorText.Text = string.Join(
                "\n\n",
                store.Threads.SelectMany(t =>
                    t.Turns.Select(m =>
                        $"{t.Title} · {m.State} · {m.Question}\n{string.Join("\n", m.Activities)}\n{m.Error}"
                    )
                )
            );
        if (!IsVisible && running.Count == 0)
            tick.Stop();
    }

    private void InterruptStaleTurns(bool documentChanged = false)
    {
        foreach (var owner in store!.Threads)
        {
            if (running.TryGetValue(owner.Id, out var active)
                && owner.Turns.FirstOrDefault(t => t.State == "运行中") is { } turn
                && (documentChanged || !pix.ChatCurrent(store.CapturePath, turn.Target)))
            {
                turn.Error = "捕获已切换、关闭或回放版本已变化。";
                active.Cancel();
            }
        }
    }

    private void Mentions()
    {
        var menu = new ContextMenu { PlacementTarget = input };
        foreach (var skill in PixChatSkills.Available(ResearchHost.Profile(pix.CapturePath, thread?.ToolProfile)))
        {
            var entry = new MenuItem { Header = skill.Title };
            entry.Click += (_, _) =>
            {
                int i = input.CaretIndex;
                if (i > 0 && input.Text[i - 1] == '@')
                {
                    input.Select(i - 1, 1);
                }
                input.SelectedText = "@" + skill.Title + " ";
                input.Focus();
            };
            menu.Items.Add(entry);
        }
        menu.IsOpen = menu.Items.Count > 0;
    }

    private void Monitor()
    {
        if (monitor != null)
        {
            monitor.Activate();
            return;
        }
        monitorText = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        monitor = new Window
        {
            Owner = Window.GetWindow(this),
            Title = "AI 任务监视器",
            Width = 540,
            Height = 420,
            Content = monitorText,
        };
        monitor.Closed += (_, _) =>
        {
            monitor = null;
            monitorText = null;
        };
        monitor.Show();
        Pulse();
    }

    private void Settings()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        var dialog = new Window
        {
            Owner = Window.GetWindow(this),
            Title = "AI 对话设置",
            Width = 445,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel,
        };
        var connection = Line(CodexClientPath.FindCodex() is { } path ? "Codex · " + path : "未找到 Codex");
        var feedback = Line(status.Text);
        var selection = new ComboBox { ItemsSource = choices, SelectedItem = Model };
        panel.Children.Add(connection);
        panel.Children.Add(feedback);
        panel.Children.Add(Picker("模型", selection));
        selection.SelectionChanged += (_, _) =>
        {
            if (selection.SelectedItem is CodexChatModel model)
                models.SelectedItem = model;
        };
        var actions = new WrapPanel();
        if (store is { } currentStore)
        {
            if (thread is { } currentThread && ResearchHost.For(currentStore.CapturePath) != null)
            {
                var profiles = new[] { PixProfile.Research, PixProfile.Frame, PixProfile.Full };
                var mode = new ComboBox
                {
                    ItemsSource = new[] { "RE9 研究 · 取证与本地导出", "整帧 · 取证与流程图", "完整 · 含工程与 UE 工具" },
                    SelectedIndex = Array.IndexOf(profiles, ResearchHost.Profile(currentStore.CapturePath, currentThread.ToolProfile)),
                };
                mode.SelectionChanged += (_, _) =>
                {
                    if (mode.SelectedIndex < 0) return;
                    currentThread.ToolProfile = profiles[mode.SelectedIndex];
                    Save(currentThread);
                };
                panel.Children.Add(Picker("工具模式", mode));
            }
            var projectLabel = Line(ProjectLabel());
            panel.Children.Add(projectLabel);
            string? chatId = thread?.Id;
            var pythonAccess = new CheckBox
            {
                Content = "允许本会话执行 UE Python",
                IsChecked = chatId != null && unrealScriptGrants.ContainsKey(chatId),
                IsEnabled = chatId != null && currentStore.Project is { Editor: "Unreal" },
                Margin = new Thickness(3, 6, 3, 2),
            };
            panel.Children.Add(pythonAccess);
            var pythonExplanation = Line("脚本继承 UE 编辑器的本机权限，包括访问文件和启动程序。授权在切换工程、关闭对话或重启 PIX 后失效。");
            pythonExplanation.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(pythonExplanation);
            pythonAccess.Checked += (_, _) =>
            {
                if (chatId != null && currentStore.Project is { Editor: "Unreal" } selected)
                    unrealScriptGrants[chatId] = new PixUnrealScriptGrant(selected.Id);
            };
            pythonAccess.Unchecked += (_, _) =>
            {
                if (chatId != null && unrealScriptGrants.Remove(chatId, out var grant)) grant.Revoke();
            };
            void UpdateProject(PixProject? selected)
            {
                currentStore.SelectProject(selected);
                RevokeUnrealGrants();
                unrealImports.Clear();
                pythonAccess.IsChecked = false;
                pythonAccess.IsEnabled = chatId != null && selected is { Editor: "Unreal" };
                projectLabel.Text = ProjectLabel();
            }
            panel.Children.Add(Button("选择 UE 导入文件", "为当前工程登记一个本地资源，凭编号导入", async () =>
            {
                if (currentStore.Project is not { Editor: "Unreal" } selected) return;
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择 UE 导入文件", Filter = "UE 资源 (*.png;*.tga;*.fbx;*.glb)|*.png;*.tga;*.fbx;*.glb",
                };
                if (picker.ShowDialog(dialog) != true) return;
                try
                {
                    var source = await PixUnrealImport.Register(selected.Id, picker.FileName, lifetime.Token);
                    if (currentStore.Project?.Id != selected.Id || closing) return;
                    unrealImports[source.Id] = source;
                    input.AppendText($"\nUE 导入文件 {source.Name}，登记编号 {source.Id}。");
                    feedback.Text = $"已登记 {source.Name}";
                }
                catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
                { feedback.Text = error.Message; }
                catch (OperationCanceledException) { }
            }));
            panel.Children.Add(Button("选择 Unreal 工程", "选择 .uproject 并绑定到当前捕获", () => Guard(() =>
            {
                var descriptor = new Microsoft.Win32.OpenFileDialog { Title = "选择 Unreal 工程", Filter = "Unreal 工程 (*.uproject)|*.uproject" };
                if (descriptor.ShowDialog(dialog) == true)
                    UpdateProject(PixProject.CreateUnreal(descriptor.FileName));
            })));
            panel.Children.Add(Button("指定 Unreal Editor", "为当前工程指定 UnrealEditor-Cmd.exe", () => Guard(() =>
            {
                if (currentStore.Project is not { Editor: "Unreal" } selected)
                    throw new InvalidOperationException("请先选择 Unreal 工程。");
                var executable = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择关联的 UnrealEditor-Cmd.exe",
                    Filter = "Unreal Editor (UnrealEditor-Cmd.exe)|UnrealEditor-Cmd.exe",
                };
                if (executable.ShowDialog(dialog) == true)
                {
                    var configured = selected with { EditorExecutable = executable.FileName };
                    PixUnrealEditor.Resolve(configured);
                    UpdateProject(configured);
                }
            })));
            panel.Children.Add(Button("解除项目绑定", "清除当前捕获的工程选择", () => Guard(() =>
            {
                UpdateProject(null);
            })));

            string ProjectLabel() => currentStore.Project is { } active
                ? $"{active.Editor} 工程 · {active.Descriptor ?? active.Root}" : "尚未选择工程";
        }
        var detect = Button("检测订阅", "检查 Codex 的 ChatGPT 订阅和模型目录", async () =>
        {
            feedback.Text = "正在检测 Codex 订阅…";
            await LoadModels();
            feedback.Text = status.Text;
            connection.Text = CodexClientPath.FindCodex() is { } codex ? "Codex · " + codex : "未找到 Codex";
            selection.ItemsSource = choices;
            selection.SelectedItem = Model;
        });
        Add(actions, detect, Button("完成", "返回对话", dialog.Close));
        panel.Children.Add(actions);
        dialog.ShowDialog();
    }

    internal void Close()
    {
        closing = true;
        RevokeUnrealGrants();
        unrealImports.Clear();
        StopShaderWatch();
        CapacityAvailable -= Pump;
        if (documents != null)
            documents.ActiveDocumentChanged -= ActiveDocumentChanged;
        pix.ChatMods.ActiveModChanged -= ReplayChanged;
        pix.ChatMods.ActiveModApplied -= ReplayChanged;
        Save();
        lifetime.Cancel();
        tick.Stop();
        monitor?.Close();
    }
}
