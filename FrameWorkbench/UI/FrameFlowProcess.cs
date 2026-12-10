using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FrameWorkbench;

internal sealed partial class FrameFlowPanel
{
    private static FrameworkElement? BuildFlowProcess(FrameFlowStage stage)
    {
        var edges = FrameFlowPresentation.ProcessEdges(stage);
        if (edges.Length == 0) return null;
        var content = new StackPanel { Margin = new(0, 5, 0, 8) };
        var incoming = edges.ToLookup(e => e.Consumer.Index);
        var nodes = edges.SelectMany(e => new[] { e.Producer, e.Consumer }).GroupBy(f => f.Index)
            .OrderBy(g => g.Key).ToArray();
        var levels = new Dictionary<int, int>();
        foreach (var node in nodes)
            levels[node.Key] = incoming[node.Key].Select(e => levels[e.Producer.Index] + 1).DefaultIfEmpty(0).Max();

        // Wrap long chains into bands. Each consumer still lists its exact upstream rows.
        const int columns = 3;
        foreach (var band in nodes.GroupBy(n => levels[n.Key] / columns))
        {
            var graph = new FlowProcessGrid(edges) { Margin = new(0, 3, 0, 3) };
            foreach (var column in band.GroupBy(n => levels[n.Key] % columns))
            {
                graph.ColumnDefinitions.Add(new ColumnDefinition());
                foreach (var (row, node) in column.Index())
                {
                    if (graph.RowDefinitions.Count <= row) graph.RowDefinitions.Add(new RowDefinition());
                    var body = new StackPanel();
                    var fact = node.First();
                    string title = stage.Steps?.FirstOrDefault(s => s.Action.Index == node.Key)?.Title ?? $"Global ID {fact.Global}";
                    body.Children.Add(Text(title, 13, bold: true));
                    foreach (var link in incoming[node.Key])
                    {
                        string resource = link.Producer.ResourceName ?? $"资源 #{link.Producer.Resource}";
                        body.Children.Add(Muted($"{link.Producer.Global} · {resource} → {link.Consumer.Binding.Slot}", 11));
                    }
                    var card = Card(body);
                    card.Padding = new(7);
                    card.Margin = new(3, 2, 22, 2);
                    Grid.SetColumn(card, graph.ColumnDefinitions.Count - 1);
                    Grid.SetRow(card, row);
                    graph.Children.Add(card);
                    graph.Nodes.Add(node.Key, card);
                }
            }
            content.Children.Add(graph);
        }
        return content;
    }

    private sealed class FlowProcessGrid(PassHandoff[] edges) : Grid
    {
        internal Dictionary<int, FrameworkElement> Nodes { get; } = [];

        protected override Size ArrangeOverride(Size arrangeSize)
        {
            var size = base.ArrangeOverride(arrangeSize);
            InvalidateVisual();
            return size;
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var pen = new Pen(FlowAccent, 1.35);
            foreach (var edge in edges.Select(e => (e.Producer.Index, Consumer: e.Consumer.Index)).Distinct())
            {
                if (!Nodes.TryGetValue(edge.Index, out var from) || !Nodes.TryGetValue(edge.Consumer, out var to)) continue;
                var a = from.TranslatePoint(new(from.ActualWidth, from.ActualHeight / 2), this);
                var b = to.TranslatePoint(new(0, to.ActualHeight / 2), this);
                var elbow = a.X + 8;
                dc.DrawLine(pen, a, new(elbow, a.Y));
                dc.DrawLine(pen, new(elbow, a.Y), new(elbow, b.Y));
                dc.DrawLine(pen, new(elbow, b.Y), b);
                dc.DrawLine(pen, new(b.X - 4, b.Y - 3), b);
                dc.DrawLine(pen, new(b.X - 4, b.Y + 3), b);
            }
        }
    }
}
