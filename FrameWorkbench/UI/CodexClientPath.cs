using System.IO;

namespace FrameWorkbench;

internal static class CodexClientPath
{
    internal static string? FindCodex() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator)
        .Select(path => path.Trim().Trim('"'))
        .Where(Path.IsPathFullyQualified)
        .Select(path => Path.Combine(path, "codex.exe"))
        .FirstOrDefault(File.Exists) ?? DesktopCodex();

    // Explorer does not inherit the Codex desktop process PATH. Use the current user's registered package.
    private static string? DesktopCodex()
    {
        const string packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        try
        {
            using var registry = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(packages);
            if (registry == null) return null;
            var candidates = registry.GetSubKeyNames().Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
                n.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase)).OrderByDescending(n =>
                Version.TryParse(n.Split('_')[1], out var version) ? version : new Version());
            foreach (var name in candidates)
            {
                using var key = registry.OpenSubKey(name);
                if (key?.GetValue("PackageRootFolder") is not string folder) continue;
                var path = Path.Combine(folder, "app", "resources", "codex.exe");
                if (File.Exists(path)) return path;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        return null;
    }

}
