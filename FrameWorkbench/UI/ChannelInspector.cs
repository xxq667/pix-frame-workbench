using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.PIX;
using static FrameWorkbench.StudyControls;

namespace FrameWorkbench;

internal sealed partial class ChannelInspector
{
    private readonly EventNavigation navigation;
    private readonly Func<uint> nativeEvent;
    private readonly ChannelCanvas canvas = new();
    private readonly TextBlock title = Text("", true);
    private readonly TextBlock status = Text();
    private readonly TextBlock pixel = Text();
    private readonly TextBlock zoom = Text();
    private readonly TextBlock exposure = Text();
    private readonly WrapPanel brightness;
    private readonly TextBlock compareCaption = Text();
    private readonly TextBlock formula = Text();
    private readonly TextBlock stats = Text();
    private readonly TextBlock location = Text();
    private readonly StackPanel strip = new() { Orientation = Orientation.Horizontal };
    private readonly ComboBox bindings = new() { MinWidth = 110, MaxWidth = 390, Margin = new(3) };
    private readonly ComboBox mode = new() { Margin = new(3), ItemsSource = new[] {
        "视图数值", "原始码值", "UNORM", "SNORM", "sRGB 转线性", "RGB 法线", "XY 重建 Z", "八面体法线", "反相", "平方", "位域提取" } };
    private readonly ComboBox range = new() { Margin = new(3), ItemsSource = new[] { "按格式", "[0,1]", "[−1,1]" } };
    private readonly CheckBox flip = new() { Content = "翻转 Y", Margin = new(4), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox order = Entry("通道顺序 · 如 BGR、GA");
    private readonly TextBox bitStart = Entry("起始位 · 从 0 开始");
    private readonly TextBox bitLength = Entry("位数");
    private readonly TextBox mask = Entry("原始码值");
    private readonly TextBox sampleX = Entry("取样 X");
    private readonly TextBox sampleY = Entry("取样 Y");
    private readonly ToggleButton[] channels;
    private readonly WrapPanel packed;
    private readonly WrapPanel normals;
    private readonly WrapPanel masking;
    private readonly ListBox counts = new() { MaxHeight = 145, Margin = new(3) };
    private readonly StackPanel sideBody = new() { Margin = new(4) };
    private readonly StackPanel decodeControls = new();
    private readonly StackPanel annotationControls = new();
    private readonly StackPanel savedObservations = new();
    private readonly StackPanel upstream = new();
    private readonly StackPanel offers = new();
    private readonly TextBox alias = Entry("通道别名");
    private readonly TextBox proof = Entry("Shader 依据或实验结果", true);
    private readonly ComboBox grade = new() { ItemsSource = ChannelNote.Labels, SelectedIndex = 0, Margin = new(4) };
    private readonly TextBox evidenceAnchor = new() { MaxLength = 140, Margin = new(4),
        ToolTip = "Shader 例 GID 1387 PS t10.A L321-368。实验填写记录的 SHA-256。引用由记录人提供。" };
    private readonly Button add;
    private readonly Button previous;
    private readonly Button locate;
    private readonly Button retry;
    private (StudyPlace Target, bool PinPoint, StudyPlace? Prior)? failedRead;
    private readonly CheckBox comparable = new() { Content = "已核对同一信号、尺度和像素坐标", Margin = new(5) };
    private readonly TextBlock difference = Text();
    private readonly Dictionary<string, ChannelView> remembered = [];
    private readonly Stack<StudyPlace> back = new();
    private readonly List<(PassFact Fact, Button Button)> cards = [];
    private readonly ScrollViewer gallery;
    private readonly ToggleButton showGallery = new() { Content = "附件", ToolTip = "显示或收起输出缩略图，给画布留出空间",
        IsChecked = true, Margin = new(2), Padding = new(7,2,7,2) };
    private readonly Border fallback = new() { Width = 270, Visibility = Visibility.Collapsed };
    private readonly ScrollViewer side;
    private Border? external;
    private StudyJournal? journal;
    private StudyPlace? place;
    private StudyPlace? tracking;
    private ChannelSurface? surface;
    private ChannelSurface.Decoder? decoder;
    private BitmapSource? preview, original;
    private ChannelReference? reference;
    private string? signature;
    private bool syncing, peeking, editing;
    private string? editingKey;
    private CancellationTokenSource lifetime = new();
    private CancellationTokenSource? load, render, measure, thumbnails;
    private (StudyPlace Place, (int, int?) Bank)? paused;
    internal DockPanel View { get; } = new() { Visibility = Visibility.Collapsed, LastChildFill = true };
    internal bool Opened => View.Visibility == Visibility.Visible;
    internal PassFact? ActiveBinding => bindings.SelectedItem is Option item ? item.Fact : null;
    internal BitmapSource? DecodedImage => preview;
    internal string LockedSample => canvas.State is { X: int x, Y: int y } && decoder != null ? decoder.Inspect(x,y) : "";
    internal StudyPlace? Current => place == null ? null : place with { View = decoder == null ? null : canvas.State };
    private sealed record Option(PassFact Fact)
    {
        public override string ToString() => $"{(Fact.Binding.Role == "Input" ? "输入" : "输出")} · {Fact.Binding.Slot} · #{Fact.Resource} · {Fact.Binding.Format}";
    }
    private sealed record CountRow(int Value, int Count, int Total)
    {
        public override string ToString() => $"{Value,5}   ·   {Count:N0}    ({100d * Count / Total:F2}%)";
    }
    private sealed record ChannelReference(StudyPlace Place, ChannelSurface Surface, BitmapSource Image)
    {
        internal ChannelSurface.Decoder Decoder { get; } = new(Surface, Place.View!.Recipe);
    }

    internal ChannelInspector(EventNavigation navigation, Action close, Func<uint> nativeEvent)
    {
        this.navigation = navigation;
        this.nativeEvent = nativeEvent;
        View.SetBinding(Panel.BackgroundProperty, EventRuler.ThemeBrush(PIXTheme.WindowBackgroundBrushProperty, SystemColors.WindowBrush));
        View.SetBinding(TextElement.ForegroundProperty, EventRuler.ThemeBrush(PIXTheme.ControlForegroundBrushProperty, SystemColors.WindowTextBrush));
        Panel.SetZIndex(View, 25);
        AutomationProperties.SetName(View, "通道分析画布");
        AutomationProperties.SetName(mode, "解码方式");
        AutomationProperties.SetName(range, "法线输入范围");
        AutomationProperties.SetName(bindings, "分析纹理绑定");
        AutomationProperties.SetName(counts, "码值分布");
        FrameFlowPanel.ConfigureList(counts);
        previous = Button("‹ 返回", GoBack, "返回上一个观察点");
        locate = Button("定位原生事件", Locate, "退出分析并在事件树里定位此处的队列和原生行");
        add = navigation.StudyButton(() => Current);
        var head = new DockPanel();
        var mainActions = Line(Button("效果专题", () => navigation.ShowStudy()), Button("退出分析", close, "返回原生纹理"));
        DockPanel.SetDock(mainActions, Dock.Right);
        head.Children.Add(mainActions);
        var commands = Line(previous, title, locate, add);
        head.Children.Add(commands);
        Top(View, head);
        gallery = new ScrollViewer { Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new(3, 0, 3, 0) };
        Top(View, gallery);
        var quick = Line();
        channels = new[] { "R", "G", "B", "A", "RG", "BA", "RGB" }.Select(code =>
        {
            var button = new ToggleButton { Content = code, Margin = new(1), MinWidth = 26, Padding = new(4,2,4,2), ToolTip = "查看 " + code };
            button.Click += (_, _) => ChooseChannels(code);
            quick.Children.Add(button);
            return button;
        }).ToArray();
        var hold = Button("按住原图", () => { }, "按住或在画布上按住空格对照原始视图");
        hold.PreviewMouseLeftButtonDown += (_, _) => Peek(true);
        hold.PreviewMouseLeftButtonUp += (_, _) => Peek(false);
        hold.LostMouseCapture += (_, _) => Peek(false);
        var select = new ToggleButton { Content = "框选", ToolTip = "也可按住 Shift 拖动", Padding = new(7,2,7,2), Margin = new(2) };
        select.Click += (_, _) => canvas.SelectArea = select.IsChecked == true;
        quick.Children.Add(hold);
        quick.Children.Add(select);
        quick.Children.Add(Button("全图", canvas.ClearArea, "清除统计选区"));
        quick.Children.Add(Button("适应", () => canvas.Fit()));
        quick.Children.Add(Button("1:1", () => canvas.Fit(true)));
        quick.Children.Add(showGallery);
        showGallery.Click += (_, _) => UpdateGallery();
        quick.Children.Add(zoom);
        Top(View, quick);
        DockPanel.SetDock(fallback, Dock.Right);
        View.Children.Add(fallback);
        compareCaption.Visibility = Visibility.Collapsed;
        Top(View, compareCaption);
        DockPanel.SetDock(status, Dock.Bottom);
        DockPanel.SetDock(pixel, Dock.Bottom);
        status.Opacity = .85;
        View.Children.Add(status);
        View.Children.Add(pixel);
        View.Children.Add(canvas);
        canvas.Hover += Hover;
        canvas.Peek += Peek;
        canvas.SelectionChanged += Measure;
        canvas.ViewChanged += () => zoom.Text = $"×{canvas.State.Zoom:F2}";
        canvas.ContextMenu = new ContextMenu();
        navigation.AppendStudyActions(canvas.ContextMenu, () => Current, false);

        sideBody.Children.Add(Text("当前绑定", true));
        sideBody.Children.Add(bindings);
        sideBody.Children.Add(location);
        retry = Button("重新读取此视图", () =>
        {
            if (failedRead is { } pending && Opened && navigation.StudyActive)
                Load(pending.Target, pending.PinPoint, pending.Prior);
        }, "再次核对同一事件、槽位和子资源，保留原来的 Mip、切片和样本");
        retry.Visibility = Visibility.Collapsed;
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        sideBody.Children.Add(retry);
        sideBody.Children.Add(decodeControls);
        decodeControls.Children.Add(Text("解码方式", true));
        decodeControls.Children.Add(mode);
        order.Width = 60;
        order.MaxLength = 3;
        order.CharacterCasing = CharacterCasing.Upper;
        decodeControls.Children.Add(Line(Text("顺序"), order, Button("应用", ApplyText)));
        normals = Line(Text("范围"), range, flip);
        bitStart.Width = bitLength.Width = 42;
        packed = Line(Text("起始位"), bitStart, Text("位数"), bitLength, Button("提取", ApplyText));
        decodeControls.Children.Add(normals);
        decodeControls.Children.Add(packed);
        decodeControls.Children.Add(formula);
        brightness = Line(exposure, Button("−1", () => ChangeExposure(-1), "预览亮度减半"),
            Button("＋1", () => ChangeExposure(1), "预览亮度加倍"), Button("归零", () => ChangeExposure(0), "恢复显示亮度"));
        brightness.ToolTip = "仅影响显示，原始码值、解码值和统计保持不变。";
        decodeControls.Children.Add(brightness);
        sampleX.Width = sampleY.Width = 60;
        decodeControls.Children.Add(Line(Text("X"), sampleX, Text("Y"), sampleY, Button("固定", PinPoint), Button("解除", canvas.Unpin)));
        decodeControls.Children.Add(Text("通道统计", true));
        decodeControls.Children.Add(stats);
        mask.Width = 65;
        masking = Line(Text("码值"), mask, Button("高亮", ApplyMask), Button("清除", () => Highlight(null)));
        decodeControls.Children.Add(masking);
        decodeControls.Children.Add(counts);
        decodeControls.Children.Add(Section("并排观察", CompareControls()));
        annotationControls.Children.Add(savedObservations);
        annotationControls.Children.Add(Text("当前通道别名"));
        annotationControls.Children.Add(alias);
        annotationControls.Children.Add(Text("用途与验证依据"));
        annotationControls.Children.Add(proof);
        annotationControls.Children.Add(grade);
        annotationControls.Children.Add(Text("Shader 行引用或实验 SHA-256"));
        annotationControls.Children.Add(evidenceAnchor);
        annotationControls.Children.Add(aliasStatus);
        annotationControls.Children.Add(Line(Button("保存标注", () => SaveAlias(false)), Button("撤销", UndoAlias),
            Button("恢复原名", () => SaveAlias(true))));
        annotationControls.Children.Add(offers);
        decodeControls.Children.Add(Section("通道别名与依据", annotationControls, true));
        var links = new StackPanel();
        links.Children.Add(Line(Button("资源历史", ReadNeighbours), Button("Shader", OpenShader), Button("询问 AI", Ask)));
        links.Children.Add(upstream);
        sideBody.Children.Add(Section("写入与读取", links, true));
        side = Scroll(sideBody);
        bindings.SelectionChanged += (_, _) =>
        {
            if (!syncing && bindings.SelectedItem is Option choice) Switch(choice.Fact);
        };
        mode.SelectionChanged += (_, _) => { if (!syncing) ChangeMode(); };
        range.SelectionChanged += (_, _) => { if (!syncing) ApplyText(); };
        flip.Click += (_, _) => ApplyText();
        counts.SelectionChanged += (_, _) => { if (!syncing && counts.SelectedItem is CountRow row) Highlight(row.Value); };
        foreach (var box in new[] { order, bitStart, bitLength, mask, sampleX, sampleY })
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                if (box == mask) ApplyMask(); else if (box == sampleX || box == sampleY) PinPoint(); else ApplyText();
            };
        void MarkEdited()
        {
            if (syncing) return;
            editing = true;
            aliasStatus.Text = "草稿 · 点击保存后写入标注";
        }
        alias.TextChanged += (_, _) => MarkEdited();
        proof.TextChanged += (_, _) => MarkEdited();
        grade.SelectionChanged += (_, _) => MarkEdited();
        evidenceAnchor.TextChanged += (_, _) => MarkEdited();
        View.IsVisibleChanged += (_, _) => AttachSide();
        View.SizeChanged += (_, _) => fallback.Width = Math.Clamp(View.ActualWidth * .36, 195, 300);
    }

