using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using static FrameWorkbench.StudyControls;

namespace FrameWorkbench;

internal sealed partial class ChannelInspector
{
    private readonly Dictionary<string, (string Name, string Proof, int Grade, string Anchor)> drafts = [];
    private readonly TextBlock aliasStatus = Text();
    private ChannelRecipe? readyRecipe;
    private bool comparing;

    private void ChooseChannels(string code)
    {
        if (surface == null) return;
        var current = canvas.State.Recipe;
        var desired = current with { Swizzle = code, Highlight = null };
        try { _ = new ChannelSurface.Decoder(surface, desired); }
        catch (ArgumentException) { desired = new(code); }
        Apply(canvas.State with { Recipe = desired });
    }

    private void ChangeMode()
    {
        if (surface == null || mode.SelectedIndex < 0) return;
        var method = (ChannelMode)mode.SelectedIndex;
        string swizzle = order.Text.ToUpperInvariant();
        int n = method switch
        {
            ChannelMode.Normal => 3,
            ChannelMode.Oct or ChannelMode.ReconstructZ => 2,
            ChannelMode.Square or ChannelMode.Invert or ChannelMode.Field => 1,
            _ => swizzle.Length
        };
        if (n != swizzle.Length) swizzle = swizzle.Length >= n ? swizzle[..n] : "RGB"[..n];
        var next = canvas.State.Recipe with { Mode = method, Swizzle = swizzle, Highlight = null };
        if (method == ChannelMode.Field && swizzle.Length == 1 && "RGBA".IndexOf(swizzle[0]) is >= 0 and < 4 and var idx && idx < surface.Components)
            next = next with { Bits = surface.BitWidth(idx), Offset = 0 };
        Apply(canvas.State with { Recipe = next });
    }

    private void ApplyText()
    {
        if (surface == null || mode.SelectedIndex < 0) return;
        var method = (ChannelMode)mode.SelectedIndex;
        int start = 0, length = 1;
        if (method == ChannelMode.Field && (!int.TryParse(bitStart.Text, out start) || !int.TryParse(bitLength.Text, out length)))
        { Touch("请输入整数起始位和位数。"); return; }
        Apply(canvas.State with { Recipe = new(order.Text.Trim().ToUpperInvariant(), method, (ChannelDomain)Math.Max(0, range.SelectedIndex),
            flip.IsChecked == true, start, length) });
    }

    private void ApplyMask()
    {
        if (!int.TryParse(mask.Text, out int n)) { Touch("请输入整数码值。"); return; }
        Highlight(n);
    }

    private void ChangeExposure(int steps)
    {
        if (decoder == null || decoder.Recipe.Highlight.HasValue) return;
        var state = canvas.State;
        int value = steps == 0 ? 0 : Math.Clamp(state.Exposure + steps, -12, 12);
        if (value != state.Exposure) Apply(state with { Exposure = value }, keepStats: true);
    }

    private void Highlight(int? n)
    {
        if (decoder == null) return;
        Apply(canvas.State with { Recipe = decoder.Recipe with { Highlight = n } }, keepStats: true);
    }

    private void PinPoint()
    {
        if (surface != null && int.TryParse(sampleX.Text, out int x) && int.TryParse(sampleY.Text, out int y) &&
            x >= 0 && x < surface.Width && y >= 0 && y < surface.Height) canvas.Pin(x, y);
        else Touch("请输入纹理范围内的整数坐标，左上角为 (0, 0)。");
    }

    private void Apply(ChannelView state, bool keepStats = false)
    {
        if (surface == null || load == null || place == null) return;
        ChannelSurface.Decoder next;
        try
        {
            next = new(surface, state.Recipe);
            ValidateView(surface, state);
        }
        catch (ArgumentException e)
        {
            if (decoder != null) SyncControls(decoder);
            Touch(e.Message);
            return;
        }
        state = state with { Recipe = next.Recipe };
        keepStats = keepStats && measured != null && measuredArea == (state.Area ?? surface.All) &&
            measuredWith != null && (measuredWith.Recipe with { Highlight = null }) == (next.Recipe with { Highlight = null });
        if (!keepStats)
        {
            Stop(ref measure);
            measured = null; measuredWith = null; measuredArea = null;
            stats.Text = "";
            counts.ItemsSource = null;
        }
        else measuredWith = next;
        readyRecipe = null;
        var token = Restart(ref render, load.Token);
        decoder = next;
        exposure.Text = $"显示 {state.Exposure:+0;-0;0} EV";
        brightness.Visibility = next.Recipe.Highlight.HasValue ? Visibility.Collapsed : Visibility.Visible;
        SetTitle(place with { View = state });
        decodeControls.Visibility = Visibility.Visible;
        peeking = false;
        SyncControls(next);
        preview = null;
        canvas.Set(null, state);
        UpdateComparison();
        var active = place with { View = state };
        if (active.AliasKey != editingKey)
        {
            SaveDraft();
            ShowAnnotation(active);
        }
        Touch("正在解码…");
        Render(surface, next, state, token, keepStats);
    }

