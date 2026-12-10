using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace FrameWorkbench;

internal sealed partial class ChatPanel
{
    private PixShaderWatch? shaderWatch;
    private ChatTarget? watchedTarget;
    private void Submit()
    {
        if (store == null || thread == null || Model is not { } model)
        {
            status.Text = "请先在设置中检测 Codex 订阅。";
            return;
        }
        string question = input.Text.Trim();
        if (question.Length == 0)
            return;
        if (!ValidateFiles(thread.Files, model))
            return;

        bool replacing = editing != null;
        var turn = editing ?? new ChatTurn
        {
            Target = thread.Files.LastOrDefault(f => f.Target != null)?.Target ?? pix.Snapshot(store.Identity),
        };
        turn.Question = question;
        turn.FrameFlowRetryFrom = null;
        turn.FrameFlowAttempt = false;
        turn.Model = model.Id;
        turn.Effort = thread.Effort;
        turn.HistoryImages = model.Images;
        turn.ProjectId = store.Project?.Id;
        turn.Files = thread.Files.ToList();
        turn.State = "排队中";
        editing = null;
        if (!replacing)
            thread.Turns.Add(turn);
        if (thread.Turns.Count == 1)
            thread.Title = FrameFlowText.Limit(question, 26);
        thread.Files = [];
        input.Clear();
        thread.Draft = "";
        Save();
        UpdateThreadTitle();
        Render();
        Pump();
    }

    private bool ValidateFiles(IReadOnlyList<ChatFile> files, CodexChatModel model)
    {
        if (files.Any(f => f.IsImage) && !model.Images)
        {
            status.Text = "此模型未确认支持图像，请选择支持图像的模型。";
            return false;
        }
        if (files.Any(f => !f.IsImage && !f.Mime.StartsWith("text/", StringComparison.Ordinal)))
        {
            status.Text = "请移除不受支持的附件，只发送图片或 UTF-8 文本。";
            return false;
        }
        return true;
    }

    private void Pump()
    {
        if (store == null || closing || !pix.ChatDocumentActive)
            return;
        int limit = Environment.ProcessorCount >= 8 ? 2 : 1;
        foreach (var t in store.Threads.ToArray())
        {
            if (activeTasks >= limit)
                break;
            if (running.ContainsKey(t.Id))
                continue;
            var next = t.Turns.FirstOrDefault(q => q.State is "排队中" or "编辑中");
            if (next?.State == "排队中")
                _ = Execute(t, next);
        }
    }

