using System.Windows;
using System.Windows.Controls;

namespace FrameWorkbench;

internal sealed partial class OutputWorkbench
{
    internal ShaderWorkbenchPanel ShaderWorkspacePanel { get; }
    private Window? shaderWorkspaceWindow;
    internal bool ShaderWorkspaceFloating => shaderWorkspaceWindow != null;

    private void ShowShaderWorkspace()
    {
        if (shaderWorkspaceWindow != null) { shaderWorkspaceWindow.Activate(); return; }
        if (ActivatePane("着色器工作区")) return;
        if (ShaderWorkspacePanel.Parent is Border holder) holder.Child = null;
        var window = new Window { Title = "着色器工作区", Owner = Window.GetWindow(view),
            Content = ShaderWorkspacePanel, Width = 1080, Height = 710 };
        shaderWorkspaceWindow = window;
        window.Closed += (_, _) => { window.Content = null; shaderWorkspaceWindow = null; };
        window.Show();
    }

    internal async Task OpenShaderWorkspaceReference(ChatTarget target, ulong resource, string stage, CancellationToken token)
    {
        await OpenChatTarget(target, false, token);
        uint id = target.Event ?? throw new InvalidOperationException("没有可定位的 Shader 事件。");
        var selected = Navigation.SelectedShaderWorkspaceEvent();
        var workspace = await Navigation.OpenShaderWorkspace(id, stage, selected?.Id == id ? selected?.Queue : null,
            selected?.Id == id ? selected?.Index : null, token);
        if (workspace.Anchor.ResourceId != resource.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new InvalidOperationException("Shader 引用的绑定已变化。");
        Navigation.SelectShaderWorkspace(workspace);
    }
}
