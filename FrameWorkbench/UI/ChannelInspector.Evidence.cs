using System.Windows;
using System.Windows.Controls;
using static FrameWorkbench.StudyControls;

namespace FrameWorkbench;

internal sealed partial class ChannelInspector
{
    private async Task LoadJournal(StudyPlace target, CancellationToken token)
    {
        try
        {
            var loaded = await navigation.StudyAsync(token);
            token.ThrowIfCancellationRequested();
            journal = loaded;
            add.IsEnabled = annotationControls.IsEnabled = true;
            if (decoder != null && Current is { } active) ShowAnnotation(active);
            ListObservations(target);
            if (navigation.FlowReplayReady) await LoadSignature(target, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) location.Text += "\n标注不可用 · " + ex.Message; }
    }

    private void ListObservations(StudyPlace target)
    {
        savedObservations.Children.Clear();
        if (journal == null) return;
        string texture = target.TextureKey;
        foreach (var note in journal.Data.Aliases.Values.Where(n => n.Place.View != null && n.Place.TextureKey == texture))
        {
            var view = note.Place.View!;
            var button = Button($"{view.Recipe.Swizzle} · {note.Name} · {note.GradeLabel}",
                () => Open(note.Place), $"恢复标注时的解码与选区 · {view.Recipe.Label}");
            button.HorizontalAlignment = HorizontalAlignment.Left;
            savedObservations.Children.Add(button);
        }
    }

    private void SaveDraft()
    {
        if (editing && editingKey != null)
            drafts[editingKey] = (alias.Text, proof.Text, grade.SelectedIndex, evidenceAnchor.Text);
        editing = false;
    }

    private void ShowAnnotation(StudyPlace active)
    {
        syncing = true;
        try
        {
            editingKey = active.AliasKey;
            var note = journal?.Annotation(active);
            bool restored = drafts.TryGetValue(editingKey, out var pending);
            alias.Text = restored ? pending.Name : note?.Name ?? "";
            proof.Text = restored ? pending.Proof : note?.Evidence ?? "";
            grade.SelectedIndex = restored ? pending.Grade : Math.Max(0, Array.IndexOf(ChannelNote.Grades, note?.Grade));
            evidenceAnchor.Text = restored ? pending.Anchor : note?.Anchor ?? "";
            editing = false;
            aliasStatus.Text = restored ? "未保存的草稿" : journal == null ? "等待核对本地记录" :
                note == null ? "用途待验证" : note.GradeLabel;
        }
        finally { syncing = false; }
    }

    private async Task LoadSignature(StudyPlace target, CancellationToken token)
    {
        if (journal == null || journal.Temporary) return;
        var book = journal;
        try
        {
            string? hash = await navigation.StudySignature(target, token);
            token.ThrowIfCancellationRequested();
            if (hash == null) { offers.Children.Add(Text("缺少唯一 Shader 绑定 · 仅本帧标注")); return; }
            signature = hash;
            var list = await Task.Run(() => book.Suggestions(hash), token);
            token.ThrowIfCancellationRequested();
            if (list.Length == 0) return;
            offers.Children.Add(Text("其他捕获的匹配建议 · 手动试用", true));
            foreach (var suggestion in list)
            {
                var recipe = suggestion.Recipe;
                offers.Children.Add(Button($"{suggestion.Name} · {recipe.Swizzle}", () =>
                {
                    if (token.IsCancellationRequested || surface == null) return;
                    try
                    {
                        _ = new ChannelSurface.Decoder(surface, recipe);
                        Apply(canvas.State with { Recipe = recipe });
                        alias.Text = suggestion.Name;
                        grade.SelectedIndex = 1;
                        proof.Clear();
                        evidenceAnchor.Clear();
                        aliasStatus.Text = "仅试用 · 待验证，尚未保存";
                        editing = true;
                    }
                    catch (Exception e) { Touch(e.Message); }
                }, recipe.Label));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested) offers.Children.Add(Text("仅本帧标注 · " + e.Message));
        }
    }

