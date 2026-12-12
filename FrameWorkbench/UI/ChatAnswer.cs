using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace FrameWorkbench;

internal sealed partial class ChatPanel
{
    internal static FrameworkElement Compare(byte[] before, byte[] after)
    {
        var a = new Image { Source = ChatAnnotation.Decode(before), Stretch = Stretch.Uniform };
        var b = new Image { Source = ChatAnnotation.Decode(after), Stretch = Stretch.Uniform };
        var grid = new Grid();
        Add(grid, a, b);
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Value = .5,
            ToolTip = "拖动查看前后差异",
        };
        void Clip() =>
            b.Clip = new RectangleGeometry(
                new Rect(0, 0, Math.Max(0, b.ActualWidth * slider.Value), b.ActualHeight)
            );
        b.SizeChanged += (_, _) => Clip();
        slider.ValueChanged += (_, _) => Clip();
        var root = new DockPanel();
        SetDock(slider, Dock.Bottom);
        root.Children.Add(slider);
        root.Children.Add(grid);
        return root;
    }

    private static readonly FontFamily CodeFont = new("Consolas");
    private static readonly Regex InlineMarkup = new(
        @"\[(?:Global\s*ID\s*(?<id>\d+)|(?<texture>当前纹理)|纹理\s*#(?<resource>\d+))\]|\*\*(?<bold>.+?)\*\*|\x60(?<inline>[^\x60\n]+)\x60");
    private static readonly Regex HeadingMarkup = new(@"^[ ]{0,3}(?<level>#{1,6})[ \t]+(?<text>.*?)(?:[ \t]+#+[ \t]*)?$");
    private static readonly Regex ListMarkup = new(@"^(?<indent>[ \t]*)(?<marker>[-+*]|[0-9]{1,9}[.)])[ \t]+(?<text>.*)$");
    private static readonly Regex FenceMarkup = new(@"^[ ]{0,3}(?<marker>\x60{3,}|~{3,})[ \t]*(?<language>.*)$");

    private void RenderAnswerBody(Panel answer, ChatTurn turn, bool streaming)
    {
        var lines = turn.Answer.ReplaceLineEndings("\n").Split('\n');
        var prose = new List<string>();
        void FlushProse()
        {
            if (prose.Any(line => !string.IsNullOrWhiteSpace(line)))
            {
                var doc = AnswerDocument();
                AddProse(doc, turn, prose);
                answer.Children.Add(AnswerTextBox(doc, string.Join("\n", prose).Trim()));
            }
            prose.Clear();
        }

        for (int index = 0; index < lines.Length; index++)
        {
            var fence = FenceMarkup.Match(lines[index]);
            if (fence.Success)
            {
                var marker = fence.Groups["marker"].Value;
                var language = fence.Groups["language"].Value.Trim();
                int end = index + 1;
                for (; end < lines.Length; end++)
                {
                    var close = FenceMarkup.Match(lines[end]);
                    if (close.Success && close.Groups["language"].Value.Length == 0
                        && close.Groups["marker"].Value.StartsWith(marker, StringComparison.Ordinal))
                        break;
                }
                if (end == lines.Length && !streaming)
                {
                    prose.AddRange(lines[index..]);
                    break;
                }
                FlushProse();
                var code = string.Join("\n", lines[(index + 1)..end]);
                bool explicitCard = language.Equals("pix-view", StringComparison.OrdinalIgnoreCase);
                if (!(explicitCard || language.Length == 0 || language.Equals("json", StringComparison.OrdinalIgnoreCase))
                    || !AddVisual(answer, turn, code, explicitCard, streaming))
                    answer.Children.Add(CodeBlock(code));
                index = end;
                continue;
            }

            if (lines[index].TrimStart().StartsWith('{'))
            {
                int end = index;
                // A standalone pretty-printed object can span several lines.
                if (lines[index].Trim() == "{")
                {
                    int indent = lines[index].IndexOf('{');
                    int limit = Math.Min(lines.Length, index + 100);
                    for (int next = index + 1; next < limit; next++)
                    {
                        if (lines[next].Trim() == "}" && lines[next].IndexOf('}') == indent)
                        {
                            end = next;
                            break;
                        }
                    }
                }
                var json = string.Join("\n", lines[index..(end + 1)]);
                if (ParseObject(json) is { } card)
                {
                    FlushProse();
                    answer.Children.Add(ResolveVisual(turn, card, streaming) ?? CodeBlock(json));
                    index = end;
                    continue;
                }
            }
            prose.Add(lines[index]);
        }
        FlushProse();
    }

    private static FlowDocument AnswerDocument() => new()
    {
        PagePadding = new Thickness(0),
        FontSize = 13,
        LineHeight = 20,
    };

    private RichTextBox AnswerTextBox(FlowDocument doc, string source)
    {
        var tb = new RichTextBox(doc)
        {
            IsReadOnly = true,
            IsDocumentEnabled = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Margin = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        tb.SetResourceReference(Control.ForegroundProperty, "ChatText");
        tb.SetResourceReference(RichTextBox.SelectionBrushProperty, "ChatAccent");
        var menu = new ContextMenu();
        menu.Items.Add(MenuAction("复制", () =>
            Guard(() => Clipboard.SetText(tb.Selection.IsEmpty ? source : tb.Selection.Text))));
        var quote = MenuAction("将选中文字加入下一条消息", () =>
            Guard(() => AddFile("引用回复.txt", Encoding.UTF8.GetBytes(tb.Selection.Text), "text/plain")));
        menu.Items.Add(quote);
        var study = new MenuItem { Header = "选中文字加入专题笔记" };
        menu.Opened += (_, _) =>
        {
            quote.IsEnabled = study.IsEnabled = !tb.Selection.IsEmpty;
            study.Items.Clear();
            study.Items.Add(new MenuItem { Header = "正在读取…", IsEnabled = false });
        };
        study.SubmenuOpened += async (_, e) =>
        {
            if (e.OriginalSource != study || tb.Selection.IsEmpty) return;
            try
            {
                var nav = pix.Navigation;
                string text = tb.Selection.Text.Trim();
                var book = await nav.StudyAsync(lifetime.Token);
                if (!study.IsSubmenuOpen || !nav.CurrentStudy(book)) return;
                study.Items.Clear();
                foreach (var topic in book.Data.Topics)
                    study.Items.Add(MenuAction(topic.Name, () => Guard(() =>
                    {
                        if (!nav.CurrentStudy(book)) return;
                        nav.Flow.AddStudyCandidate(book, topic.Name, text);
                        status.Text = $"已加入「{topic.Name}」笔记 · 待核实";
                    })));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        menu.Items.Add(study);
        tb.ContextMenu = menu;
        return tb;
    }

    private Border CodeBlock(string code)
    {
        var doc = AnswerDocument();
        doc.FontFamily = CodeFont;
        doc.FontSize = 12;
        doc.Blocks.Add(new Paragraph(new Run(code)) { Margin = new Thickness(0) });
        var border = Surface(AnswerTextBox(doc, code));
        border.Margin = new Thickness(0, 0, 0, 9);
        border.Padding = new Thickness(9, 6, 9, 6);
        return border;
    }

    private void AddProse(FlowDocument doc, ChatTurn turn, List<string> lines)
    {
        Paragraph? paragraph = null;
        var lists = new Stack<(int indent, bool ordered, List list)>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                paragraph = null;
                continue;
            }
            var heading = HeadingMarkup.Match(line);
            if (heading.Success)
            {
                lists.Clear();
                paragraph = null;
                var title = new Paragraph
                {
                    Margin = new Thickness(0, doc.Blocks.Count == 0 ? 0 : 5, 0, 5),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = heading.Groups["level"].Length <= 2 ? 17 : 14,
                    LineHeight = 23,
                };
                AddInlines(title.Inlines, turn, heading.Groups["text"].Value);
                doc.Blocks.Add(title);
                continue;
            }
            var item = ListMarkup.Match(line);
            if (item.Success)
            {
                int indent = item.Groups["indent"].Value.Replace("\t", "    ").Length;
                var marker = item.Groups["marker"].Value;
                bool ordered = char.IsDigit(marker[0]);
                while (lists.TryPeek(out var previous)
                    && (previous.indent > indent || previous.indent == indent && previous.ordered != ordered))
                    lists.Pop();
                if (!lists.TryPeek(out var current) || current.indent != indent)
                {
                    var list = new List
                    {
                        MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        StartIndex = ordered ? Math.Max(1, int.Parse(marker[..^1])) : 1,
                        Margin = new Thickness(0, 0, 0, lists.Count == 0 ? 7 : 2),
                        Padding = new Thickness(ordered ? 25 : 17, 0, 0, 0),
                    };
                    if (lists.TryPeek(out var parent))
                        parent.list.ListItems.LastListItem.Blocks.Add(list);
                    else
                        doc.Blocks.Add(list);
                    current = (indent, ordered, list);
                    lists.Push(current);
                }
                paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
                AddInlines(paragraph.Inlines, turn, item.Groups["text"].Value);
                current.list.ListItems.Add(new ListItem(paragraph));
                continue;
            }

            if (lists.TryPeek(out var active) && line.Length - line.TrimStart().Length <= active.indent)
            {
                lists.Clear();
                paragraph = null;
            }
            if (paragraph == null)
            {
                paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                if (lists.TryPeek(out active))
                    active.list.ListItems.LastListItem.Blocks.Add(paragraph);
                else
                    doc.Blocks.Add(paragraph);
            }
            else
                paragraph.Inlines.Add(new LineBreak());
            AddInlines(paragraph.Inlines, turn, line.TrimStart());
        }
    }

    private void AddInlines(InlineCollection inlines, ChatTurn turn, string text)
    {
        Hyperlink Link(string label, Action click)
        {
            var link = new Hyperlink(new Run(label));
            link.SetResourceReference(TextElement.ForegroundProperty, "ChatLink");
            link.Click += (_, _) => click();
            return link;
        }
        int offset = 0;
        foreach (Match match in InlineMarkup.Matches(text))
        {
            if (offset < match.Index)
                inlines.Add(new Run(text[offset..match.Index]));
            Inline inline;
            if (match.Groups["bold"].Success)
            {
                var bold = new Bold();
                AddInlines(bold.Inlines, turn, match.Groups["bold"].Value);
                inline = bold;
            }
            else if (match.Groups["inline"].Success)
            {
                var code = new Run(match.Groups["inline"].Value) { FontFamily = CodeFont };
                code.SetResourceReference(TextElement.BackgroundProperty, "ChatBubble");
                inline = code;
            }
            else if (match.Groups["texture"].Success && turn.Target.Texture != null)
                inline = Link("当前纹理", () => Jump(turn.Target, true));
            else if (uint.TryParse(match.Groups["id"].Value, out var id) && EventSource(turn, id) is { } source)
                inline = Link($"Global ID {id}", () => Jump(source.Target with { Event = id, Texture = null }, false));
            else if (ulong.TryParse(match.Groups["resource"].Value, out var rid) && TextureTarget(turn, rid) is { } target)
                inline = Link($"纹理 #{rid}", () => Jump(target, true));
            else
                inline = new Run(match.Value);
            inlines.Add(inline);
            offset = match.Index + match.Length;
        }
        if (offset < text.Length)
            inlines.Add(new Run(text[offset..]));
    }

    private ChatTurn? EventSource(ChatTurn t, uint id) =>
        KnownEvent(t, id)
            ? t
            : thread
                ?.Turns.TakeWhile(prev => prev != t)
                .LastOrDefault(prev => KnownEvent(prev, id));

    private static ChatTarget? TextureTarget(ChatTurn t, ulong id)
    {
        if (t.Target.Texture?.Resource == id)
            return t.Target;
        foreach (var (eventId, proofs) in t.Proofs.OrderByDescending(pair => pair.Key == t.Target.Event))
        {
            var match = proofs.Where(p => p.Kind == "Texture" && p.Resource == id).Take(2).ToArray();
            if (match.Length == 1)
                return t.Target with { Event = eventId, Texture = new(id, match[0].Slot, match[0].Name, match[0].Format),
                    Mip = 0, Slice = 0, Depth = 0, Sample = 0 };
        }
        if (ParseObject(t.Evidence)?["bindings"] is not JsonArray bindings)
            return null;
        var matches = bindings
            .OfType<JsonObject>()
            .Where(b =>
                b["resource"] is JsonValue resource && resource.TryGetValue<ulong>(out var resourceId) && resourceId == id
                && b["binding"] is JsonObject binding && CardString(binding, "Kind") == "Texture"
            )
            .ToArray();
        if (matches.Length != 1)
            return null;
        var entry = matches[0];
        var texture = (JsonObject)entry["binding"]!;
        return t.Target with
        {
            Texture = new(
                id,
                CardString(texture, "Slot") ?? "",
                CardString(entry, "name") ?? "",
                CardString(texture, "Format") ?? ""
            ),
            Mip = 0,
            Slice = 0,
            Depth = 0,
            Sample = 0,
        };
    }

    private void AddAnswerReferences(Panel refs, ChatTurn t)
    {
        foreach (
            var m in Regex
                .Matches(t.Answer, @"(?:Global\s*ID|\bGID|事件)\s*#?\s*(\d+)")
                .Cast<Match>()
                .DistinctBy(m => m.Groups[1].Value)
                .Take(24)
        )
        {
            if (!uint.TryParse(m.Groups[1].Value, out var id))
                continue;
            var source = EventSource(t, id);
            if (source != null)
                refs.Children.Add(
                    Chip($"事件 {id}", "查看引用事件", () =>
                        Jump(source.Target with { Event = id, Texture = null }, false)
                    )
                );
        }
        if (t.Answer.Contains("[当前纹理]") && t.Target.Texture != null)
            refs.Children.Add(Chip("当前纹理", "返回引用的子资源", () => Jump(t.Target, true)));
        if (t.Answer.Length > 0)
            foreach (var (eventId, proof) in t.Proofs.SelectMany(pair => pair.Value.Where(p => p.Kind == "Shader")
                .Select(p => (pair.Key, p))).Take(12))
                ShaderLink(refs, t.Target with { Event = eventId }, proof.Resource, proof.Stage);
        if (
            t.Answer.Length > 0
            && (
                t.Answer.Contains("Shader", StringComparison.OrdinalIgnoreCase)
                || t.Answer.Contains("着色器")
                || t.Question.Contains("Shader", StringComparison.OrdinalIgnoreCase)
            )
            && ParseObject(t.Evidence)?["bindings"] is JsonArray bindings
        )
        {
            foreach (var binding in bindings.OfType<JsonObject>())
            {
                if (binding["binding"] is not JsonObject resourceBinding
                    || resourceBinding["Position"] is not JsonObject position
                    || CardString(position, "Binding") != "PIX_BINDING_SHADER"
                    || binding["resource"] is not JsonValue value || !value.TryGetValue<ulong>(out var id))
                    continue;
                var stage = CardString(position, "Stage") ?? "";
                if (t.Target.Event is not uint current || !t.Proofs.TryGetValue(current, out var proofs)
                    || !proofs.Any(p => p.Kind == "Shader" && p.Resource == id && p.Stage == stage))
                    ShaderLink(refs, t.Target, id, stage);
            }
        }
    }

    private void ShaderLink(Panel refs, ChatTarget target, ulong resource, string stage)
    {
        refs.Children.Add(Chip($"{stage.Replace("PIX_STAGE_", "")} Shader #{resource} · {target.Event}", "打开捕获中的 Shader 资源", async () =>
        {
            try { await pix.OpenShader(target, resource, stage, lifetime.Token); }
            catch (Exception e) { if (!closing) status.Text = e.Message; }
        }));
        refs.Children.Add(Chip("打开着色器工作区", $"编辑或分析 {stage} · Global ID {target.Event}", async () =>
        {
            try { await pix.OpenShaderWorkspaceReference(target, resource, stage, lifetime.Token); }
            catch (Exception e) { if (!closing) status.Text = e.Message; }
        }));
    }

    private static bool KnownEvent(ChatTurn t, uint id)
    {
        if (id == t.Target.Event || id == t.Target.TreeEvent || t.Proofs.ContainsKey(id) || t.ProvenEvents.Contains(id))
            return true;
        return ParseObject(t.Evidence)?["resourceHistory"] is JsonArray uses
            && uses.OfType<JsonObject>().Any(use => use["global"] is JsonValue value
                && value.TryGetValue<uint>(out var global) && global == id);
    }

    private static JsonObject? ParseObject(string text)
    {
        if (!text.TrimStart().StartsWith('{'))
            return null;
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool AddVisual(Panel answer, ChatTurn turn, string code, bool explicitCard, bool streaming)
    {
        var card = ParseObject(code);
        var visual = card == null ? null : ResolveVisual(turn, card, streaming);
        if (visual == null && explicitCard)
        {
            var hint = Caption(streaming ? "完成后显示取证卡片…" : "无法显示取证卡片，内容无效或附件不可用。");
            hint.TextTrimming = TextTrimming.None;
            hint.TextWrapping = TextWrapping.Wrap;
            var placeholder = ViewCard(hint);
            if (!streaming && code.Length > 0)
            {
                placeholder.ContextMenu = new ContextMenu();
                placeholder.ContextMenu.Items.Add(MenuAction("复制卡片原始内容", () =>
                    Guard(() => Clipboard.SetText(code))));
            }
            visual = placeholder;
        }
        if (visual == null)
            return false;
        answer.Children.Add(visual);
        return true;
    }

    private static string? CardString(JsonObject card, string key) =>
        card[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private FrameworkElement? ResolveVisual(ChatTurn turn, JsonObject card, bool streaming)
    {
        var kind = CardString(card, "type");
        var image = CardString(card, "image");
        var before = CardString(card, "before");
        var after = CardString(card, "after");
        var nodes = card["nodes"] as JsonArray;
        var imageFile = FindImage(image);
        var beforeFile = FindImage(before);
        var afterFile = FindImage(after);
        bool usable = kind switch
        {
            "image" => imageFile != null,
            "compare" => beforeFile != null && afterFile != null,
            "diagram" => nodes?.Count > 0 && nodes.All(node => node is JsonObject item
                && !string.IsNullOrWhiteSpace(CardString(item, "label"))),
            _ => false,
        };
        if (!usable)
            return null;
        if (streaming)
            return ViewCard(Caption("完成后显示取证卡片…"));

        try
        {
            FrameworkElement content = kind switch
            {
                "image" => new Image
                {
                    Source = ChatAnnotation.Decode(ImageData(imageFile!, image!)),
                    Stretch = Stretch.Uniform,
                    ToolTip = imageFile!.Name,
                    MaxHeight = 360,
                },
                "compare" => Compare(ImageData(beforeFile!, before!), ImageData(afterFile!, after!)),
                _ => Diagram(turn, nodes!),
            };
            if (kind == "compare")
                content.MaxHeight = 400;
            return ViewCard(content);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }

        ChatFile? FindImage(string? id) => id == null ? null : turn.Files.Concat(turn.ToolFiles)
            .FirstOrDefault(file => file.IsImage && (file.Id == id || file.Id + "-src" == id && file.Original != null));

        byte[] ImageData(ChatFile file, string id) => store!.Read(id == file.Id ? file.Blob : file.Original!);
    }

    private StackPanel Diagram(ChatTurn turn, JsonArray nodes)
    {
        var flow = new StackPanel();
        foreach (var node in nodes.OfType<JsonObject>().Take(20))
        {
            if (flow.Children.Count > 0)
                flow.Children.Add(Caption("↓"));
            string label = CardString(node, "label")!;
            if (uint.TryParse(node["event"]?.ToString(), out uint id) && EventSource(turn, id) is { } source)
            {
                var step = Chip(label, "定位事件 " + id, () => Jump(source.Target with { Event = id, Texture = null }, false));
                step.HorizontalAlignment = HorizontalAlignment.Left;
                flow.Children.Add(step);
            }
            else
                flow.Children.Add(Line(label));
        }
        return flow;
    }

    private static Border ViewCard(FrameworkElement content)
    {
        var card = Surface(content);
        card.Margin = new Thickness(0, 1, 0, 9);
        card.Padding = new Thickness(8);
        return card;
    }
}
