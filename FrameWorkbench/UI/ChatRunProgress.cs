namespace FrameWorkbench;

internal sealed class ChatRunProgress : IDisposable
{
    private static readonly TimeSpan SetupLimit = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(2);

    private readonly TimeProvider clock;
    private readonly long startedAt;
    private readonly CancellationTokenSource setup;
    private readonly CancellationTokenSource idle;
    private readonly CancellationTokenSource run;
    private bool started, frameFlow;
    private int toolCalls;
    private string stage = "准备捕获证据";
    private string? lastToolResult;
    private string? frameStop;

    internal ChatRunProgress(CancellationToken stop, TimeProvider? timeProvider = null)
    {
        clock = timeProvider ?? TimeProvider.System;
        startedAt = clock.GetTimestamp();
        setup = new(SetupLimit, clock);
        idle = new(Timeout.InfiniteTimeSpan, clock);
        run = CancellationTokenSource.CreateLinkedTokenSource(stop, setup.Token, idle.Token);
    }

    internal CancellationToken Token => run.Token;
    internal bool FrameFlow => frameFlow;
    internal bool WaitingForUnreal { get; private set; }
    internal string Summary => $"{stage} · 已用 {clock.GetElapsedTime(startedAt):hh\\:mm\\:ss} · PIX 调用 {toolCalls} 次"
        + (lastToolResult == null ? "" : " · 最近结果 " + lastToolResult);

    internal string? TimeoutMessage => setup.IsCancellationRequested ? "连接或准备超过 45 秒。"
        : idle.IsCancellationRequested ? (frameStop ?? "连续 2 分钟没有收到新模型输出或工具进展。")
        : null;

    internal void SetStage(string text) => stage = text;

    internal void PrepareConnection()
    {
        Token.ThrowIfCancellationRequested();
        WaitingForUnreal = false;
        started = false;
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        setup.CancelAfter(SetupLimit);
    }

    internal void WaitForUnreal()
    {
        Token.ThrowIfCancellationRequested();
        WaitingForUnreal = true;
        started = false;
        setup.CancelAfter(Timeout.InfiniteTimeSpan);
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        SetStage("等待已提交的 UE 作业");
    }

    internal void BeginTurn()
    {
        if (started || Token.IsCancellationRequested) return;
        started = true;
        setup.CancelAfter(Timeout.InfiniteTimeSpan);
        ModelProgress();
    }

    internal void EnterFrameFlow()
    {
        if (frameFlow || Token.IsCancellationRequested) return;
        frameFlow = true;
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    internal void StopInvestigation(string finding)
    {
        frameStop = $"待办 {finding} 连续两次三分钟检查未推进。";
        idle.Cancel();
    }

    internal void ModelProgress()
    {
        if (!started || Token.IsCancellationRequested) return;
        stage = "Codex 分析与生成";
        if (!frameFlow) idle.CancelAfter(IdleLimit);
    }

    internal long ToolStarted(string label, bool frame, int timeoutSeconds = 0)
    {
        if (frame) EnterFrameFlow();
        if (started && !frameFlow && timeoutSeconds > 0 && !Token.IsCancellationRequested)
            idle.CancelAfter(TimeSpan.FromSeconds(Math.Max(IdleLimit.TotalSeconds, timeoutSeconds + 20)));
        toolCalls++;
        stage = label;
        return clock.GetTimestamp();
    }

    internal string ToolFinished(string name, string outcome, long timestamp, bool advances = true)
    {
        lastToolResult = $"{name}（{outcome}，{clock.GetElapsedTime(timestamp).TotalSeconds:0.0} 秒）";
        if (advances) ModelProgress();
        return lastToolResult;
    }

    public void Dispose()
    {
        run.Dispose();
        idle.Dispose();
        setup.Dispose();
    }
}