    private void SyncControls(ChannelSurface.Decoder next)
    {
        if (surface == null) return;
        var recipe = next.Recipe;
        syncing = true;
        try
        {
            foreach (var button in channels)
            {
                string code = (string)button.Content;
                button.IsEnabled = code.All(c => "RGBA".IndexOf(c) < surface.Components);
                button.IsChecked = code == recipe.Swizzle;
            }
            mode.SelectedIndex = (int)recipe.Mode;
            order.Text = recipe.Swizzle;
            bitStart.Text = recipe.Offset.ToString();
            bitLength.Text = recipe.Bits.ToString();
            range.SelectedIndex = (int)recipe.Domain;
            flip.IsChecked = recipe.FlipY;
            packed.Visibility = recipe.Mode == ChannelMode.Field ? Visibility.Visible : Visibility.Collapsed;
            normals.Visibility = recipe.IsNormal ? Visibility.Visible : Visibility.Collapsed;
            masking.Visibility = counts.Visibility = next.Levels > 0 ? Visibility.Visible : Visibility.Collapsed;
            mask.Text = recipe.Highlight?.ToString() ?? "";
            counts.SelectedItem = counts.Items.Cast<CountRow>().FirstOrDefault(c => c.Value == recipe.Highlight);
            formula.Text = recipe.Formula + (recipe.Mode == ChannelMode.Native ? " · " + surface.ViewExplanation : "") +
                (recipe.IsNormal ? "\n" + next.Assumption : "") +
                (recipe.Highlight is { } high ? $"\n白色 = {high} · 统计保留原值" : "");
        }
        finally { syncing = false; }
    }

    private async void Render(ChannelSurface data, ChannelSurface.Decoder next, ChannelView state, CancellationToken token, bool keepStats)
    {
        try
        {
            var image = await Task.Run(() => next.Render(token, state.Exposure), token);
            token.ThrowIfCancellationRequested();
            if (surface != data || decoder != next) return;
            preview = image;
            readyRecipe = state.Recipe;
            canvas.Set(image, canvas.State, comparing ? reference?.Image : null);
            Touch("单击锁定 · 方向键微调 · Shift 拖动框选 · 滚轮缩放 · 空格看原图");
            if (!keepStats || string.IsNullOrWhiteSpace(stats.Text)) Measure();
            else ShowDelta();
            if (peeking) Peek(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!token.IsCancellationRequested) Touch(e.Message); }
    }