    private static Expander Section(string title, UIElement element, bool expanded = false) =>
        new() { Header = title, Content = element, IsExpanded = expanded, Margin = new(2,5,2,3) };

    internal void Attach(Border host)
    {
        if (external != host)
        {
            external = host;
            host.IsVisibleChanged += (_, _) => AttachSide();
        }
        AttachSide();
    }

    private void AttachSide()
    {
        if (external == null) return;
        bool useExternal = external.IsVisible;
        Border target = useExternal ? external : fallback;
        if (side.Parent is Border parent && (parent != target || !Opened)) parent.Child = null;
        fallback.Visibility = !useExternal && Opened ? Visibility.Visible : Visibility.Collapsed;
        if (Opened && target.Child != side) target.Child = side;
    }

    private void Touch(string value) => status.Text = value;
    private void SetTitle(StudyPlace target)
    {
        uint native = nativeEvent();
        title.Text = "分析 · " + target.Label + (native != uint.MaxValue && native != target.Global ? $"　│　原生画布 GID {native}" : "");
    }
    private static void Stop(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }
    private static CancellationToken Restart(ref CancellationTokenSource? source, CancellationToken parent)
    {
        Stop(ref source);
        source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        return source.Token;
    }

    internal void Open(StudyPlace target, bool remember = true, bool pinPoint = false)
    {
        if (!navigation.StudyActive) return;
        tracking = null;
        if (remember && Current is { } active && active.Key != target.Key && back.Count < 100) back.Push(active);
        View.Visibility = Visibility.Visible;
        AttachSide();
        Load(target, pinPoint);
    }

