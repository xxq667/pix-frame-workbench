using System.Windows;
using System.Windows.Controls;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class OutputWorkbench
{
    private readonly Border studyOverlay = new() { Visibility = Visibility.Collapsed };
    private ChannelInspector? inspector;

    internal ChatTarget StudyTarget(string identity, StudyPlace place, string pixel = "")
    {
        var info = Navigation.ChatEvent(place.Global);
        var point = place.Point;
        ChatBinding? binding = place.Texture is not { } f ? null : new(f.Resource, f.Binding.Slot, f.ResourceName, f.Binding.Format);
        var mode = place.View is { } v ? $"{v.Recipe.Label} · 显示 {v.Exposure:+0;-0;0} EV · 选区 {v.Area?.ToString() ?? "全图"}" : "";
        return new(identity, place.Global, eventId == uint.MaxValue ? null : eventId, place.Queue, info.action, binding,
            point?.Mip ?? 0, point?.Slice ?? 0, point?.Depth ?? 0, point?.Sample ?? 0, ChatMods.ActiveMod?.ApplicationNumber ?? 0,
            info.stage, mode, pixel, binding, ChatMods.ActiveMod?.Id);
    }

    private void ConnectStudy()
    {
        Panel.SetZIndex(studyOverlay, 24);
        Navigation.AnalyzeRequested += OpenStudy;
        Navigation.StudyReset += () => HideStudy(true);
        Navigation.StudyDiagramChanged += () => inspector?.RefreshLinks();
        Navigation.StudyOutputRequested += () =>
        {
            HideStudy();
            ActivatePane("输出（Output）");
        };
        Navigation.StudyQuestionRequested += (place, text) =>
        {
            ShowChat();
            ((ChatPanel)ChatPane).DraftStudy(place, text);
        };
        Browser.ExtendTextureMenu = (menu, get) =>
            Navigation.AppendStudyActions(menu, () => get() is { } item && eventId == resourcesEvent &&
                available.Contains(item) ? Navigation.StudyTexture(eventId, item) : null, true);
        textureControls.Bar.Children.Insert(4, MakeButton("通道分析", "读取当前纹理的原生数据，查看分量、法线与位域", () =>
        {
            try
            {
                if (waitingForOutput || current == null || ActiveViewer.CurrentViewer is not TextureViewerCtrl ctrl ||
                    ctrl.TextureViewer is not { } tv || !WorkbenchHooks.IsCurrentTexture(tv, CanvasEvent, current))
                    throw new InvalidOperationException("请等待当前纹理显示完成。");
                if (activeTab != null && activeTab.Modification != (view.Document.ModManager.ActiveMod?.ApplicationNumber ?? 0))
                    throw new InvalidOperationException("回放已变化，请重新选择原生纹理。");
                var selected = tv.SelectedPixelAdjusted;
                var point = new PixTexturePoint(tv.SelectedMip, tv.SelectedArray, tv.SelectedDepth, tv.SelectedSample,
                    selected.IsValid ? (int)selected.Location.X : 0, selected.IsValid ? (int)selected.Location.Y : 0);
                var place = Navigation.StudyTexture(CanvasEvent, current, point);
                OpenStudy(place, selected.IsValid);
            }
            catch (Exception ex) { StudyControls.Error(ex); }
        }));
    }

    private void OpenChannelCard(PipelineItem item)
    {
        try { if (available.Contains(item) && resourcesEvent == eventId) OpenStudy(Navigation.StudyTexture(eventId, item)); }
        catch (Exception ex) { StudyControls.Error(ex); }
    }

    private void FollowStudyEvent(uint id)
    {
        if (id == uint.MaxValue) { HideStudy(); return; }
        try { inspector?.Follow(Navigation.StudyEvent(id)); }
        catch (ArgumentException) { HideStudy(); }
    }

    private void OpenStudy(StudyPlace target) => OpenStudy(target, false);
    private void OpenStudy(StudyPlace target, bool pinPoint)
    {
        if (closed || !Navigation.StudyActive) return;
        try
        {
            if (inspector == null)
            {
                inspector = new ChannelInspector(Navigation, () => HideStudy(), () => CanvasEvent);
                studyOverlay.Child = inspector.View;
            }
            // Reclaim the side panel for the requested tool when another tab
            // (for example Chat) is selected. Keep its contents and draft intact.
            if (!Browser.View.IsVisible) ActivatePane("纹理浏览");
            ActivatePane("输出（Output）");
            Browser.ShowChannels(true);
            studyOverlay.Visibility = Visibility.Visible;
            status.Visibility = Visibility.Collapsed;
            textureControls.SaveAndClear();
            inspector.Attach(Browser.ChannelHost);
            inspector.Open(target, pinPoint: pinPoint);
            QueueStatusRefresh();
        }
        catch (Exception ex) { HideStudy(); StudyControls.Error(ex); }
    }

    private void HideStudy(bool clear = false)
    {
        if (closed || inspector == null || (!clear && !inspector.Opened)) return;
        inspector.Hide(clear);
        Browser.ShowChannels(false);
        studyOverlay.Visibility = Visibility.Collapsed;
        status.Visibility = Visibility.Visible;
        QueueStatusRefresh();
    }
}
