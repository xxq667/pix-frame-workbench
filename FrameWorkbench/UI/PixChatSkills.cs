using System.IO;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed record PixChatSkill(string Id, string Title)
{
    private static readonly Dictionary<string, string> Resources = typeof(PixChatSkill).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith("PixSkills/", StringComparison.Ordinal))
        .ToDictionary(name => name.Replace('\\', '/'), StringComparer.Ordinal);

    internal string Instructions => Read("SKILL.md");

    internal string[] References
    {
        get
        {
            string prefix = $"PixSkills/{Id}/references/";
            return Resources.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(name => Path.GetFileNameWithoutExtension(name)).Order(StringComparer.Ordinal).ToArray();
        }
    }

    internal string Reference(string id) => References.Contains(id, StringComparer.Ordinal)
        ? Read($"references/{id}.md")
        : throw new ArgumentException("此 PIX Skill 没有该参考页。");

    private string Read(string file)
    {
        var assembly = typeof(PixChatSkill).Assembly;
        string path = $"PixSkills/{Id}/{file}";
        if (!Resources.TryGetValue(path, out var name))
            throw new InvalidOperationException($"安装缺少 PIX Skill 文件 {path}。");
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal static class PixChatSkills
{
    internal static IReadOnlyList<PixChatSkill> All { get; } =
    [
        new("explain-event", "事件与整帧解释"),
        new("trace-resource", "资源追踪"),
        new("analyze-shader", "Shader 分析"),
        new("shader-workspace", "着色器工作区"),
        new("capture-evidence", "捕获取证"),
        new("export-resource", "资源导出"),
        new("project-assets", "工程资产索引"),
        new("restore-unreal", "UE 画面还原"),
    ];

    internal static object Catalog() => All.Select(skill => new { id = skill.Id, title = skill.Title, references = skill.References });

    internal static IEnumerable<PixChatSkill> Selected(string question) => All.Where(skill =>
        Regex.IsMatch(question, $@"(?<![\w@])@{Regex.Escape(skill.Title)}(?![\w-])"));
}
