using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.PIX;

namespace FrameWorkbench;

internal static class StudyControls
{
    internal static Button Button(string title, Action click, string? hint = null)
    {
        var b = OutputWorkbench.MakeButton(title, hint ?? title, click);
        AutomationProperties.SetName(b, title);
        return b;
    }
    internal static TextBlock Text(string value = "", bool bold = false) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, Margin = new(4, 3, 4, 3),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center
    };
    internal static TextBox Entry(string name, bool multiline = false)
    {
        var box = new TextBox { Margin = new(3), Padding = new(4), ToolTip = name, AcceptsReturn = multiline,
            MinHeight = multiline ? 60 : 25, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
            MaxHeight = multiline ? 176 : 30, MaxLength = multiline ? 16000 : 180 };
        AutomationProperties.SetName(box, name);
        return box;
    }
    internal static WrapPanel Line(params UIElement[] controls)
    {
        var row = new WrapPanel { Margin = new(1, 2, 1, 2) };
        foreach (var item in controls) row.Children.Add(item);
        return row;
    }
    internal static void Top(DockPanel panel, UIElement element)
    {
        DockPanel.SetDock(element, Dock.Top);
        panel.Children.Add(element);
    }
    internal static ScrollViewer Scroll(UIElement element) => new()
    {
        Content = element, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    internal static void Error(Exception ex)
    {
        if (ex is not OperationCanceledException) MessageBox.Show(ex.Message, "PIX 渲染分析", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    internal static string? RequestName(FrameworkElement anchor)
    {
        var body = new StackPanel { Margin = new(14) };
        var box = Entry("专题名称");
        box.MaxLength = 48;
        body.Children.Add(Text("专题名称", true));
        body.Children.Add(box);
        var dialog = new Window { Owner = Window.GetWindow(anchor), Title = "新建效果专题", Content = body,
            Width = 335, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize };
        var ok = Button("新建", () => dialog.DialogResult = true);
        ok.IsDefault = true;
        var cancel = Button("取消", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        body.Children.Add(Line(ok, cancel));
        dialog.Loaded += (_, _) => box.Focus();
        return dialog.ShowDialog() == true ? box.Text.Trim() : null;
    }
}

internal sealed partial class EventNavigation
{
    private void AttachStudyMenu()
    {
        var menu = events.ContextMenu = new ContextMenu();
        events.ContextMenuOpening += (_, e) =>
        {
            menu.Items.Clear();
            var item = e.OriginalSource is DependencyObject source ? ItemsControl.ContainerFromElement(events, source) as ListViewItem : null;
            if (current == null || (item?.Content ?? events.SelectedItem) is not Row row || row.Node.IsGroup ||
                row.Node.Index is not { } index || row.Node.First is not { } id)
            { e.Handled = true; return; }
            var place = new StudyPlace(current.Data.EngineContext.Id, index, id, row.Label);
            AppendStudyActions(menu, () => place, true);
        };
    }

    internal void AppendStudyActions(ContextMenu menu, Func<StudyPlace?> get, bool analyze)
    {
        if (analyze)
        {
            var inspect = new MenuItem { Header = "通道分析" };
            inspect.Click += (_, _) =>
            {
                try { if (get() is { } place) AnalyzeStudy(place); }
                catch (Exception e) { StudyControls.Error(e); }
            };
            menu.Items.Add(inspect);
        }
        var add = new MenuItem { Header = "加入专题" };
        add.Items.Add(new MenuItem { Header = "正在读取…", IsEnabled = false });
        add.SubmenuOpened += (_, e) =>
        {
            if (e.OriginalSource == add) PopulateTopics(add, get);
        };
        menu.Items.Add(add);
    }

    internal Button StudyButton(Func<StudyPlace?> get)
    {
        Button? button = null;
        button = StudyControls.Button("加入专题 ▾", () =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            menu.Items.Add(new MenuItem { Header = "正在读取…", IsEnabled = false });
            menu.IsOpen = true;
            PopulateTopics(menu, get);
        }, "将当前观察点和解码设置固定到专题");
        return button;
    }

    private async void PopulateTopics(ItemsControl menu, Func<StudyPlace?> get)
    {
        try
        {
            var bank = StudyBank;
            var place = get() ?? throw new InvalidOperationException("请选择可定位的观察点。");
            var journal = await StudyAsync(flowLifetime.Token);
            if (!CurrentStudy(journal) || bank != StudyBank) return;
            menu.Items.Clear();
            foreach (var topic in journal.Data.Topics)
            {
                var entry = new MenuItem { Header = topic.Name, IsChecked = topic.Pins.Any(p => p.Key == place.Key) };
                entry.Click += (_, _) => Add(topic.Name);
                menu.Items.Add(entry);
            }
            menu.Items.Add(new Separator());
            var create = new MenuItem { Header = "新建专题…" };
            create.Click += (_, _) => Add(null);
            menu.Items.Add(create);

            void Add(string? name)
            {
                try
                {
                    if (!CurrentStudy(journal) || bank != StudyBank) return;
                    CheckStudyPlace(place);
                    if (name == null)
                    {
                        string? requested = StudyControls.RequestName(EventView);
                        if (requested == null || !CurrentStudy(journal)) return;
                        name = journal.Create(requested);
                    }
                    journal.SetPinned(name, place, true);
                    ShowStudy(name, place.Key);
                }
                catch (Exception ex) { StudyControls.Error(ex); }
            }
        }
        catch (Exception ex)
        {
            menu.Items.Clear();
            menu.Items.Add(new MenuItem { Header = ex.Message, IsEnabled = false });
        }
    }
}