    internal void Follow(StudyPlace action)
    {
        if (!Opened || !navigation.StudyActive) return;
        if (Current is { Texture: not null, View: not null } active) tracking = active;
        Load(action, false, tracking);
    }

    internal static PassFact? MatchingSlot(IEnumerable<PassFact> items, SampleBinding? prior)
    {
        if (prior?.Position == null) return null;
        var matches = items.Where(f => f.Binding.Kind == "Texture" && f.Binding.Position == prior.Position &&
            f.Binding.Role == prior.Role && f.Binding.Format == prior.Format).Take(2).ToArray();
        return matches is [var one] ? one : null;
    }

    private void GoBack()
    {
        if (back.TryPop(out var target)) Open(target, false);
    }

    private void Locate()
    {
        if (place == null) return;
        try { navigation.StudyGo(place); }
        catch (Exception ex) { Touch(ex.Message); }
    }

    private void Switch(PassFact fact)
    {
        if (place?.Texture != null && EffectIndex.Same(place.Texture, fact)) return;
        Open(StudyPlace.At(fact, revision: place?.Revision));
    }

    internal void Hide(bool clear = false)
    {
        paused = null;
        tracking = null;
        failedRead = null;
        Remember();
        Stop(ref load); Stop(ref render); Stop(ref measure); Stop(ref thumbnails);
        View.Visibility = Visibility.Collapsed;
        AttachSide();
        surface = null; decoder = null; original = preview = null;
        readyRecipe = null; measured = null; measuredWith = null; measuredArea = null;
        place = null;
        canvas.Set(null, new(new()));
        if (clear)
        {
            reference = null;
            comparing = false;
            journal = null;
            remembered.Clear();
            drafts.Clear();
            back.Clear();
            strip.Children.Clear();
            cards.Clear();
        }
    }

