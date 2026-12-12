using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FrameWorkbench;

internal sealed partial class ShaderWorkbenchPanel
{
    private readonly Button studyBack = new() { Visibility = Visibility.Collapsed, Margin = new(2), Padding = new(7,2,7,2) };
    private (StudyPlace Place, string? Topic)? studyOrigin;

    private void ConnectStudyNavigation(Panel controls)
    {
        controls.Children.Add(studyBack);
        studyBack.Click += (_, _) => Run(() =>
        {
            if (studyOrigin is not { } origin || !nav.StudyActive) return;
            if (origin.Topic != null) nav.ShowStudy(origin.Topic, origin.Place.Key);
            else nav.AnalyzeStudy(origin.Place);
        });
        nav.StudyShaderReady += SetStudyNavigation;
        nav.StudyReset += ClearStudyNavigation;
    }

    private void ClearStudyNavigation()
    {
        studyOrigin = null;
        studyBack.Visibility = Visibility.Collapsed;
    }

    // A shader reached from a study can have a different event from the native
    // tree selection. Keep refresh and stage changes on the inspected event.
    private void OpenStage(string? stage)
    {
        if (studyOrigin is not { } origin) { OpenCurrent(stage); return; }
        if (opening) return;
        TaskAction(async () =>
        {
            opening = true;
            try { await nav.OpenStudyShader(origin.Place, lifetime.Token, origin.Topic, stage); }
            catch (OperationCanceledException) { }
            finally { opening = false; }
        });
    }

    private void SetStudyNavigation(StudyPlace place, string? topic, string[] available)
    {
        if (current is not { } shader || shader.Anchor.GlobalId != place.Global ||
            shader.Anchor.Queue != place.Queue || shader.Anchor.Index != place.Index) return;
        studyOrigin = (place, topic);
        studyBack.Content = topic != null ? "‹ 返回效果专题" : "‹ 返回通道分析";
        studyBack.ToolTip = topic == null ? place.Label : $"{topic} · {place.Label}";
        studyBack.Visibility = Visibility.Visible;
        refreshing = true;
        try
        {
            stages.ItemsSource = available;
            stages.SelectedItem = shader.Anchor.Stage;
        }
        finally { refreshing = false; }
        if (shader.Il.Length == 0)
        {
            tabs.SelectedIndex = shader.Files.Length > 0 ? 2 : 3;
            return;
        }
        tabs.SelectedIndex = 1;
        var binding = nav.Studies.Representative(place).Texture?.Binding;
        if (binding?.Position is not { } slot || BindingLine(il.Text, shader.Anchor.Stage, slot) is not { } line) return;
        anchor.Text += $" · {binding.Slot} 声明";
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (current != shader || studyOrigin?.Place != place || tabs.SelectedIndex != 1 ||
                !il.IsVisible || lifetime.IsCancellationRequested || line >= il.LineCount) return;
            int start = il.GetCharacterIndexFromLineIndex(line);
            if (start < 0) return;
            il.Select(start, il.GetLineLength(line));
            il.ScrollToLine(line);
        }, DispatcherPriority.Loaded);
    }

    // Highlight a unique declaration only. A declared slot alone does not
    // establish that a particular pixel read it, or which material it represents.
    internal static int? BindingLine(string listing, string stage, SlotPosition position)
    {
        string? pattern = position.Binding switch
        {
            // DXC also prints a second interpolation table without register or system value.
            "PIX_BINDING_RTV" when stage == "PS" => $@"^;\s+SV_Target\s+{position.Index}\s+[xyzw]+\s+\d+\s+TARGET\s+",
            "PIX_BINDING_SRV" or "PIX_BINDING_UAV" when position.Stage == "PIX_PIPELINE_STAGE_" + stage =>
                @"^;\s+.*\s+" + (position.Binding == "PIX_BINDING_SRV" ? "t" : "u") + position.Index +
                (position.Space == 0 ? @"(?:,\s*space0)?" : @",\s*space" + position.Space) + @"\s+1\s*$",
            _ => null
        };
        if (pattern == null) return null;
        var matcher = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        int? found = null;
        int number = 0;
        bool section = false;
        foreach (var row in listing.AsSpan().EnumerateLines())
        {
            if (!row.StartsWith(";")) section = false;
            if (row.TrimEnd().Equals(position.Binding == "PIX_BINDING_RTV" ? "; Output signature:" : "; Resource Bindings:",
                StringComparison.OrdinalIgnoreCase)) section = true;
            else if (section && matcher.IsMatch(row))
            {
                if (found != null) return null;
                found = number;
            }
            number++;
        }
        return found;
    }
}