    private void SaveAlias(bool restore)
    {
        try
        {
            if (Current is not { View: not null } active || decoder == null || journal == null || !navigation.CurrentStudy(journal)) return;
            string level = ChannelNote.Grades[Math.Max(0, grade.SelectedIndex)];
            journal.SetAnnotation(active, restore ? null : new(active, alias.Text.Trim(), proof.Text.Trim(),
                level is "shader" or "experiment", signature, level, evidenceAnchor.Text.Trim()));
            drafts.Remove(active.AliasKey);
            ShowAnnotation(active);
            ListObservations(active);
            if (journal.SuggestionError != null) aliasStatus.Text += "\n跨帧建议未保存 · " + journal.SuggestionError;
            else if (journal.Temporary) aliasStatus.Text += " · 仅当前回放";
            else if (!restore && signature == null) aliasStatus.Text += " · 仅本帧";
            else if (restore) aliasStatus.Text = "已恢复原名，可撤销";
        }
        catch (Exception ex) { aliasStatus.Text = ex.Message; }
    }

    private void UndoAlias()
    {
        try
        {
            if (journal == null || Current is not { } active || !navigation.CurrentStudy(journal)) return;
            if (!editing && !drafts.ContainsKey(active.AliasKey)) journal.Undo(active);
            drafts.Remove(active.AliasKey);
            ShowAnnotation(active);
            ListObservations(active);
        }
        catch (Exception ex) { aliasStatus.Text = ex.Message; }
    }

    private void Ask()
    {
        if (Current is not { } active || journal == null) { Touch("请等待本地记录就绪。"); return; }
        var topics = journal.Data.Topics.Where(t => t.Pins.Any(p => p.Key == active.Key)).Select(t => t.Name).ToArray();
        var sample = active.View is { X: int x, Y: int y } ? decoder?.Inspect(x, y) : null;
        navigation.AskStudy(active, topics.Length == 0 ? "通道分析" : string.Join(" / ", topics), journal, sample);
    }

    internal async void OpenShader()
    {
        if (Current == null || load == null) return;
        var token = load.Token;
        try { await navigation.OpenStudyShader(Current, token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Touch(ex.Message); }
    }

    internal void RefreshLinks()
    {
        if (Opened && Current is { } active) PresentLinks(active);
    }

    private void PresentLinks(StudyPlace target)
    {
        upstream.Children.Clear();
        if (navigation.Studies.Step(target) is { Anchor: { Length: > 0 } anchor } step)
            upstream.Children.Add(Text($"Shader 定位 · {anchor}\n{step.Calculation}"));
        foreach (var link in navigation.Studies.Links(target))
        {
            var other = link.Producer.Global == target.Global ? link.Consumer : link.Producer;
            var button = Button($"已核实 · {link.Producer.Global} {link.Producer.Binding.Slot.Split(',')[0]} → " +
                $"{link.Consumer.Global} {link.Consumer.Binding.Slot.Split(',')[0]}",
                () => Open(StudyPlace.At(other, revision: navigation.StudyDocument?.PublishedRevision)),
                $"{other.Binding.Slot} · #{other.Resource}");
            upstream.Children.Add(button);
        }
    }

    private async void ReadNeighbours()
    {
        if (Current is not { } target || load == null) return;
        var token = load.Token;
        var hint = Text("正在读取资源历史…");
        try
        {
            PresentLinks(target);
            upstream.Children.Add(hint);
            if (!navigation.FlowReplayReady)
            {
                hint.Text = "请先在输出里开始 PIX 回放，再查询原生读写记录。";
                return;
            }
            var observations = await navigation.StudyNeighbours(target, token);
            token.ThrowIfCancellationRequested();
            if (hint.Parent != upstream) return;
            hint.Text = observations.Length == 0 ? "未取得其他可定位的读写记录。" : "原生读写记录 · 不代表已确认的交接";
            foreach (var observation in observations)
            {
                upstream.Children.Add(Button(observation.Label, () => Visit(observation.Place, target, token), observation.Place.Title));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!token.IsCancellationRequested) hint.Text = e.Message; }
    }

    private async void Visit(StudyPlace other, StudyPlace target, CancellationToken token)
    {
        try
        {
            var bindings = await navigation.StudyBindings(other, token);
            token.ThrowIfCancellationRequested();
            var resource = target.Texture!;
            var matches = bindings.Where(b => b.Resource == resource.Resource ||
                resource.NativeObject != 0 && b.NativeObject == resource.NativeObject).ToArray();
            if (matches is [var single]) Open(StudyPlace.At(single));
            else Touch($"GID {other.Global} 无法唯一匹配该资源。请从事件树核对绑定。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Touch(ex.Message); }
    }
}