    private async void Peek(bool down)
    {
        if (!down && !peeking) return;
        peeking = down;
        if (preview == null || surface == null || render == null) return;
        if (!down)
        {
            canvas.Display(preview);
            Touch("已恢复当前解码。");
            return;
        }
        var token = render.Token;
        try
        {
            if (original == null)
            {
                var decoder = new ChannelSurface.Decoder(surface, new(surface.OriginalChannels,
                    surface.Format.EndsWith("_SRGB", StringComparison.Ordinal) ? ChannelMode.Unorm : ChannelMode.Native));
                var full = await Task.Run(() => decoder.Render(token), token);
                token.ThrowIfCancellationRequested();
                original = full;
            }
            if (!peeking) return;
            canvas.Display(original);
            Touch("原图 · 暂时旁路通道解码，松开恢复。读数仍对应选中的分量。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Touch(ex.Message); }
    }

    private void Hover(int x, int y)
    {
        if (decoder == null || x < 0 || y < 0)
        {
            pixel.Text = "";
            if (!sampleX.IsKeyboardFocusWithin) sampleX.Clear();
            if (!sampleY.IsKeyboardFocusWithin) sampleY.Clear();
            return;
        }
        string current = decoder.Inspect(x, y);
        if (comparing && reference is { } a)
        {
            current = "B · " + current;
            if (surface?.Width == a.Surface.Width && surface.Height == a.Surface.Height)
                current = "A · " + a.Decoder.Inspect(x, y) + "\n" + current;
        }
        pixel.Text = (canvas.State.X.HasValue ? "已锁定 · " : "") + current;
        if (!sampleX.IsKeyboardFocusWithin) sampleX.Text = x.ToString();
        if (!sampleY.IsKeyboardFocusWithin) sampleY.Text = y.ToString();
    }

    private ChannelStatistics? measured;
    private SampleArea? measuredArea;
    private ChannelSurface.Decoder? measuredWith;
    private async void Measure()
    {
        if (decoder == null || surface == null || load == null) return;
        var selected = decoder;
        var area = canvas.State.Area ?? surface.All;
        if (measuredWith == selected && measuredArea == area && (measured != null || measure != null)) return;
        var token = Restart(ref measure, load.Token);
        stats.Text = $"{area} · 正在统计…";
        if (comparable.IsChecked == true) difference.Text = "正在统计当前选区…";
        measured = null;
        measuredWith = selected;
        measuredArea = area;
        counts.ItemsSource = null;
        try
        {
            var result = await Task.Run(() => selected.Measure(area, token), token);
            token.ThrowIfCancellationRequested();
            measured = result;
            string channel = selected.Recipe.IsNormal ? "X" : selected.Recipe.Swizzle[0].ToString();
            stats.Text = $"{area} · {channel} 分量\n有效 {result.Valid:N0} / {result.Total:N0}\n" +
                $"最小 {result.Min:G5}　中位 {result.Median:G5}　最大 {result.Max:G5}";
            if (result.Valid == 0) stats.Text = $"{area} · 没有有限值，紫色表示无效像素。";
            if (result.Counts != null)
            {
                var list = result.Counts.Select((n, i) => new CountRow(i, n, result.Total)).Where(c => c.Count > 0).ToArray();
                stats.Text += $"\n{list.Length:N0} 种码值 · 点击高亮" + (list.Length > 256 ? "（显示最常见的 256 种）" : "");
                syncing = true;
                counts.ItemsSource = list.OrderByDescending(c => c.Count).Take(256).ToArray();
                counts.SelectedItem = counts.Items.Cast<CountRow>().FirstOrDefault(c => c.Value == decoder?.Recipe.Highlight);
                syncing = false;
            }
            ShowDelta();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            measuredWith = null;
            stats.Text = ex.Message;
        }
    }

    private UIElement CompareControls()
    {
        var group = new StackPanel();
        group.Children.Add(Line(Button("固定为 A", () =>
        {
            if (surface == null || preview == null || Current is not { } active || readyRecipe == null) return;
            reference = new(active, surface, preview);
            comparing = true;
            UpdateComparison();
        }), Button("切换并排", () =>
        {
            if (reference == null) { Touch("先固定一个观察点作为 A。"); return; }
            comparing = !comparing;
            UpdateComparison();
        }), Button("清除 A", () => { reference = null; comparing = false; UpdateComparison(); })));
        group.Children.Add(comparable);
        group.Children.Add(difference);
        comparable.Click += (_, _) => ShowDelta();
        return group;
    }

    internal static bool CanCompare(ChannelSurface a, ChannelRecipe x, ChannelSurface b, ChannelRecipe y) =>
        a.Format == b.Format && a.Width == b.Width && a.Height == b.Height && x == y && x.Highlight == null;
    private void UpdateComparison()
    {
        comparable.IsChecked = false;
        difference.Text = "";
        bool valid = reference != null && comparing && surface != null && decoder != null;
        comparable.IsEnabled = valid && CanCompare(reference!.Surface, reference.Place.View!.Recipe, surface!, decoder!.Recipe);
        compareCaption.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        if (valid)
        {
            compareCaption.Text = $"A　{reference!.Place.Label} · 显示 {reference.Place.View!.Exposure:+0;-0;0} EV" +
                $"　│　B　{Current?.Label} · 显示 {canvas.State.Exposure:+0;-0;0} EV";
            difference.Text = comparable.IsEnabled ? "请先核实含义和取样坐标。" : "只看并排图 · 视图、格式、遮罩或解码条件不同。";
        }
        if (preview != null) canvas.Set(preview, canvas.State, valid ? reference?.Image : null);
    }

    private async void ShowDelta()
    {
        if (comparable.IsChecked != true || !comparable.IsEnabled || reference == null || measured == null ||
            measuredArea is not { } area || measure == null || decoder == null)
        {
            if (comparable.IsEnabled) difference.Text = "请先核实含义和取样坐标。";
            return;
        }
        var token = measure.Token;
        var sample = reference;
        var test = measured;
        var recipe = decoder.Recipe;
        difference.Text = "计算同区域首分量…";
        try
        {
            var other = await Task.Run(() => new ChannelSurface.Decoder(sample.Surface, recipe).Measure(area, token), token);
            token.ThrowIfCancellationRequested();
            if (comparable.IsChecked == true && sample == reference && measured == test && decoder?.Recipe == recipe)
                difference.Text = test.Valid > 0 && other.Valid > 0
                    ? $"首分量中位数 · A {other.Median:G5}　B {test.Median:G5}\nB − A = {test.Median - other.Median:G5}"
                    : "选区没有可比较的有限值。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) difference.Text = ex.Message; }
    }
}
