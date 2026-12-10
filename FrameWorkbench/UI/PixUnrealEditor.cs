using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace FrameWorkbench;

internal sealed record PixUnrealEditor(string ProjectFile, string Association, string Executable, string Version,
    string[] Plugins, string? ConfiguredRhi)
{
    internal static PixUnrealEditor Resolve(PixProject project)
    {
        string descriptor = project.UnrealDescriptor();
        var projectInfo = ReadObject(descriptor);
        string association = projectInfo["EngineAssociation"]?.GetValue<string>() ?? "";
        string? executable = project.EditorExecutable;
        if (executable == null)
        {
            string? engine = Installations().FirstOrDefault(install =>
                install.Association.Equals(association, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(EditorBinary(install.Root))).Root;
            if (engine == null)
                throw new InvalidOperationException("找不到与 .uproject 关联的 Unreal Editor。请在 PIX 设置中指定 UnrealEditor-Cmd.exe。");
            executable = EditorBinary(engine);
        }

        executable = Path.GetFullPath(executable);
        if (!Path.GetFileName(executable).Equals("UnrealEditor-Cmd.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
            throw new ArgumentException("请选择已安装的 UnrealEditor-Cmd.exe。");
        string engineDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..", ".."));
        string engineVersionPath = Path.Combine(engineDirectory, "Build", "Build.version");
        var build = ReadObject(engineVersionPath);
        int major = build["MajorVersion"]!.GetValue<int>(), minor = build["MinorVersion"]!.GetValue<int>();
        string version = $"{major}.{minor}.{build["PatchVersion"]!.GetValue<int>()}";
        if (major != 5 || minor is not (6 or 8))
            throw new InvalidOperationException($"当前还原适配面向 UE 5.6 和 5.8，选定编辑器为 {version}。");
        if (System.Version.TryParse(association, out var associated) && (associated.Major != major || associated.Minor != minor))
            throw new InvalidOperationException("Unreal Editor 版本与工程关联不一致。");
        if (project.EditorExecutable != null && Guid.TryParse(association, out _) &&
            Installations().FirstOrDefault(install => install.Association.Equals(association, StringComparison.OrdinalIgnoreCase)).Root is { } registered &&
            !Path.GetFullPath(EditorBinary(registered)).Equals(executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("指定的 Editor 与工程注册的自定义构建不一致。");

        var plugins = new[]
        {
            ("PythonScriptPlugin", "Experimental/PythonScriptPlugin/PythonScriptPlugin.uplugin"),
            ("EditorScriptingUtilities", "Editor/EditorScriptingUtilities/EditorScriptingUtilities.uplugin"),
            ("Interchange", "Interchange/Runtime/Interchange.uplugin"),
            ("InterchangeEditor", "Interchange/Editor/InterchangeEditor.uplugin"),
        }.Where(entry => File.Exists(Path.Combine(engineDirectory, "Plugins", entry.Item2)))
            .Select(entry => entry.Item1).ToArray();
        string config = Path.Combine(project.Root, "Config", "DefaultEngine.ini");
        string? rhi = File.Exists(config) ? File.ReadLines(config)
            .Where(line => line.TrimStart().StartsWith("DefaultGraphicsRHI=", StringComparison.OrdinalIgnoreCase))
            .Select(line => line.Split('=', 2)[1].Trim()).LastOrDefault() : null;
        return new(descriptor, association, executable, version, plugins, rhi);
    }

    internal bool BatchAvailable => Plugins.Length == 4;

    internal static string[] WindowsArguments(string command)
    {
        nint arguments = CommandLineToArgvW("pix " + command, out int count);
        if (arguments == 0)
            throw new ArgumentException("无法解析 Windows 命令参数。");
        try
        {
            var result = new string[Math.Max(0, count - 1)];
            for (int i = 1; i < count; i++)
                result[i - 1] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(arguments, i * IntPtr.Size))!;
            return result;
        }
        finally { LocalFree(arguments); }
    }

    internal async Task RequireProjectClosed(CancellationToken token)
    {
        using var query = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            },
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "[Console]::OutputEncoding = [Text.Encoding]::UTF8; Get-CimInstance Win32_Process -ErrorAction Stop -Filter \"Name='UnrealEditor.exe' OR Name='UnrealEditor-Cmd.exe'\" | ForEach-Object { $_.CommandLine }" })
            query.StartInfo.ArgumentList.Add(argument);
        query.Start();
        try
        {
            var output = query.StandardOutput.ReadToEndAsync(token);
            var errors = query.StandardError.ReadToEndAsync(token);
            await query.WaitForExitAsync(token).ConfigureAwait(false);
            if (query.ExitCode != 0)
                throw new IOException("无法检查目标 Unreal 工程是否已打开。");
            foreach (string command in (await output.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string candidate in WindowsArguments(command.TrimEnd('\r')).Where(value =>
                    value.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)))
                {
                    bool same = Path.IsPathFullyQualified(candidate)
                        ? Path.GetFullPath(candidate).Equals(ProjectFile, StringComparison.OrdinalIgnoreCase)
                        : Path.GetFileName(candidate).Equals(Path.GetFileName(ProjectFile), StringComparison.OrdinalIgnoreCase);
                    if (same) throw new InvalidOperationException("目标 UE 工程已在编辑器中打开。请保存后关闭该工程，再提交批处理。");
                }
            }
            await errors.ConfigureAwait(false);
        }
        finally { if (!query.HasExited) query.Kill(entireProcessTree: true); }
    }

    private static string EditorBinary(string root) => Path.Combine(root, "Engine", "Binaries", "Win64", "UnrealEditor-Cmd.exe");

    private static IEnumerable<(string Association, string Root)> Installations()
    {
        using var custom = Registry.CurrentUser.OpenSubKey(@"Software\Epic Games\Unreal Engine\Builds");
        if (custom != null)
            foreach (string name in custom.GetValueNames())
                if (custom.GetValue(name) is string root)
                    yield return (name, root);

        string installations = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
        if (File.Exists(installations) && ReadObject(installations)["InstallationList"] is JsonArray entries)
            foreach (var entry in entries.OfType<JsonObject>())
                if (entry["AppName"]?.GetValue<string>() is { } name && name.StartsWith("UE_", StringComparison.Ordinal) &&
                    entry["InstallLocation"]?.GetValue<string>() is { } root)
                    yield return (name[3..], root);

        foreach (string minor in new[] { "5.6", "5.8" })
        {
            yield return (minor, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Epic Games", "UE_" + minor));
            foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed))
                yield return (minor, Path.Combine(drive.RootDirectory.FullName, "UE_" + minor));
        }
    }

    private static JsonObject ReadObject(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 2 * 1024 * 1024)
            throw new IOException($"无法读取 {file.Name}。");
        try { return JsonNode.Parse(File.ReadAllText(path))!.AsObject(); }
        catch (System.Text.Json.JsonException ex) { throw new InvalidDataException($"{file.Name} JSON 无效。", ex); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int argc);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
