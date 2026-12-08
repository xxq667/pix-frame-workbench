using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed class TextureControls
{
    internal readonly record struct ViewKey(ulong Resource, int Format);
    private readonly record struct Channel(bool Enabled, double Min, double Max);
    private sealed record DisplayState(TextureSliceIndex Slice, object Camera, bool Fit, HistSetting Range, Channel[] Channels);

    private readonly Dictionary<ViewKey, DisplayState> states = new();
    private readonly ConditionalWeakTable<TextureViewer, object> configured = new();
    private readonly ToggleButton[] channels = new ToggleButton[4];
    private readonly ComboBox mip = new() { MinWidth = 42, Margin = new Thickness(2) };
    private readonly ComboBox slice = new() { MinWidth = 42, Margin = new Thickness(2) };
    private readonly ComboBox depth = new() { MinWidth = 40, Margin = new Thickness(2) };
    private readonly ComboBox sample = new() { MinWidth = 40, Margin = new Thickness(2) };
    private readonly TextBox low = new() { Width = 55, Margin = new Thickness(2) };
    private readonly TextBox high = new() { Width = 55, Margin = new Thickness(2) };
    private TextureViewer? viewer;
    private ViewKey? key;
    private uint eventId = uint.MaxValue;
    private string? pixelKey;
    private bool syncing;

    public TextureControls()
    {
        Bar = new WrapPanel { Margin = new Thickness(5, 2, 5, 1), Visibility = Visibility.Collapsed };
        Pixel = new TextBlock { Margin = new Thickness(8, 3, 8, 4), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(Bar, "纹理显示控件");
        AutomationProperties.SetName(Pixel, "像素原值");
        for (int index = 0; index < channels.Length; index++)
        {
            int channel = index;
            var button = new ToggleButton { Content = "RGBA"[index].ToString(), Margin = new Thickness(2), MinWidth = 24, ToolTip = "切换通道，右键隔离通道" };
            button.Click += (_, _) => ToggleChannel(channel, button.IsChecked == true);
            button.PreviewMouseRightButtonDown += (_, args) => { if (IsolateChannel(channel)) args.Handled = true; };
            channels[index] = button;
            Bar.Children.Add(button);
        }
        mip.SelectionChanged += (_, _) => { if (!syncing && viewer != null && mip.SelectedItem is int n) viewer.SelectedMip = n; };
        slice.SelectionChanged += (_, _) => { if (!syncing && viewer != null && slice.SelectedItem is int n) viewer.SelectedArray = n; };
        depth.SelectionChanged += (_, _) => { if (!syncing && viewer != null && depth.SelectedItem is int n) viewer.SelectedDepth = n; };
        sample.SelectionChanged += (_, _) => { if (!syncing && viewer != null && sample.SelectedItem is int n) viewer.SelectedSample = n; };
        AddLabeled("Mip", mip);
        AddLabeled("切片", slice);
        AddLabeled("Z", depth);
        AddLabeled("样本", sample);
        Bar.Children.Add(OutputWorkbench.MakeButton("适应窗口", "适应画布", () => viewer?.SetCurrentValue(TextureViewer.IsFitProperty, true)));
        Bar.Children.Add(OutputWorkbench.MakeButton("1:1", "按实际像素显示", () =>
        {
            if (viewer != null && TextureViewer.ZoomActualCommand.CanExecute(null, viewer))
                TextureViewer.ZoomActualCommand.Execute(null, viewer);
        }));
        AddLabeled("范围", low);
        Bar.Children.Add(high);
        AutomationProperties.SetName(low, "显示范围下限");
        AutomationProperties.SetName(high, "显示范围上限");
        Bar.Children.Add(OutputWorkbench.MakeButton("应用", "应用显示范围", ApplyRange));
        Bar.Children.Add(OutputWorkbench.MakeButton("自动范围", "使用 PIX 直方图适配显示范围", () =>
        {
            if (viewer?.ImageHistogram.HistogramParameters is { } histogram)
                histogram.CurrentHistSetting = HistSetting.Fit;
        }));
        low.KeyDown += ApplyOnEnter;
        high.KeyDown += ApplyOnEnter;
    }

    public WrapPanel Bar { get; }
    public TextBlock Pixel { get; }

    private void AddLabeled(string name, Control control)
    {
        var label = new Label { Content = name, Target = control, Padding = new Thickness(2), VerticalContentAlignment = VerticalAlignment.Center };
        var pair = new StackPanel { Orientation = Orientation.Horizontal };
        pair.Children.Add(label);
        pair.Children.Add(control);
        Bar.Children.Add(pair);
        if (control == depth || control == sample)
            pair.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding(nameof(UIElement.Visibility)) { Source = control });
    }

    public void SaveAndClear()
    {
        if (key is { } existing && viewer is { } active && active.ImageHistogram.HistogramParameters is { } histogram &&
            active.CaptureUIState() is List<object> native && native.Count >= 4)
        {
            var values = histogram.Channels.Select(channel => channel == null ? default : new Channel(channel.Enabled, channel.Min, channel.Max)).ToArray();
            states[existing] = new DisplayState(active.SelectedSliceIndex, native[3], active.IsFit, histogram.CurrentHistSetting, values);
        }
        SetHidden();
    }

    public void SetHidden()
    {
        viewer = null;
        key = null;
        eventId = uint.MaxValue;
        pixelKey = null;
        Bar.Visibility = Visibility.Collapsed;
        Pixel.Visibility = Visibility.Collapsed;
    }

    public bool Update(TextureViewer active, ViewKey resource, uint gpuId)
    {
        if (!active.GetTextureDescriptor(out var descriptor) || descriptor.IsEmpty || active.ImageHistogram.HistogramParameters == null ||
            active.SelectedImageDesc.width <= 0 || active.RenderTarget == null)
            return false;
        if (!configured.TryGetValue(active, out _))
        {
            configured.Add(active, new object());
            foreach (var panel in active.Panels)
                panel.IsOpen = false;
        }
        if (!ReferenceEquals(viewer, active) || resource != key || eventId != gpuId)
        {
            viewer = active;
            key = resource;
            eventId = gpuId;
            Restore(active, resource, descriptor);
        }
        Bar.Visibility = Visibility.Visible;
        syncing = true;
        try
        {
            Sync(mip, descriptor.VisibleMipCount, active.SelectedMip);
            Sync(slice, descriptor.VisibleArraySize, active.SelectedArray);
            var depthCount = descriptor.GetMipDepth(active.SelectedMip);
            Sync(depth, depthCount, active.SelectedDepth);
            depth.Visibility = depthCount > 1 ? Visibility.Visible : Visibility.Collapsed;
            Sync(sample, descriptor.SampleCount, active.SelectedSample);
            sample.Visibility = descriptor.SampleCount > 1 ? Visibility.Visible : Visibility.Collapsed;
            var histogram = active.ImageHistogram.HistogramParameters;
            for (int i = 0; i < channels.Length; i++)
            {
                channels[i].IsEnabled = histogram[i] != null;
                channels[i].IsChecked = histogram[i]?.Enabled == true;
            }
            var range = histogram.FirstLinkedChannel ?? histogram.Channels.FirstOrDefault(c => c?.Enabled == true);
            if (!low.IsKeyboardFocusWithin) low.Text = range?.Min.ToString("G5", CultureInfo.CurrentCulture) ?? string.Empty;
            if (!high.IsKeyboardFocusWithin) high.Text = range?.Max.ToString("G5", CultureInfo.CurrentCulture) ?? string.Empty;
        }
        finally { syncing = false; }
        UpdatePixel(active);
        return true;
    }

    private void Restore(TextureViewer active, ViewKey resource, TextureDescriptor descriptor)
    {
        var histogram = active.ImageHistogram.HistogramParameters;
        if (!states.TryGetValue(resource, out var state))
        {
            active.SelectedSliceIndex = default;
            if (active.SelectedMip != 0 || active.SelectedArray != 0 || active.SelectedDepth != 0 || active.SelectedSample != 0)
                active.SelectSlice(default, active.SelectedFormat.format);
            active.SetCurrentValue(TextureViewer.IsFitProperty, true);
            histogram = active.ImageHistogram.HistogramParameters;
            histogram.CurrentHistSetting = HistSetting.Default;
            for (int i = 0; i < 4; i++)
                if (histogram[i] is { } channel) SetEnabled(channel, i != 3 || histogram[0] == null);
            return;
        }

        var selected = state.Slice;
        selected.mipmapLevel = Clamp(selected.mipmapLevel, descriptor.VisibleMipCount);
        selected.arrayIndex = Clamp(selected.arrayIndex, descriptor.VisibleArraySize);
        selected.zSlice = Clamp(selected.zSlice, descriptor.GetMipDepth(selected.mipmapLevel));
        selected.sampleIndex = Clamp(selected.sampleIndex, descriptor.SampleCount);
        if (active.CaptureUIState() is List<object> native && native.Count >= 5)
        {
            native[0] = selected;
            native[3] = state.Camera;
            active.SetCurrentValue(TextureViewer.IsFitProperty, state.Fit);
            active.RestoreUIState(native);
        }
        histogram = active.ImageHistogram.HistogramParameters;
        histogram.CurrentHistSetting = state.Range;
        for (int i = 0; i < state.Channels.Length; i++)
        {
            var channel = state.Channels[i];
            if (histogram[i] == null) continue;
            SetEnabled(histogram[i], channel.Enabled);
            if (state.Range == HistSetting.Custom && channel.Min < channel.Max)
                histogram.SetChannelMinMax(i, channel.Min, channel.Max);
        }
    }

    private static int Clamp(int value, int count) => Math.Clamp(value, 0, Math.Max(0, count - 1));

    private static void Sync(ComboBox control, int count, int selected)
    {
        count = Math.Max(1, count);
        if (control.Items.Count != count)
            control.ItemsSource = Enumerable.Range(0, count).ToArray();
        control.IsEnabled = count > 1;
        control.SelectedIndex = Clamp(selected, count);
    }

    private void ToggleChannel(int channel, bool enabled)
    {
        if (viewer?.ImageHistogram.HistogramParameters?[channel] is { } value)
            SetEnabled(value, enabled);
    }

    private bool IsolateChannel(int channel)
    {
        if (viewer?.ImageHistogram.HistogramParameters is not { } histogram || histogram[channel] == null)
            return false;
        var restore = histogram[channel].Enabled && histogram.Channels.Count(value => value?.Enabled == true) == 1;
        for (int i = 0; i < channels.Length; i++)
            if (histogram[i] is { } value) SetEnabled(value, restore ? i != 3 : i == channel);
        return true;
    }

    private void ApplyOnEnter(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        ApplyRange();
        args.Handled = true;
    }

    private static void SetEnabled(TextureChannelInfo info, bool enabled) => info.SetCurrentValue(TextureChannelInfo.EnabledProperty, enabled);

    private void ApplyRange()
    {
        if (viewer?.ImageHistogram.HistogramParameters is not { } histogram ||
            !double.TryParse(low.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var min) ||
            !double.TryParse(high.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var max) ||
            !double.IsFinite(min) || !double.IsFinite(max) || min >= max ||
            min < -float.MaxValue || max > float.MaxValue)
        {
            low.ToolTip = high.ToolTip = "请输入有效的显示范围，下限必须小于上限";
            return;
        }
        low.ToolTip = high.ToolTip = null;
        for (int i = 0; i < channels.Length; i++)
            if (histogram[i]?.Enabled == true) histogram.SetChannelMinMax(i, min, max);
    }

    private void UpdatePixel(TextureViewer active)
    {
        var selected = active.SelectedPixelAdjusted;
        if (!selected.IsValid)
        {
            Pixel.Visibility = Visibility.Collapsed;
            pixelKey = null;
            return;
        }
        int x = (int)selected.Location.X;
        int y = (int)selected.Location.Y;
        var next = $"{x}:{y}:{active.SelectedSliceIndex}:{active.SelectedFormat.format}";
        if (next != pixelKey)
        {
            pixelKey = next;
            Pixel.Text = active.ReadRawTexelString(x, y, out var value, showHexValue: false).Succeeded
                ? $"({x}, {y}) · {value}" : $"({x}, {y}) · 原值不可用";
        }
        Pixel.Visibility = Visibility.Visible;
    }
}