    private async Task Execute(ChatThread owner, ChatTurn turn)
    {
        using var c = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var progress = new ChatRunProgress(c.Token);
        if (pix.Navigation.IsWholeFrameRequest(turn.Question) &&
            !System.Text.RegularExpressions.Regex.IsMatch(turn.Question, @"^(?:打开|查看|显示|open|show)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            turn.FrameFlowAttempt = true;
            progress.EnterFrameFlow();
        }
        running.Add(owner.Id, c);
        activeProgress.Add(turn, progress);
        activeTasks++;
        turn.State = "运行中";
        tick.Start();
        void Activity(string s)
        {
            if (s.Length > 0 && turn.Activities.LastOrDefault() != s)
            {
                if (turn.Activities.Count >= 512)
                    turn.Activities.RemoveAt(0);
                turn.Activities.Add(s);
            }
        }
        try
        {
            Activity("读取事件、纹理绑定与资源历史");
            Save(owner);
            if (thread == owner)
                Render();
            if (!pix.ChatCurrent(store!.CapturePath, turn.Target))
                throw new IOException("提交后捕获已关闭或回放版本已变化，请重新选择事件。");
            string? resume = pix.Navigation.ResumeFrameFlow(turn);
            if (resume != null)
            {
                progress.EnterFrameFlow();
                Activity("复用当前回放的整帧草稿和取证");
            }
            try
            {
                turn.Evidence = await pix.Navigation.ChatEvidence(turn.Target, progress.Token);
            }
            catch (TimeoutException)
            {
                turn.Evidence = "PIX 取证超时，只有已固定的选择。";
            }
            if (!pix.ChatCurrent(store.CapturePath, turn.Target))
                throw new IOException("取证时捕获已关闭或回放版本已变化。");

            var project = turn.ProjectId != null && store.Project?.Id == turn.ProjectId ? store.Project : null;
            var watch = new FlowIssueWatch();
            bool callActive = false, checkPending = false;
            var checks = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
            checks.Tick += (_, _) =>
            {
                if (!progress.FrameFlow) return;
                if (callActive) checkPending = true; else CheckInterval();
            };
            void CheckInterval()
            {
                checkPending = false;
                var open = pix.Navigation.InvestigationState(turn);
                if (open.FirstOrDefault() is { Key: not null } first) watch.Start(first.Key, first.Value);
                if (watch.Check(open) is { } stuck) progress.StopInvestigation(pix.Navigation.FlowContinuation(turn, stuck).Blocker);
                else Activity($"整帧三分钟检查 · {open.Count} 项 · {open.Keys.FirstOrDefault()}");
            }
            checks.Start();
            try
            {
            while (true)
            {
                var before = pix.Navigation.InvestigationState(turn);
                if (before.FirstOrDefault() is { Key: not null } first) watch.Start(first.Key, first.Value);
                await using var bridge = new PixChatToolPipe(Dispatcher, async (call, token) =>
                {
                    if (!pix.ChatCurrent(store.CapturePath, turn.Target))
                        throw new InvalidOperationException("该轮对话的捕获已切换或回放版本已变化。");
                    string name = call["name"]?.ToString() ?? "";
                    bool prepare = name == "pix_prepare_frame_render_flow" ||
                        (name == "pix_open_frame_render_flow" && call["arguments"]?["action"]?.ToString() == "generate");
                    if (prepare) turn.FrameFlowAttempt = true;
                    string stage = name switch
                    {
                        _ when prepare => "准备整帧动作",
                        "pix_validate_frame_render_flow" => "校验整帧覆盖",
                        "pix_publish_frame_render_flow" => "发布流程图",
                        _ => "PIX 取证 · " + name,
                    };
                    if (progress.FrameFlow) pix.Navigation.CheckEvidenceAttempt(turn, watch, call);
                    callActive = true;
                    long started = progress.ToolStarted(stage, prepare);
                    Activity("PIX MCP · " + name);
                    renderPending = true;
                    byte[]? png = null;
                    try
                    {
                        var result = await pix.Navigation.ChatTool(turn, call, token, () =>
                            pix.ChatCurrent(store.CapturePath, turn.Target), SaveTexture, receipt =>
                            {
                                if (turn.Exports.All(item => item.JobId != receipt.JobId))
                                {
                                    turn.Exports.Add(receipt);
                                    Save(owner);
                                }
                            }, project, delivery =>
                            {
                                if (!turn.Deliveries.Contains(delivery))
                                {
                                    turn.Deliveries.Add(delivery);
                                    Save(owner);
                                }
                            }, turn.HistoryImages ? bytes => png = bytes : null);
                        if (!pix.ChatCurrent(store.CapturePath, turn.Target))
                            throw new InvalidOperationException("该轮对话的捕获已切换或回放版本已变化。");
                        token.ThrowIfCancellationRequested();
                        Activity("证据已返回 · " + progress.ToolFinished(name, "已返回", started));
                        return PixMcpProtocol.ToolResult(result, png: turn.HistoryImages ? png : null);
                    }
                    catch (Exception error) when (!progress.Token.IsCancellationRequested)
                    {
                        string outcome = error is OperationCanceledException ? "取证超时" : "失败";
                        Activity(progress.ToolFinished(name, outcome, started));
                        if (error is ArgumentException or InvalidOperationException or IOException)
                            Activity(FrameFlowText.Limit(error.Message, 320));
                        throw;
                    }
                    finally
                    {
                        callActive = false;
                        pix.Navigation.FinishEvidenceAttempt(turn, watch);
                        if (checkPending && turn.PublishedFlow == null) CheckInterval();
                        if (name == "pix_publish_frame_render_flow" && turn.PublishedFlow != null)
                            Save(owner);
                        renderPending = true;
                    }

                    ChatFile SaveTexture(ChatTarget target, byte[] image)
                    {
                        token.ThrowIfCancellationRequested();
                        string hash = ChatStore.Hash(image);
                        var existing = turn.ToolFiles.FirstOrDefault(file => file.Target == target && file.Blob == hash);
                        if (existing != null)
                        {
                            png = image;
                            return existing;
                        }
                        if (turn.ToolFiles.Count >= 8 || turn.ToolFiles.Sum(file => file.Bytes) + image.Length > 12 * 1024 * 1024)
                            throw new IOException("本轮 PIX 图像证据已达上限（8 张或 12 MiB）。");
                        png = image;
                        var file = new ChatFile(Guid.NewGuid().ToString("N"), $"{target.Texture!.Slot} · Global ID {target.Event}.png",
                            "image/png", store.Blob(png), png.Length, Target: target);
                        turn.ToolFiles.Add(file);
                        Save(owner);
                        return file;
                    }
                }, progress.Token);
                    Activity("连接 Codex 订阅");
                    turn.Answer = await CodexChatClient.Run(owner, turn, store, bridge.Name, progress, resume, text =>
                    {
                        turn.Answer = text;
                        renderPending = true;
                    }, message =>
                    {
                        Activity(message);
                        renderPending = true;
                    });
                if (!progress.FrameFlow || turn.PublishedFlow?.AnalysisComplete == true) break;
                c.Token.ThrowIfCancellationRequested();
                if (!pix.ChatCurrent(store.CapturePath, turn.Target)) throw new IOException("捕获或回放版本已变化。");
                var after = pix.Navigation.FlowContinuation(turn);
                resume = (after.Resume ?? "请准备当前整帧捕获") + "\n继续当前任务，从 review、cards 和已有证据开始。当前待查项：" + after.Blocker;
                Activity("继续整帧审阅 · " + after.Blocker);
            }
            }
            finally { checks.Stop(); }
            if (!pix.ChatCurrent(store.CapturePath, turn.Target))
                throw new OperationCanceledException("捕获已关闭或回放版本已变化。");
            turn.State = turn.FrameFlowAttempt && turn.PublishedFlow?.AnalysisComplete != true ? "部分完成" : "完成";
        }
        catch (OperationCanceledException ex)
        {
            if (c.IsCancellationRequested)
                turn.FinishWithoutAnswer(turn.Error.Length == 0 ? "已停止" : "已中断", turn.Error);
            else if (progress.TimeoutMessage is { } timeout && progress.FrameFlow)
                turn.FinishWithoutAnswer("部分完成", timeout + " " + pix.Navigation.FlowContinuation(turn).Blocker);
            else if (progress.TimeoutMessage is { } chatTimeout)
                turn.FinishWithoutAnswer("失败", chatTimeout);
            else
                turn.FinishWithoutAnswer("已中断", ex.Message);
        }
        catch (Exception e)
        {
            turn.FinishWithoutAnswer("失败", e.Message);
        }
        finally
        {
            if (turn.FrameFlowAttempt) pix.Navigation.FinishFlowInvestigation(turn);
            if (turn.PublishedFlow is { AnalysisComplete: false } partial)
                progress.SetStage($"流程图部分确认 · {partial.ReviewCount} 项待核实");
            else if (turn.State == "完成") progress.SetStage(turn.PublishedFlow == null ? "回答完成" : "流程图已发布");
            turn.RunSummary = progress.Summary;
            activeProgress.Remove(turn);
            running.Remove(owner.Id);
            activeTasks--;
            Save(owner);
            renderPending = true;
            if (!closing && thread == owner)
                Render();
            CapacityAvailable?.Invoke();
        }

    }

    private void EditQueued(ChatTurn turn)
    {
        if (thread == null || turn.State != "排队中")
            return;
        if (editing != null || input.Text.Length > 0 || thread.Files.Count > 0)
        {
            status.Text = "请先完成当前草稿。";
            return;
        }
        editing = turn;
        turn.State = "编辑中";
        thread.Files = turn.Files.ToList();
        input.Text = turn.Question;
        input.Focus();
        Render();
        Save();
    }

    private void Steer(ChatTurn queued)
    {
        if (
            thread == null
            || !running.TryGetValue(thread.Id, out var c)
            || thread.Turns.FirstOrDefault(t => t.State == "运行中") is not { } active
        )
            return;
        var files = active.Files.Concat(queued.Files).DistinctBy(f => f.Id).ToList();
        var model = choices.FirstOrDefault(m => m.Id == queued.Model);
        if (model == null || !ValidateFiles(files, model))
            return;
        try { CheckCapacity(files, 0, 0); }
        catch (IOException e) { status.Text = e.Message; return; }
        queued.Question = active.Question + "\n\n补充方向：" + queued.Question;
        queued.FrameFlowRetryFrom = null;
        queued.FrameFlowAttempt = false;
        queued.Target = active.Target;
        queued.Files = files;
        thread.Turns.Remove(queued);
        thread.Turns.Insert(thread.Turns.IndexOf(active) + 1, queued);
        c.Cancel();
        Save();
    }

    private async void Jump(ChatTarget target, bool texture)
    {
        if (store == null || target.Capture != store.Identity)
        {
            status.Text = "请打开引用所属的捕获。";
            return;
        }
        try
        {
            await pix.OpenChatTarget(target, texture, lifetime.Token);
        }
        catch (Exception e)
        {
            if (!closing)
                status.Text = e.Message;
        }
    }

    private bool AtEnd => scroll.ScrollableHeight - scroll.VerticalOffset < 16;

    private void Render(bool followLatest = false)
    {
        if (thread == null || store == null || closing)
            return;
        bool atEnd = followLatest || AtEnd;
        UpdateComposerActions();
        liveRows.Clear();
        queue.Children.Clear();
        transcript.Children.Clear();
        chips.Children.Clear();
        if (thread.Turns.Count == 0)
            transcript.Children.Add(empty);
        foreach (var f in thread.Files.ToArray())
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal };
            var preview = ChatButton(f.Name, "预览或编辑附件", () => Guard(() => PreviewFile(f, true)));
            preview.Content = new TextBlock { Text = f.Name, TextTrimming = TextTrimming.CharacterEllipsis };
            preview.MaxWidth = 170;
            preview.ToolTip = f.Name;
            var remove = ChatButton("×", "移除 " + f.Name, () =>
                {
                    thread.Files.Remove(f);
                    dirty = true;
                    Render();
            });
            System.Windows.Automation.AutomationProperties.SetName(remove, "移除 " + f.Name);
            Add(group, preview, remove);
            var file = Surface(group);
            file.Margin = new Thickness(0, 0, 5, 4);
            chips.Children.Add(file);
        }
        foreach (var t in thread.Turns)
        {
            if (t.State is "排队中" or "编辑中")
            {
                var row = new WrapPanel { Margin = new Thickness(5, 2, 4, 0) };
                if (t.State == "排队中")
                {
                    row.Children.Add(ChatButton("编辑", "修改待发问题", () => EditQueued(t)));
                    if (running.ContainsKey(thread.Id))
                        row.Children.Add(
                            ChatButton("调整方向", "将此消息用于当前任务", () => Steer(t))
                        );
                }
                row.Children.Add(ChatButton("移除", "移除待发消息", () =>
                    {
                        if (editing == t)
                        {
                            editing = null;
                            input.Clear();
                            thread.Files = [];
                        }
                        thread.Turns.Remove(t);
                        Save();
                        Render();
                        Pump();
                    }));
                var queuedText = Caption(t.State + " · " + t.Question.ReplaceLineEndings(" "));
                queuedText.ToolTip = t.Question;
                queuedText.Margin = new Thickness(9, 5, 9, 0);
                var queued = new StackPanel();
                Add(queued, queuedText, row);
                var queuedCard = Surface(queued);
                queuedCard.Margin = new Thickness(0, 0, 0, 5);
                queue.Children.Add(queuedCard);
                continue;
            }
            var turn = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
            transcript.Children.Add(turn);
            var title = Line(t.Question);
            title.FontSize = 13;
            title.LineHeight = 20;
            title.Margin = new Thickness(0);
            var bubble = Surface(title, "ChatBubble", radius: 12);
            bubble.Margin = new Thickness(32, 0, 0, 5);
            bubble.Padding = new Thickness(11, 7, 11, 7);
            bubble.MaxWidth = 575;
            bubble.HorizontalAlignment = HorizontalAlignment.Right;
            turn.Children.Add(bubble);
            var requestRefs = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            requestRefs.Children.Add(
                Chip(t.Target.Event is uint id ? $"Global ID {id}" : "定位提问事件", t.Target.Label, () => Jump(t.Target, false))
            );
            if (t.Target.Texture != null)
                requestRefs.Children.Add(
                    Chip("查看纹理", t.Target.Label, () => Jump(t.Target, true))
                );
            foreach (var f in t.Files)
                requestRefs.Children.Add(
                    Chip(f.Name, "显示已发送的附件", () => Guard(() => PreviewFile(f, false)))
                );
            turn.Children.Add(requestRefs);
            var refs = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var f in t.ToolFiles)
            {
                refs.Children.Add(Chip(f.Name, "查看 PIX 取证图", () => Guard(() => PreviewFile(f, false))));
                if (f.Target is { } target)
                    refs.Children.Add(Chip("定位纹理", "返回取证事件和子资源", () => Jump(target, true)));
            }
            foreach (var receipt in t.Exports)
            {
                refs.Children.Add(Chip($"导出 · {receipt.FileName}", "打开带清单的导出目录", () =>
                    Guard(() => Process.Start(new ProcessStartInfo(PixExportStore.Folder(receipt.JobId)) { UseShellExecute = true }))));
                if (pix.Navigation.AppliedChatShaderJob == receipt.JobId)
                    refs.Children.Add(Chip("撤销 PIX 替换", "把此 Shader 恢复到原始回放", () => ChangeShaderReplay(receipt, rollback: true)));
                else if (receipt.Kind == "shader-candidate" && receipt.Source.InterfaceMatches == true)
                    refs.Children.Add(Chip("检查并应用到 PIX", "复核候选、回放版本和影响范围", () => ChangeShaderReplay(receipt, rollback: false)));
                if (receipt.Kind == "shader-draft")
                    refs.Children.Add(shaderWatch?.Job == receipt.JobId
                        ? Chip("停止监视", "停止保存时编译", () => { StopShaderWatch(); Render(); })
                        : Chip("监视 HLSL 草稿", "打开可编辑草稿目录，保存后生成候选", () => StartShaderWatch(t, receipt)));
            }
            foreach (var delivery in t.Deliveries)
                refs.Children.Add(Chip($"{delivery.Editor} · {delivery.FileName}", "打开项目中的交付目录", () => Guard(() =>
                {
                    if (store?.Project is not { } project)
                        throw new IOException("请先选择此交付的项目。");
                    Process.Start(new ProcessStartInfo(PixProjectDelivery.Folder(project, delivery)) { UseShellExecute = true });
                })));
            if (t.PublishedFlow is { } published)
                refs.Children.Add(Chip("打开已发布流程图", published.Title, () => Guard(() => pix.Navigation.OpenChatPublishedFlow(published))));
            var progressLabel = Caption(activeProgress.TryGetValue(t, out var progress) ? progress.Summary : t.RunSummary ?? "");
            progressLabel.TextWrapping = TextWrapping.Wrap;
            if (progressLabel.Text.Length > 0) turn.Children.Add(progressLabel);
            var activity = Line(string.Join("\n", t.Activities));
            activity.FontSize = 11;
            activity.Margin = new Thickness(6, 3, 6, 6);
            activity.SetResourceReference(TextBlock.ForegroundProperty, "ChatMuted");
            if (t.Activities.Count > 0 || t.State == "运行中")
            {
                var activityLabel = Caption("任务活动 · " + t.State);
                var exp = new Expander
                {
                    Style = (Style)Resources["ChatActivity"],
                    Header = activityLabel,
                    Content = activity,
                    IsExpanded = t.Expanded,
                    Margin = new Thickness(0, 2, 0, 4),
                };
                exp.Expanded += (_, _) => t.Expanded = true;
                exp.Collapsed += (_, _) => t.Expanded = false;
                turn.Children.Add(exp);
            }
            var body = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            turn.Children.Add(body);
            if (t.State == "运行中")
            {
                var waiting = Caption("正在生成回复…");
                waiting.Visibility = t.Answer.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                var live = new StackPanel { Tag = t.Answer };
                Add(body, waiting, live);
                RenderAnswerBody(live, t, streaming: true);
                liveRows[t] = (live, activity, waiting, progressLabel);
            }
            else
            {
                RenderAnswerBody(body, t, streaming: false);
                AddAnswerReferences(refs, t);
            }
            if (refs.Children.Count > 0)
                turn.Children.Add(refs);
            if (t.Error.Length > 0)
            {
                var error = Line(t.State + " · " + t.Error);
                error.SetResourceReference(TextBlock.ForegroundProperty, "ChatError");
                turn.Children.Add(error);
            }
            if (t.State is "失败" or "已中断" or "已停止")
                turn.Children.Add(Chip("重试", "重试当前问题，续用仍有效的整帧草稿", () => Retry(t)));
        }
        if (atEnd)
            scroll.ScrollToEnd();
    }

    private void Retry(ChatTurn previous)
    {
        if (store == null || thread == null) return;
        var model = choices.FirstOrDefault(m => m.Id == previous.Model) ?? Model;
        if (model == null)
        {
            status.Text = "请先检测 Codex 订阅。";
            return;
        }
        if (!ValidateFiles(previous.Files, model)) return;

        bool frame = previous.FrameFlowAttempt || previous.Activities.Any(s =>
            s.StartsWith("PIX MCP · pix_prepare_frame_render_flow", StringComparison.Ordinal) ||
            s.StartsWith("PIX MCP · pix_validate_frame_render_flow", StringComparison.Ordinal));
        var target = previous.Target;
        if (frame && target.Capture == store.Identity && pix.ChatDocumentActive && !pix.ChatCurrent(store.CapturePath, target))
        {
            var current = pix.Snapshot(store.Identity);
            if (previous.Files.Any(f => f.Target is { } anchor && !pix.ChatCurrent(store.CapturePath, anchor)))
            {
                status.Text = "附件绑定了之前的回放版本，请在当前回放重新附图后提交。";
                return;
            }
            if (pix.ChatCurrent(store.CapturePath, current)) target = current;
        }

        thread.Turns.Add(new ChatTurn
        {
            Question = previous.Question,
            Target = target,
            Files = previous.Files.ToList(),
            Model = model.Id,
            Effort = model.Efforts.Contains(previous.Effort) ? previous.Effort : "",
            HistoryImages = model.Images,
            ProjectId = previous.ProjectId,
            FrameFlowAttempt = frame,
            FrameFlowRetryFrom = frame && target == previous.Target ? previous.Id : null,
        });
        Save();
        Render();
        Pump();
    }

    private async void ChangeShaderReplay(PixExportReceipt receipt, bool rollback)
    {
        if (closing) return;
        try
        {
            if (rollback)
            {
                await pix.Navigation.RollbackChatShader(receipt.JobId, () => pix.ChatDocumentActive);
                status.Text = "已核实 PIX 回放恢复到原始 Shader。";
            }
            else if (await pix.Navigation.ApplyChatShader(receipt, () => pix.ChatDocumentActive,
                message => MessageBox.Show(Window.GetWindow(this), message, "应用 Shader 候选",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes, lifetime.Token))
                status.Text = "已核实 PIX 回放使用该 Shader 候选。";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException
            or System.Text.Json.JsonException or TimeoutException or OperationCanceledException)
        {
            status.Text = error.Message;
        }
        finally
        {
            if (!closing)
            {
                InterruptStaleTurns();
                pix.SelectionChanged();
                Render();
            }
        }
    }

    private async void StartShaderWatch(ChatTurn turn, PixExportReceipt draft)
    {
        var owner = thread;
        var captureStore = store;
        if (owner == null || captureStore == null || closing) return;
        try
        {
            var token = lifetime.Token;
            var target = pix.Snapshot(captureStore.Identity);
            if (draft.Source.ReplayModId != target.ReplayModId || draft.Source.ReplayVersion != target.Modification)
                throw new InvalidOperationException("Shader 草稿和当前 PIX 回放版本不对应。");
            var verified = await PixExportStore.Verify(draft.JobId, await PixExportStore.CaptureHash(pix.CapturePath, token), token);
            var seed = await File.ReadAllBytesAsync(Path.Combine(PixExportStore.Folder(verified.JobId), verified.FileName), token);
            if (!pix.ChatCurrent(captureStore.CapturePath, target))
                throw new InvalidOperationException("启动监视时 PIX 回放已变化。");
            StopShaderWatch();
            watchedTarget = target;
            shaderWatch = new PixShaderWatch(verified, seed, Dispatcher, Compile, error => status.Text = error);
            Process.Start(new ProcessStartInfo(Path.GetDirectoryName(shaderWatch.FilePath)!) { UseShellExecute = true });
            status.Text = "监视中 · " + shaderWatch.FilePath;
            Render();

            async Task Compile(string source, CancellationToken stopping)
            {
                var live = new ChatTurn { Target = target };
                bool CaptureCurrent() => pix.ChatCurrent(captureStore.CapturePath, target);
                void SaveReceipt(PixExportReceipt item)
                {
                    if (turn.Exports.All(export => export.JobId != item.JobId))
                        turn.Exports.Add(item);
                }
                var next = await pix.Navigation.ChatTool(live, new JsonObject
                {
                    ["name"] = "pix_prepare_shader_workspace",
                    ["arguments"] = new JsonObject { ["globalId"] = draft.Source.GlobalId, ["stage"] = draft.Source.Stage,
                        ["entryPoint"] = draft.Source.EntryPoint, ["source"] = source },
                }, stopping, CaptureCurrent, onExport: SaveReceipt);
                var compiled = await pix.Navigation.ChatTool(live, new JsonObject
                {
                    ["name"] = "pix_compile_shader_workspace",
                    ["arguments"] = new JsonObject { ["jobId"] = next["JobId"]!.GetValue<string>() },
                }, stopping, CaptureCurrent, onExport: SaveReceipt);
                status.Text = compiled["compiled"]!.GetValue<bool>() ? "已为保存的 HLSL 生成 Shader 候选。"
                    : compiled["Diagnostics"]!.GetValue<string>();
                Save(owner);
                Render();
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException
            or System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException or OperationCanceledException)
        {
            status.Text = error.Message;
        }
    }

    private void StopShaderWatch()
    {
        shaderWatch?.Dispose();
        shaderWatch = null;
        watchedTarget = null;
    }

    private void ChooseFiles()
    {
        var d = new OpenFileDialog { Multiselect = true };
        if (d.ShowDialog(Window.GetWindow(this)) == true)
            Guard(() => Import(d.FileNames));
    }

    private void Import(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (new FileInfo(path).Length > 8 * 1024 * 1024)
                throw new IOException("附件超过 8 MiB。");
            string mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".txt" or ".md" or ".hlsl" or ".json" or ".log" or ".csv" => "text/plain",
                _ => throw new IOException("只支持 PNG、JPEG、WebP 图片或 UTF-8 文本附件。"),
            };
            AddFile(Path.GetFileName(path), File.ReadAllBytes(path), mime);
        }
    }

    private void AddFile(string name, byte[] bytes, string mime, ChatTarget? target = null)
    {
        if (thread == null || store == null)
            return;
        if (
            mime.StartsWith("image/")
            && Model?.Images != true
        )
            throw new IOException("此模型未确认支持图像。");
        if (mime == "text/plain")
        {
            string text = new UTF8Encoding(false, true).GetString(bytes);
            if (text.Length > 256 * 1024)
                throw new IOException("文本附件超过限制。");
        }
        CheckCapacity(thread.Files, bytes.Length, 1);
        thread.Files.Add(
            new(Guid.NewGuid().ToString("N"), name, mime, store.Blob(bytes), bytes.Length, Target: target)
        );
        dirty = true;
        Render();
    }

    internal async void AddFlowEvidence(FrameFlowDocument diagram, FrameFlowStage stage, FrameFlowTexture? texture)
    {
        var owner = thread;
        ChatTarget? anchor = null;
        Guard(() =>
        {
            if (store == null || !pix.Navigation.IsCurrentFlow(diagram)) return;
            var action = diagram.Presentation.NavigationAction(stage);
            uint? id = texture?.Fact.Global ?? action?.ReplayGlobalId ?? action?.GlobalId;
            var point = texture?.Point;
            ChatBinding? binding = texture == null ? null :
                new(texture.Fact.Resource, texture.Binding.Slot, texture.Name, texture.Binding.Format);
            var target = new ChatTarget(store.Identity, id, id, texture?.Fact.Queue ?? stage.Queue, "", binding,
                point?.Mip ?? 0, point?.Slice ?? 0, point?.Depth ?? 0, point?.Sample ?? 0, diagram.Modification, "",
                texture == null ? "" : $"{texture.Channel} · {texture.Mapping}", SelectedBinding: binding, ReplayModId: diagram.ModId);
            if (!pix.ChatCurrent(store.CapturePath, target)) return;
            var lines = new List<string> { diagram.Title ?? diagram.Name, stage.Title, FrameFlowPresentation.Description(stage),
                $"队列 {target.Queue} · 原生行 {texture?.Fact.Index ?? action?.Index ?? stage.First} · Global ID {id}" };
            if (texture != null) lines.AddRange([texture.Name, texture.Caption, texture.Description ?? "", $"SHA-256 {texture.Sha256}"]);
            AddFile("帧渲染流程证据.txt", Encoding.UTF8.GetBytes(string.Join("\n", lines)), "text/plain", target);
            anchor = target;
            input.Focus();
        });
        if (anchor == null || owner == null || texture == null || Model?.Images != true) return;
        try
        {
            var bytes = await pix.Navigation.ReadSharedFlowImage(diagram, texture);
            if (bytes != null && ReferenceEquals(thread, owner) && Model?.Images == true)
                Guard(() => AddFile("帧渲染流程预览.png", bytes, "image/png", anchor));
        }
        catch (OperationCanceledException) { }
    }

    private void CheckCapacity(IReadOnlyList<ChatFile> files, long bytes, int count)
    {
        if (
            files.Sum(f => f.Original == null ? 1 : 2) + count > 8
            || files.Sum(f =>
                f.Bytes + (f.Original == null ? 0 : store!.Read(f.Original).Length)
            ) + bytes
                > 8 * 1024 * 1024
        )
            throw new IOException("每条消息最多 8 个附件，共 8 MiB，RT 原图和标注图分别计数。");
    }

    private void Annotate()
    {
        if (store == null || thread == null || Model?.Images != true)
            return;
        var target = pix.Snapshot(store.Identity);
        var source = pix.SnapshotImage(target);
        var f = ChatAnnotation.Edit(Window.GetWindow(this), store, target, source);
        if (f != null)
        {
            CheckCapacity(thread.Files, f.Bytes + source.Length, 2);
            thread.Files.Add(f);
            dirty = true;
            Render();
        }
    }

    private void PreviewFile(ChatFile f, bool edit)
    {
        if (store == null || thread == null)
            return;
        if (edit && f.Original != null && f.Target != null)
        {
            var next = ChatAnnotation.Edit(
                Window.GetWindow(this),
                store,
                f.Target,
                store.Read(f.Original),
                f
            );
            if (next != null)
            {
                CheckCapacity(thread.Files.Select(file => file == f ? next : file).ToArray(), 0, 0);
                thread.Files[thread.Files.IndexOf(f)] = next;
                dirty = true;
                Render();
            }
            return;
        }
        FrameworkElement body = f.IsImage
            ? new Image
            {
                Source = ChatAnnotation.Decode(store.Read(f.Blob)),
                Stretch = Stretch.Uniform,
            }
            : new TextBox
            {
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Text = f.Mime.StartsWith("text/")
                    ? Encoding.UTF8.GetString(store.Read(f.Blob))
                    : $"{f.Name} · {f.Bytes:N0} 字节",
            };
        if (f.Original != null)
            body = Compare(store.Read(f.Original), store.Read(f.Blob));
        new Window
        {
            Owner = Window.GetWindow(this),
            Content = body,
            Title = f.Name,
            Width = 630,
            Height = 440,
        }.Show();
    }
}