    internal void Pause()
    {
        if (!Opened || Current is not { } current) return;
        paused = (decoder == null ? place! : current, navigation.StudyBank);
        Stop(ref load); Stop(ref render); Stop(ref measure); Stop(ref thumbnails);
    }

    internal void Resume()
    {
        if (paused is not { } pending || !Opened) return;
        paused = null;
        if (pending.Bank == navigation.StudyBank) Open(pending.Place, remember: false);
        else navigation.ResetStudy();
    }

    internal void Dispose()
    {
        Hide(true);
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private void Remember()
    {
        if (Current is { Texture: not null, View: { } state } active && decoder != null)
            remembered[active.TextureKey] = state;
        SaveDraft();
    }

    private async void Load(StudyPlace target, bool pinPoint, StudyPlace? prior = null)
    {
        Remember();
        var oldState = prior?.View ?? (decoder == null ? null : canvas.State);
        long? oldWidth = prior?.Texture?.Binding.Width ?? surface?.Width;
        long? oldHeight = prior?.Texture?.Binding.Height ?? surface?.Height;
        bool sameAction = place?.EventKey == target.EventKey;
        var token = Restart(ref load, lifetime.Token);
        Stop(ref measure); Stop(ref render);
        if (!sameAction) Stop(ref thumbnails);
        place = target;
        failedRead = null;
        retry.Visibility = Visibility.Collapsed;
        journal = null;
        signature = editingKey = null;
        previous.IsEnabled = back.Count > 0;
        locate.IsEnabled = true;
        add.IsEnabled = false;
        annotationControls.IsEnabled = false;
        decodeControls.Visibility = Visibility.Collapsed;
        original = preview = null;
        decoder = null; surface = null;
        readyRecipe = null; measured = null; measuredWith = null; measuredArea = null;
        comparable.IsChecked = false;
        comparable.IsEnabled = false;
        peeking = false;
        canvas.Set(null, new(new()));
        compareCaption.Visibility = Visibility.Collapsed;
        pixel.Text = location.Text = formula.Text = stats.Text = difference.Text = aliasStatus.Text = "";
        foreach (var b in channels) { b.IsEnabled = false; b.IsChecked = false; }
        SetTitle(target);
        savedObservations.Children.Clear();
        upstream.Children.Clear();
        offers.Children.Clear();
        sideBody.IsEnabled = false;
        syncing = true;
        counts.ItemsSource = null;
        alias.Clear(); proof.Clear(); evidenceAnchor.Clear(); grade.SelectedIndex = 0;
        if (!sameAction) { bindings.ItemsSource = null; cards.Clear(); strip.Children.Clear(); UpdateGallery(); }
        syncing = false;
        Touch("正在核对绑定并读取原生纹理…");
        try
        {
            var items = navigation.FlowReplayReady ? await navigation.StudyBindings(target, token) : navigation.Studies.Facts(target);
            token.ThrowIfCancellationRequested();
            var match = MatchingSlot(items, prior?.Texture?.Binding);
            var selected = target.Texture == null ? match ?? items.FirstOrDefault(f => f.Binding.Kind == "Texture") :
                items.FirstOrDefault(f => EffectIndex.Same(f, target.Texture));
            if (target.Texture != null && selected == null && !navigation.FlowReplayReady) selected = target.Texture;
            SetupBindings(items, selected, sameAction);
            sideBody.IsEnabled = true;
            if (selected == null)
                throw new InvalidOperationException(target.Texture == null ? "该事件没有可读取的纹理。" : "待定位 · 原纹理绑定已变化。");
            target = StudyPlace.At(selected, target.Point, target.Revision) with { View = target.View, Title = target.Title };
            place = target;
            SetTitle(target);
            location.Text = $"Q{target.Queue} · GID {target.Global} · {selected.Binding.Width}×{selected.Binding.Height}\n" +
                $"视图 Mip {target.Point?.Mip} · 切片 {target.Point?.Slice} · 样本 {target.Point?.Sample} · " +
                (selected.Binding.Role == "Input" ? "事件输入" : "事件输出 / 读写") + $" · 原生行 {target.Index}";
            if (prior?.Texture is { } previousFact && match == null)
                location.Text += $"\n{previousFact.Binding.Slot} 未匹配原格式 · 已选择 {selected.Binding.Slot}";
            PresentLinks(target);
            _ = LoadJournal(target, token);
            var value = await navigation.StudySurface(target, token);
            token.ThrowIfCancellationRequested();
            surface = value;
            if (value.ResourceMip != 0) location.Text += $"\n对应原资源 Mip {value.ResourceMip}";
            if (selected.Binding.Format != value.Format)
                location.Text += $"\n{selected.Binding.Slot} 独立平面 · {value.Format}";
            var state = target.View ?? remembered.GetValueOrDefault(target.TextureKey);
            bool compatible = oldWidth == value.Width && oldHeight == value.Height &&
                (prior == null || match != null);
            if (state != null && target.View == null && (sameAction || match != null) && oldState != null && compatible)
                state = state with { X = oldState.X, Y = oldState.Y, Area = oldState.Area,
                    Zoom = oldState.Zoom, CenterX = oldState.CenterX, CenterY = oldState.CenterY };
            if (state == null)
            {
                var recipe = new ChannelRecipe(value.OriginalChannels);
                if (oldState != null && compatible)
                {
                    if (sameAction || match != null)
                    {
                        // Keep the active channel while stepping through MRTs. Never infer a packing convention across draws.
                        var channelsOnly = new ChannelRecipe(oldState.Recipe.Swizzle);
                        try { _ = new ChannelSurface.Decoder(value, channelsOnly); recipe = channelsOnly; }
                        catch (ArgumentException) { }
                    }
                    state = oldState with { Recipe = recipe, Exposure = 0 };
                }
                else state = new(recipe);
                if (oldState != null && !compatible) location.Text += "\n尺寸或绑定变化 · 未沿用取样或选区";
            }
            if (pinPoint && target.Point is { } p) state = state with { X = p.X, Y = p.Y };
            ValidateView(value, state);
            _ = new ChannelSurface.Decoder(value, state.Recipe);
            Apply(state);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            failedRead = (target, pinPoint, prior);
            retry.Visibility = Visibility.Visible;
            sideBody.IsEnabled = true;
            surface = null;
            string reason = ex.Message.StartsWith("仅预览 · ") ? ex.Message["仅预览 · ".Length..] : ex.Message;
            Touch(reason);
            location.Text += "\n" + reason;
            if (place?.Texture != null && bindings.SelectedItem is Option)
            {
                try
                {
                    if (await navigation.StudyPreview(place, token) is BitmapSource png && !token.IsCancellationRequested)
                    {
                        canvas.Set(png, new(new()));
                        title.Text += " · 仅预览";
                        Touch("仅预览 · " + reason);
                    }
                }
                catch (Exception) { /* Keep the original, more specific reason. */ }
            }
        }
    }

    private static void ValidateView(ChannelSurface value, ChannelView state)
    {
        if (!double.IsFinite(state.Zoom) || state.Zoom <= 0 || state.Zoom > 16384 || state.Exposure is < -12 or > 12 ||
            !double.IsFinite(state.CenterX) || !double.IsFinite(state.CenterY) || state.X.HasValue != state.Y.HasValue ||
            state.CenterX is < 0 or > 1 || state.CenterY is < 0 or > 1 ||
            state.Area is { } area && !area.Fits(value.Width, value.Height) ||
            state.X < 0 || state.Y < 0 || state.X >= value.Width || state.Y >= value.Height)
            throw new ArgumentException("已保存的取样点或视图不适用于该纹理。");
    }

    private void SetupBindings(PassFact[] items, PassFact? selected, bool sameAction)
    {
        syncing = true;
        var options = items.Where(f => f.Binding.Kind == "Texture").Select(f => new Option(f)).ToArray();
        bindings.ItemsSource = options;
        bindings.SelectedItem = options.FirstOrDefault(t => t.Fact == selected);
        syncing = false;
        var outputs = options.Where(o => o.Fact.Binding.Role == "Output").Take(16).ToArray();
        if (!sameAction || !cards.Select(c => c.Fact).SequenceEqual(outputs.Select(o => o.Fact)))
        {
            Stop(ref thumbnails);
            cards.Clear(); strip.Children.Clear();
            foreach (var option in outputs)
            {
                var f = option.Fact;
                var thumbnail = new Image { Height = 48, Stretch = Stretch.Uniform };
                var stack = new StackPanel { Width = 112 };
                stack.Children.Add(thumbnail);
                var name = Text(f.Binding.Slot);
                name.TextWrapping = TextWrapping.NoWrap;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.Margin = new(2);
                stack.Children.Add(name);
                var format = Text(CompactFormat(f.Binding.Format));
                format.FontSize = 11;
                format.TextWrapping = TextWrapping.NoWrap;
                format.TextTrimming = TextTrimming.CharacterEllipsis;
                format.Margin = new(2,0,2,2);
                stack.Children.Add(format);
                var b = Button(f.Binding.Slot, () => Switch(f), option.ToString());
                if (f.Binding.Slot == "Depth") b.Margin = new(12, 2, 2, 2);
                AutomationProperties.SetName(b, option.ToString());
                b.Padding = new(2);
                b.Content = stack;
                b.ContextMenu = new ContextMenu();
                navigation.AppendStudyActions(b.ContextMenu, () => StudyPlace.At(f), true);
                cards.Add((f, b));
                strip.Children.Add(b);
            }
        }
        UpdateGallery();
        foreach (var (fact, b) in cards)
        {
            if (b.Content is StackPanel stack && stack.Children[1] is TextBlock name)
            {
                name.Text = (fact == selected ? "●  " : "") + fact.Binding.Slot.Split(',')[0];
                name.FontWeight = fact == selected ? FontWeights.Bold : FontWeights.Normal;
            }
            b.BorderThickness = new(fact == selected ? 2 : 1);
        }
        if (cards.FirstOrDefault(c => c.Fact == selected).Button is { } active)
            active.BringIntoView();
    }

    private void UpdateGallery()
    {
        showGallery.Visibility = cards.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        gallery.Visibility = cards.Count > 0 && showGallery.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (gallery.Visibility != Visibility.Visible) Stop(ref thumbnails);
        else if (thumbnails == null) LoadThumbnails(Restart(ref thumbnails, lifetime.Token));
    }

    private static string CompactFormat(string name) => name switch
    {
        "R10G10B10A2_UNORM" => "RGB10A2 UNORM",
        "R11G11B10_FLOAT" => "R11G11B10 FLOAT",
        "D32_FLOAT_S8X24_UINT" => "D32F + S8",
        _ => name.Replace("R8G8B8A8", "RGBA8").Replace("R16G16B16A16", "RGBA16")
            .Replace("_UNORM_SRGB", " sRGB").Replace('_', ' ')
    };

    private async void LoadThumbnails(CancellationToken token)
    {
        try
        {
            await Task.Delay(170, token);
            foreach (var (fact, button) in cards.ToArray())
            {
                token.ThrowIfCancellationRequested();
                if (button.Content is not StackPanel stack || stack.Children[0] is not Image image || image.Source != null) continue;
                try
                {
                    var result = await navigation.StudyPreview(StudyPlace.At(fact), token);
                    if (!token.IsCancellationRequested) image.Source = result;
                }
                catch (Exception e) when (e is not OperationCanceledException) { button.ToolTip += "\n" + e.Message; }
            }
        }
        catch (OperationCanceledException) { }
    }
}
