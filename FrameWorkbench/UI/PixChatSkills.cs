using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed record PixChatSkill(string Id, string Title, string[]? ExternalReferences = null)
{
    private static readonly Dictionary<string, string> Resources = typeof(PixChatSkill).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith("PixSkills/", StringComparison.Ordinal))
        .ToDictionary(name => name.Replace('\\', '/'), StringComparer.Ordinal);

    internal string Instructions => Read("SKILL.md");

    internal string[] References
    {
        get
        {
            if (ExternalReferences != null) return ExternalReferences;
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

    internal static IEnumerable<PixChatSkill> Available(PixProfile profile)
    {
        foreach (var skill in All)
            if (profile is PixProfile.Full or PixProfile.Legacy ||
                skill.Id is not ("restore-unreal" or "project-assets" or "shader-workspace"))
                yield return skill;
        if (profile is PixProfile.Legacy or PixProfile.Live || ResearchHost.Configured() is not { } host)
            yield break;
        var root = new DirectoryInfo(Path.Combine(host.Workspace, ".agents", "skills"));
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) yield break;
        DirectoryInfo[] folders;
        try { folders = root.GetDirectories("re9-*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var folder in folders.OrderBy(x => x.Name, StringComparer.Ordinal))
            if (ReadManifest(folder) is { } skill) yield return skill;
    }

    private static PixChatSkill? ReadManifest(DirectoryInfo folder)
    {
        try
        {
            var file = new FileInfo(Path.Combine(folder.FullName, "SKILL.md"));
            if (!file.Exists || file.Length > 96 * 1024 || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || !Regex.IsMatch(folder.Name, @"^re9-[a-z0-9-]{1,60}$"))
                return null;
            var rows = File.ReadLines(file.FullName).Take(4).ToArray();
            if (rows.Length != 4 || rows[0] != "---" || rows[1] != "name: " + folder.Name ||
                !rows[3].StartsWith("metadata: ", StringComparison.Ordinal)) return null;
            var header = JsonNode.Parse(rows[3][10..])?["pix"];
            if (header?["risk"]?.ToString() != "read-only" || header["schema"]?.ToString() != "1" ||
                header["compatibility"]?.ToString() != "PIX 2611.19 / D3D12" ||
                header["title"]?.ToString() is not { Length: > 0 and <= 64 } title) return null;
            var pages = new DirectoryInfo(Path.Combine(folder.FullName, "references"));
            return new(folder.Name, title, !pages.Exists || pages.Attributes.HasFlag(FileAttributes.ReparsePoint) ? [] :
                pages.GetFiles("*.md").Select(x => Path.GetFileNameWithoutExtension(x.Name)).Order(StringComparer.Ordinal).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return null; }
    }

    internal static object Catalog(PixProfile profile = PixProfile.Legacy) =>
        Available(profile).Select(skill => new { id = skill.Id, title = skill.Title, references = skill.References });

    internal static object WorkerScope(PixProfile profile) =>
        new { allowedSkillIds = Available(profile).Select(skill => skill.Id).ToArray() };

    internal static IEnumerable<PixChatSkill> Selected(string question, PixProfile profile = PixProfile.Legacy) =>
        Available(profile).Where(skill => Regex.IsMatch(question,
            $@"(?<![\w@])@(?:{Regex.Escape(skill.Title)}|{Regex.Escape(skill.Id)})(?![\w-])"));
}
