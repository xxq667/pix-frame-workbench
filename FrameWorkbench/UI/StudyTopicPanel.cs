using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static FrameWorkbench.StudyControls;

namespace FrameWorkbench;

internal sealed class StudyTopicPanel
{
    private readonly EventNavigation navigation;
    private readonly ListBox topics = new() { Margin = new(3), MinHeight = 60 };
    private readonly ListBox rows = new() { Margin = new(3) };
    private readonly SemaphoreSlim thumbnails = new(2);
    private readonly Dictionary<string, BitmapSource> samples = [];
    private readonly Dictionary<string, Image> visibleThumbnails = [];
    private readonly CheckBox showExcluded = new() { Content = "显示已排除", Margin = new(4), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock status = Text();
    private readonly TextBlock totals = Text();
    private readonly TextBlock help = Text();
    private readonly TextBox filter = Entry("按 GID、用途或槽位筛选");
    private readonly TextBox notes = Entry("观察与依据", true);
    private readonly TextBox experiment = Entry("UE 实验记录", true);
    private readonly Image experimentImage = new() { Stretch = Stretch.Uniform, MaxHeight = 230 };
    private readonly StackPanel details = new();
    private readonly ScrollViewer evidence;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly TabControl right = new() { Margin = new(3) };
    private readonly TabItem inspection;
    private CancellationTokenSource lifetime = new();
    private CancellationTokenSource? reading, listing;
    private StudyJournal? journal;
    private string? current, imageHash, requestedTopic, requestedKey;
    private bool refreshing, dirty, closed;
    private int generation;
    internal DockPanel View { get; } = new();
    private StudyStep? Selected => rows.SelectedItem as StudyStep;

    internal StudyTopicPanel(EventNavigation navigation)
    {
        this.navigation = navigation;
        var layout = new Grid { Margin = new(3) };
        var menu = new DockPanel();
        Top(menu, Text("效果专题", true));
        Top(menu, Button("＋ 新建专题", Create));
        menu.Children.Add(topics);
        var middle = new DockPanel();
        Top(middle, Text("观察步骤 · 搜索 GID、用途或槽位", true));
        Top(middle, filter);
        Top(middle, Line(showExcluded, Button("重新读取", () => Load())));
        Top(middle, totals);
        middle.Children.Add(rows);
        filter.TextChanged += (_, _) => Refresh();
        showExcluded.Click += (_, _) => Refresh();
        AutomationProperties.SetName(topics, "效果专题列表");
        AutomationProperties.SetName(rows, "专题观察步骤");
        FrameFlowPanel.ConfigureList(topics);
        FrameFlowPanel.ConfigureList(rows);
        ScrollViewer.SetHorizontalScrollBarVisibility(rows, ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(topics, ScrollBarVisibility.Disabled);
        rows.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VirtualizingPanel.SetIsVirtualizing(rows, true);
        VirtualizingPanel.SetScrollUnit(rows, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLengthUnit(rows, VirtualizationCacheLengthUnit.Page);
        VirtualizingPanel.SetCacheLength(rows, new VirtualizationCacheLength(.25));
        var cell = new FrameworkElementFactory(typeof(DockPanel));
        cell.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 5, 4, 5));
        var thumb = new FrameworkElementFactory(typeof(Image));
        thumb.SetValue(DockPanel.DockProperty, Dock.Left);
        thumb.SetValue(FrameworkElement.WidthProperty, 120d);
        thumb.SetValue(FrameworkElement.HeightProperty, 76d);
        thumb.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 9, 0));
        thumb.SetValue(Image.StretchProperty, Stretch.Uniform);
        thumb.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler(LoadThumbnail));
        cell.AppendChild(thumb);
        var lines = new FrameworkElementFactory(typeof(StackPanel));
        foreach (string key in new[] { "Caption", "Purpose", "BindingSummary", "Reason" })
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(key));
            text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            text.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 1));
            text.SetValue(TextBlock.FontSizeProperty, key == "Purpose" ? 14d : 12d);
            if (key == "Purpose") text.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            lines.AppendChild(text);
        }
        cell.AppendChild(lines);
        rows.ItemTemplate = new DataTemplate { VisualTree = cell };
        rows.SizeChanged += (_, _) =>
        {
            int width = rows.ActualWidth switch { >= 370 => 120, >= 265 => 76, _ => 0 };
            if (width != thumbnailWidth)
            {
                thumbnailWidth = width;
                if (rows.Items.Count > 0) rows.Items.Refresh();
            }
        };
        topics.SelectionChanged += (_, _) =>
        {
            if (!refreshing && topics.SelectedItem is string name)
                Guard(() =>
                {
                    if (!Flush())
                    {
                        refreshing = true;
                        topics.SelectedItem = current;
                        refreshing = false;
                        return;
                    }
                    Choose(name);
                });
        };
        rows.SelectionChanged += (_, _) => { if (!refreshing) Inspect(); };
        rows.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(rows, source) is ListBoxItem { Content: StudyStep { Stale: false } item })
                Guard(() => navigation.AnalyzeStudy(navigation.Studies.Representative(item.Place)));
        };
        evidence = Scroll(details);
        inspection = new TabItem { Header = "步骤证据", Content = evidence };
        right.Items.Add(inspection);
        var log = new StackPanel { Margin = new(6) };
        log.Children.Add(Text("观察与依据", true));
        log.Children.Add(notes);
        log.Children.Add(Text("UE 实验", true));
        log.Children.Add(help);
        log.Children.Add(experiment);
        log.Children.Add(Line(Button("保存记录", () => Flush()), Button("加入结果图…", ImportImage),
            Button("移除图", () => { imageHash = null; experimentImage.Source = null; dirty = true; Flush(); })));
        log.Children.Add(experimentImage);
        right.Items.Add(new TabItem { Header = "笔记与 UE 实验", Content = Scroll(log) });
        right.SelectedItem = inspection;
        void Changed(object sender, TextChangedEventArgs e)
        {
            if (refreshing) return;
            dirty = true;
            saveTimer.Stop(); saveTimer.Start();
        }
        notes.TextChanged += Changed;
        experiment.TextChanged += Changed;
        saveTimer.Tick += (_, _) => Flush();
        View.Unloaded += (_, _) => { if (!closed) Suspend(preserveTopic: true); };
        View.Loaded += (_, _) => { if (!closed && View.IsVisible && navigation.StudyActive) Load(); };
        DockPanel.SetDock(status, Dock.Bottom);
        View.Children.Add(status);
        View.Children.Add(layout);
        layout.ColumnDefinitions.Add(new() { Width = new(144) });
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = new(1.45, GridUnitType.Star) });
        layout.RowDefinitions.Add(new());
        layout.RowDefinitions.Add(new() { Height = new(0) });
        layout.Children.Add(menu);
        layout.Children.Add(middle);
        layout.Children.Add(right);
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(right, 2);
        layout.SizeChanged += (_, _) =>
        {
            bool compact = layout.ActualWidth < 680;
            layout.ColumnDefinitions[0].Width = new(compact ? 118 : 144);
            layout.ColumnDefinitions[2].Width = compact ? new(0) : new(1.45, GridUnitType.Star);
            layout.RowDefinitions[1].Height = compact ? new(1.5, GridUnitType.Star) : new(0);
            Grid.SetRow(right, compact ? 1 : 0);
            Grid.SetColumn(right, compact ? 0 : 2);
            Grid.SetColumnSpan(right, compact ? 2 : 1);
        };
    }

    private int thumbnailWidth;
    private bool thumbnailSpace => thumbnailWidth > 0;
    private static string ThumbnailKey(StudyPlace place) => $"observation/{place.Key}/{place.View?.Exposure}";

    private void KeepThumbnail(string key, BitmapSource bitmap)
    {
        if (samples.Count >= 96) samples.Remove(samples.Keys.First());
        samples[key] = bitmap;
    }

    // Reuse the exact mask already displayed on the right. Scrolling over saved
    // observations should never submit a GPU replay for every row.
    private void RememberPreview(StudyStep step, BitmapSource preview)
    {
        string key = ThumbnailKey(step.Place);
        if (!samples.TryGetValue(key, out var thumbnail))
        {
            var visual = new DrawingVisual();
            double fit = Math.Min(192d / preview.PixelWidth, 112d / preview.PixelHeight);
            int width = Math.Max(1, (int)(preview.PixelWidth * fit)), height = Math.Max(1, (int)(preview.PixelHeight * fit));
            using (var dc = visual.RenderOpen()) dc.DrawImage(preview, new Rect(0,0,width,height));
            var bitmap = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            KeepThumbnail(key, thumbnail = bitmap);
        }
        if (visibleThumbnails.TryGetValue(key, out var image) && image.IsLoaded && ReferenceEquals(image.DataContext, step))
        {
            image.ToolTip = step.Place.Label;
            image.Source = thumbnail;
            image.Visibility = Visibility.Visible;
        }
    }

    private async void LoadThumbnail(object sender, RoutedEventArgs args)
    {
        if (sender is not Image image || image.DataContext is not StudyStep step) return;
        image.Visibility = Visibility.Collapsed;
        image.Source = null;
        var place = step.Place;
        if (!thumbnailSpace || step.Stale || closed) return;
        image.Width = thumbnailWidth;
        image.Height = Math.Ceiling(thumbnailWidth * .63);
        if (place.View != null || step.Pinned && navigation.Studies.Preview(place) == null)
        {
            string saved = ThumbnailKey(place);
            visibleThumbnails[saved] = image;
            if (samples.TryGetValue(saved, out var result))
            {
                image.ToolTip = place.Label;
                image.Source = result;
                image.Visibility = Visibility.Visible;
            }
            return;
        }
        if (navigation.StudyDocument is not { } doc ||
            navigation.Studies.Preview(place) is not { Sha256: { Length: 64 } hash } preview) return;
        var token = listing?.Token ?? lifetime.Token;
        bool gray = EventNavigation.GrayStudyPreview(preview);
        string key = hash + (gray ? "-gray" : "");
        try
        {
            if (!samples.TryGetValue(key, out var thumbnail))
            {
                await thumbnails.WaitAsync(token);
                try
                {
                    if (!image.IsLoaded || !ReferenceEquals(image.DataContext, step) || !navigation.IsCurrentFlow(doc)) return;
                    var bytes = await navigation.ReadSharedFlowImage(doc, preview);
                    token.ThrowIfCancellationRequested();
                    if (bytes == null) return;
                    thumbnail = await Task.Run(() =>
                    {
                        using var memory = new MemoryStream(bytes);
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.StreamSource = memory;
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelWidth = 192;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        return gray ? TextureBrowser.TextureReplay.GrayChannel(bitmap, "r") : (BitmapSource)bitmap;
                    }, token);
                    KeepThumbnail(key, thumbnail);
                }
                finally { thumbnails.Release(); }
            }
            if (token.IsCancellationRequested || !ReferenceEquals(image.DataContext, step) || !image.IsLoaded ||
                !navigation.IsCurrentFlow(doc) || !thumbnailSpace) return;
            image.ToolTip = "帧图预览 · " + preview.Caption + (gray ? " · R 灰度" : "");
            image.Source = thumbnail;
            image.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("专题缩略图 {0}", ex.Message); }
    }

    internal void Suspend(bool preserveTopic = false)
    {
        generation++;
        if (!preserveTopic) requestedTopic = requestedKey = null;
        Flush();
        lifetime.Cancel();
        lifetime.Dispose();
        lifetime = new();
        reading?.Cancel();
        listing?.Cancel();
    }

    internal void Close()
    {
        closed = true;
        Suspend();
        lifetime.Dispose();
        reading?.Dispose();
        listing?.Dispose();
        reading = listing = null;
        if (journal != null) journal.Updated -= OnUpdate;
    }

    internal async void Load(string? name = null, string? key = null)
    {
        if (closed || !navigation.StudyActive) return;
        if (name != null || key != null) { requestedTopic = name; requestedKey = key; }
        int version = ++generation;
        var token = lifetime.Token;
        try
        {
            if (!Flush()) return;
            reading?.Cancel();
            string? selectedKey = requestedKey ?? (requestedTopic == null || requestedTopic == current ? Selected?.Place.Key : null);
            if (journal == null || !navigation.CurrentStudy(journal))
            {
                refreshing = true;
                rows.ItemsSource = topics.ItemsSource = null;
                notes.Clear(); experiment.Clear(); details.Children.Clear();
                experimentImage.Source = null;
                totals.Text = help.Text = "";
                right.IsEnabled = false;
                refreshing = false;
            }
            status.Text = "核对捕获与本地研究记录…";
            var loaded = await navigation.StudyAsync(token);
            if (version != generation || token.IsCancellationRequested) return;
            if (journal != loaded)
            {
                samples.Clear();
                if (journal != null) journal.Updated -= OnUpdate;
                journal = loaded;
                journal.Updated += OnUpdate;
            }
            var names = journal.Data.Topics.Select(t => t.Name).ToArray();
            refreshing = true;
            topics.ItemsSource = names;
            if (requestedTopic != null) { filter.Clear(); showExcluded.IsChecked = false; right.SelectedItem = inspection; }
            refreshing = false;
            right.IsEnabled = true;
            Choose(names.FirstOrDefault(n => n == (requestedTopic ?? current)) ?? names[0], selectedKey);
            requestedTopic = requestedKey = null;
            status.Text = journal.Temporary ? "当前为临时研究记录，不写入原始捕获。" :
                navigation.StudyDocument == null ? "手动专题 · 从事件或纹理右键加入，无需整帧图。" :
                "按队列和原生行分组 · 仅统计当前专题。候选需要核实，不等于像素贡献。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (version == generation) status.Text = ex.Message; }
    }

    private void OnUpdate()
    {
        if (!closed && !refreshing && View.IsVisible && journal != null && navigation.CurrentStudy(journal))
            Refresh();
    }

    private void Choose(string name, string? key = null)
    {
        if (journal == null) return;
        refreshing = true;
        try
        {
            if (current != name) filter.Clear();
            current = name;
            topics.SelectedItem = name;
            var topic = journal.Topic(name);
            notes.Text = topic.Notes;
            experiment.Text = topic.Experiment;
            help.Text = Array.IndexOf(EffectIndex.Names, name) is int i && i >= 0 ? EffectIndex.Experiments[i] :
                "记录固定条件、单项变化、结果和下一轮验证。";
            imageHash = topic.Image;
            experimentImage.Source = null;
            dirty = false;
            if (imageHash != null) experimentImage.Source = ChatAnnotation.Decode(journal.Image(imageHash));
        }
        catch (Exception ex) { status.Text = ex.Message; }
        finally { refreshing = false; }
        Refresh(key, initial: true);
    }

    private void Create()
    {
        Guard(() =>
        {
            if (journal == null || !Flush() || RequestName(View) is not { } name || !navigation.CurrentStudy(journal)) return;
            string created = journal.Create(name);
            Load(created);
        });
    }

    private bool Flush()
    {
        saveTimer.Stop();
        if (!dirty || journal == null || current == null) return true;
        refreshing = true;
        try
        {
            journal.SaveNotes(current, notes.Text, experiment.Text, imageHash);
            dirty = false;
            status.Text = journal.Temporary ? "已保留到当前回放。" : "研究记录已保存到本机。";
            return true;
        }
        catch (Exception ex) { status.Text = ex.Message; return false; }
        finally { refreshing = false; }
    }

    internal void AddCandidate(StudyJournal book, string name, string text)
    {
        if (journal == book && !Flush()) throw new IOException(status.Text);
        book.AddCandidate(name, text);
        if (journal == book && current == name) Choose(name, Selected?.Place.Key);
    }

    private void ImportImage()
    {
        Guard(() =>
        {
            if (journal == null || !navigation.CurrentStudy(journal)) return;
            var file = new Microsoft.Win32.OpenFileDialog { Title = "选择 UE 结果图", Filter = "图像|*.png;*.jpg;*.jpeg" };
            if (file.ShowDialog(Window.GetWindow(View)) != true || !navigation.CurrentStudy(journal)) return;
            if (new FileInfo(file.FileName).Length > 64 * 1024 * 1024) throw new IOException("请选择小于 64 MB 的图像。");
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(file.FileName);
            bitmap.EndInit();
            bitmap.Freeze();
            imageHash = journal.SaveImage(ChatAnnotation.Encode(bitmap));
            experimentImage.Source = bitmap;
            dirty = true;
            Flush();
        });
    }

    private void Refresh(string? key = null, bool initial = false)
    {
        if (refreshing || closed || journal == null || current == null || !navigation.CurrentStudy(journal)) return;
        var all = navigation.Studies.Rows(journal.Topic(current), journal.Data.Aliases.Values);
        visibleThumbnails.Clear();
        listing?.Cancel();
        listing?.Dispose();
        listing = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        string query = filter.Text.Trim();
        string number = query.StartsWith("GID", StringComparison.OrdinalIgnoreCase) ? query[3..].Trim() : query;
        bool exactEvent = uint.TryParse(number, out uint global);
        var shown = all.Where(r => (!r.Excluded || showExcluded.IsChecked == true) &&
            (exactEvent ? r.Place.Global == global : query == "" || r.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        int pending = all.Count(r => !r.Excluded && (!r.Pinned || r.Stale || navigation.Studies.NeedsReview(r.Place) ||
            r.Place.View != null && journal.Annotation(r.Place)?.HasSource != true));
        totals.Text = $"已固定 {all.Count(r => r.Pinned)}  ·  候选 {all.Count(r => !r.Pinned && !r.Excluded)}  ·  待核实 {pending}";
        if (!initial) key ??= Selected?.Place.Key;
        if (key == null && current == "AO")
            key = shown.FirstOrDefault(r => !r.Excluded && !r.Stale && navigation.Studies.Preview(r.Place)?.Binding.Format == "R8_UNORM")?.Place.Key;
        refreshing = true;
        try
        {
            rows.ItemsSource = shown;
            rows.SelectedItem = shown.FirstOrDefault(r => r.Place.Key == key) ?? shown.FirstOrDefault();
            if (Selected != null) rows.ScrollIntoView(Selected);
        }
        finally { refreshing = false; }
        Inspect();
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (OperationCanceledException) { }
        catch (Exception e) { status.Text = e.Message; }
    }

    private async void Inspect()
    {
        if (closed || !navigation.StudyActive) return;
        reading?.Cancel();
        reading?.Dispose();
        reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = reading.Token;
        details.Children.Clear();
        evidence.ScrollToTop();
        if (journal == null || current == null || Selected is not { } selection)
        {
            details.Children.Add(Text(filter.Text.Length > 0 ? "没有匹配步骤。" : "没有已收录的步骤或可靠候选。从事件、输出纹理或通道视图右键「加入专题」。"));
            return;
        }
        var place = selection.Place;
        var book = journal;
        string name = current;
        var index = navigation.Studies;
        void Act(Action a)
        {
            if (!token.IsCancellationRequested && navigation.CurrentStudy(book)) Guard(a);
        }
        var caption = Text();
        try
        {
            details.Children.Add(Text(place.Title, true));
            details.Children.Add(Text($"{place.Label} · 原生行 {place.Index}"));
            details.Children.Add(Text(selection.Reason));
            if (place.View is { } view)
            {
                details.Children.Add(Text($"选区 {view.Area?.ToString() ?? "全图"}" + (view.X.HasValue ? $" · 取样 ({view.X}, {view.Y})" : "")));
                if (book.Annotation(place) is { } note)
                    details.Children.Add(Text($"{note.Name} · {note.GradeLabel}\n{note.Evidence}\n{note.Anchor}"));
            }
            var buttons = Line(Button(selection.Pinned ? "取消固定" : "固定步骤",
                () => Act(() => book.SetPinned(name, place, !selection.Pinned))));
            if (!selection.Pinned)
                buttons.Children.Add(Button(selection.Excluded ? "重新加入" : "排除",
                    () => Act(() => book.Exclude(name, place, !selection.Excluded))));
            buttons.Children.Add(navigation.StudyButton(() => token.IsCancellationRequested ? null : place));
            details.Children.Add(buttons);
            if (selection.Stale)
            {
                details.Children.Add(Text("待定位 · 请通过事件树重新核实并固定，旧记录已保留。"));
                return;
            }
            var image = new Image { Stretch = Stretch.Uniform, Margin = new(3), Visibility = Visibility.Collapsed };
            image.Height = Math.Clamp(right.ActualWidth * .4, 140, 375);
            details.Children.Add(image);
            details.Children.Add(caption);
            var display = index.Preview(place);
            StudyPlace? selectedTexture = place.Texture == null && display == null ? null : index.Representative(place);
            var controls = Line(
                Button("原生事件", () => Act(() => navigation.StudyGo(place))),
                Button("通道分析", () => Act(() => navigation.AnalyzeStudy(selectedTexture ?? place))),
                Button("Shader", () => OpenShader(place, token)),
                Button("询问 AI", () => Act(() => navigation.AskStudy(selectedTexture ?? place, name, book))));
            details.Children.Add(controls);
            if (index.Step(place) is { } step)
            {
                details.Children.Add(Text(step.Calculation));
                if (step.Anchor != null) details.Children.Add(Text("Shader 定位 · " + step.Anchor));
            }
            var links = index.Links(place).ToArray();
            if (links.Length != 0)
            {
                details.Children.Add(Text("已核实的资源交接", true));
                foreach (var edge in links)
                {
                    var target = edge.Producer.Global == place.Global ? edge.Consumer : edge.Producer;
                    var other = StudyPlace.At(target, revision: place.Revision);
                    details.Children.Add(Button($"{edge.Producer.Global} {edge.Producer.Binding.Slot} → {edge.Consumer.Global} {edge.Consumer.Binding.Slot}",
                        () => Act(() =>
                        {
                            if (target.Binding.Kind == "Texture") navigation.AnalyzeStudy(other);
                            else navigation.StudyGo(other);
                        }), "查看交接另一端的绑定或原生事件"));
                }
            }
            else details.Children.Add(Text("暂无已核实的资源交接。帧内先后顺序与相同绑定仅提供线索。"));
            var bindings = new StackPanel();
            details.Children.Add(bindings);
            void ShowBindings(PassFact[] items)
            {
                bindings.Children.Clear();
                foreach (var group in items.Where(f => f.Binding.Kind == "Texture").GroupBy(f => f.Binding.Role))
                {
                    bindings.Children.Add(Text(group.Key == "Input" ? "输入" : "输出 / 读写", true));
                    foreach (var fact in group)
                    {
                        var label = $"{fact.Binding.Slot} · #{fact.Resource} · {fact.Binding.Format}";
                        var b = Button(label, () => Act(() => navigation.AnalyzeStudy(StudyPlace.At(fact, revision: place.Revision))));
                        b.HorizontalContentAlignment = HorizontalAlignment.Left;
                        b.Content = Text(label);
                        b.ContextMenu = new ContextMenu();
                        navigation.AppendStudyActions(b.ContextMenu, () => StudyPlace.At(fact, revision: place.Revision), true);
                        bindings.Children.Add(b);
                    }
                }
            }
            var known = index.Facts(place);
            if (place.Texture != null && !known.Any(f => EffectIndex.Same(f, place.Texture))) known = [place.Texture, .. known];
            ShowBindings(known);
            var more = new Button { Content = "读取当前事件的全部纹理绑定", Margin = new(3), Padding = new(7, 2, 7, 2) };
            more.Click += (_, _) => Fetch();
            more.IsEnabled = navigation.FlowReplayReady;
            details.Children.Add(more);
            async void Fetch()
            {
                try
                {
                    more.IsEnabled = false;
                    var items = await navigation.StudyBindings(place, token);
                    token.ThrowIfCancellationRequested();
                    ShowBindings(items);
                    more.Content = $"已读取 {items.Length} 个绑定";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!token.IsCancellationRequested) { more.IsEnabled = true; status.Text = ex.Message; } }
            }
            if (navigation.StudyDocument is { } source)
            {
                var issues = (source.Review ?? []).Where(r => r.Queue == place.Queue && r.Index == place.Index).ToArray();
                if (issues.Length > 0)
                {
                    details.Children.Add(Text($"待核实 · {issues.Length} 项", true));
                    foreach (var issue in issues.Take(4)) details.Children.Add(Text(issue.Message));
                }
            }
            if (selectedTexture == null && navigation.FlowReplayReady && known.Length == 0)
            {
                var items = await navigation.StudyBindings(place, token);
                token.ThrowIfCancellationRequested();
                ShowBindings(items);
                if (items.FirstOrDefault(f => f.Binding.Role == "Output") is { } primary)
                    selectedTexture = StudyPlace.At(primary);
            }
            if (selectedTexture == null) { caption.Text = "无代表图 · 可查看原生事件。"; return; }
            caption.Text = "正在读取预览…";
            ImageSource? preview;
            if (place.View is { } saved && navigation.FlowReplayReady)
            {
                var surface = await navigation.StudySurface(place, token);
                preview = await Task.Run(() => new ChannelSurface.Decoder(surface, saved.Recipe).Render(token, saved.Exposure), token);
            }
            else preview = await navigation.StudyPreview(selectedTexture, token);
            token.ThrowIfCancellationRequested();
            image.Source = preview;
            image.Visibility = preview == null ? Visibility.Collapsed : Visibility.Visible;
            bool decoded = place.View != null && navigation.FlowReplayReady;
            if (preview is BitmapSource bitmap && (decoded || place.View == null && selection.Pinned && display == null))
                RememberPreview(selection, bitmap);
            caption.Text = (preview == null ? "暂无预览" : decoded ? "解码预览" : "仅预览 · 原纹理") +
                $" · {selectedTexture.Texture?.Binding.Slot} · {selectedTexture.Texture?.Binding.Format}" +
                (decoded && place.View is { Exposure: not 0 } v ? $" · 显示 {v.Exposure:+0;-0;0} EV" : "") +
                (!decoded && display != null && EventNavigation.GrayStudyPreview(display) ? " · R 灰度" : "") +
                (!decoded && display?.Mapping != null ? $" · 显示 {display.Mapping}" : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            caption.Text = ex.Message;
            if (caption.Parent == null) details.Children.Add(caption);
        }
    }

    private async void OpenShader(StudyPlace place, CancellationToken token)
    {
        try { await navigation.OpenStudyShader(place, token, current); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
    }
}
