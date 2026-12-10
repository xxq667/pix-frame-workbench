namespace FrameWorkbench;

internal sealed class PixUnrealScriptGrant(string projectId)
{
    private readonly object gate = new();
    private bool revoked;

    internal void Revoke()
    {
        lock (gate) revoked = true;
    }

    internal void Check(string project) => Dispatch(project, static () => { });

    internal bool Allows(string project)
    {
        lock (gate) return !revoked && project == projectId;
    }

    internal void Dispatch(string project, Action send)
    {
        lock (gate)
        {
            if (revoked || project != projectId)
                throw new InvalidOperationException("此对话的 UE Python 授权已关闭，请在 PIX 对话设置中开启。");
            send();
        }
    }
}
