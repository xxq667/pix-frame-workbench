using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class ChatPanel
{
    private const double ReadingWidth = 720;

    private static readonly DependencyProperty PanelBrushProperty = DependencyProperty.Register(
        "PanelBrush", typeof(Brush), typeof(ChatPanel), new PropertyMetadata(null, ThemeChanged));
    private static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        "TextBrush", typeof(Brush), typeof(ChatPanel), new PropertyMetadata(null, ThemeChanged));

    private static void ThemeChanged(DependencyObject sender, DependencyPropertyChangedEventArgs change) =>
        ((ChatPanel)sender).UpdatePalette(SystemParameters.HighContrast);

    private void InitializeAppearance()
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/FrameWorkbench.UI;component/ChatStyles.xaml", UriKind.Relative),
        });
        Resources[typeof(ScrollBar)] = Resources["ChatScrollbar"];
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        SetResourceReference(BackgroundProperty, "ChatBackground");
        SetResourceReference(TextElement.ForegroundProperty, "ChatText");
        SetBinding(PanelBrushProperty, EventRuler.ThemeBrush(PIXTheme.PanelBackgroundBrushProperty, SystemColors.WindowBrush));
        SetBinding(TextBrushProperty, EventRuler.ThemeBrush(PIXTheme.ControlForegroundBrushProperty, SystemColors.WindowTextBrush));
        UpdatePalette(SystemParameters.HighContrast);
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
            UpdatePalette(SystemParameters.HighContrast);
        };
        Unloaded += (_, _) => SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
    }

    private void SystemAppearanceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(() => UpdatePalette(SystemParameters.HighContrast));
    }

    private void UpdatePalette(bool highContrast)
    {
        void Brush(string name, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Resources[name] = brush;
        }

        var background = highContrast ? SystemColors.WindowColor :
            (GetValue(PanelBrushProperty) as SolidColorBrush)?.Color ?? SystemColors.WindowColor;
        var text = highContrast ? SystemColors.WindowTextColor :
            (GetValue(TextBrushProperty) as SolidColorBrush)?.Color ?? SystemColors.WindowTextColor;
        bool dark = .2126 * background.R + .7152 * background.G + .0722 * background.B < 128;
        var accent = highContrast ? SystemColors.HighlightColor : dark ? Color.FromRgb(145, 189, 255) : Color.FromRgb(35, 82, 157);
        Brush("ChatBackground", background);
        Brush("ChatText", text);
        Brush("ChatMuted", highContrast ? text : Mix(background, text, .72));
        Brush("ChatDisabled", highContrast ? SystemColors.GrayTextColor : Mix(background, text, .58));
        Brush("ChatSurface", highContrast ? background : Mix(background, text, .04));
        Brush("ChatBubble", highContrast ? background : Mix(background, text, .09));
        Brush("ChatBorder", highContrast ? text : Mix(background, text, .24));
        Brush("ChatHover", highContrast ? background : Mix(background, text, .13));
        Brush("ChatPressed", highContrast ? background : Mix(background, text, .21));
        Brush("ChatAccent", accent);
        Brush("ChatAccentText", highContrast ? SystemColors.HighlightTextColor : dark ? Color.FromRgb(19, 37, 65) : Colors.White);
        Brush("ChatLink", highContrast ? SystemColors.HotTrackColor : accent);
        Brush("ChatError", highContrast ? text : dark ? Color.FromRgb(255, 167, 160) : Color.FromRgb(157, 47, 39));
    }

    private static Color Mix(Color background, Color foreground, double amount) => Color.FromRgb(
        (byte)(background.R + (foreground.R - background.R) * amount),
        (byte)(background.G + (foreground.G - background.G) * amount),
        (byte)(background.B + (foreground.B - background.B) * amount));

    private Button ChatButton(string label, string tip, Action click, string style = "ChatButton")
    {
        var button = new Button { Style = (Style)Resources[style], ToolTip = tip, Content = label };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetHelpText(button, tip);
        ToolTipService.SetShowOnDisabled(button, true);
        button.Click += (_, _) => click();
        return button;
    }

    private Button Chip(string label, string tip, Action click)
    {
        var chip = ChatButton(label, tip, click, "ChatChip");
        chip.Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
        chip.MaxWidth = 208;
        chip.ToolTip = label + "\n" + tip;
        return chip;
    }

    private static TextBlock Caption(string text)
    {
        var line = new TextBlock { Text = text, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        line.SetResourceReference(TextBlock.ForegroundProperty, "ChatMuted");
        return line;
    }

    private static Border Surface(UIElement child, string background = "ChatSurface", double radius = 8)
    {
        var border = new Border { Child = child, CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1) };
        border.SetResourceReference(Border.BackgroundProperty, background);
        border.SetResourceReference(Border.BorderBrushProperty, "ChatBorder");
        return border;
    }

    private static void OpenMenu(Button anchor, params object[] items)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var item in items)
            menu.Items.Add(item);
        menu.IsOpen = menu.HasItems;
    }

    private static MenuItem MenuAction(string title, Action click)
    {
        var item = new MenuItem { Header = title };
        item.Click += (_, _) => click();
        return item;
    }
}
