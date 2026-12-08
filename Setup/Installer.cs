using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Xml.Linq;
using Microsoft.Win32;

namespace FrameWorkbench.Setup;

internal sealed class Installer
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PixFrameWorkbench");
    private const string SetupRegistry = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string MicrosoftDownloadHost = "download.microsoft.com";

    private readonly XElement manifest;
    private readonly (string Name, string Hash)[] sourceFiles;
    private readonly string installed;

    public Installer()
    {
        using var input = Resource("Release.xml");
        manifest = XElement.Load(input);
        sourceFiles = manifest.Elements("File").Select(entry => ((string)entry.Attribute("Name")!, (string)entry.Attribute("SHA256")!)).ToArray();
        installed = Path.Combine(Root, "releases", Version);
    }

    public string Version => (string)manifest.Attribute("Version")!;
    public string PixVersion => (string)manifest.Attribute("PixVersion")!;
    public string LogPath => Path.Combine(Root, "install.log");
    private string Launcher => Path.Combine(installed, "WinPix.exe");

    public bool IsInstalled()
    {
        var marker = Path.Combine(installed, "workbench-release.txt");
        return File.Exists(Launcher) && File.Exists(marker) && File.ReadAllText(marker) == Version &&
               File.Exists(Path.Combine(installed, "WinPix.dll")) &&
               File.Exists(Path.Combine(installed, "Microsoft.PIX.UI.dll")) &&
               File.Exists(Path.Combine(installed, "FrameWorkbench.UI.dll"));
    }

    public string? FindSource()
    {
        var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft PIX", PixVersion);
        var candidates = new[] { defaultPath }
            .Concat(RegisteredPix().Select(record => record.Path).Where(path => !string.IsNullOrWhiteSpace(path)).OfType<string>());
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(Path.Combine(candidate, "version.xml"))) continue;
            try
            {
                Validate(candidate);
                return candidate;
            }
            catch (Exception error) when (error is InvalidDataException || error is IOException || error is UnauthorizedAccessException || error is System.Xml.XmlException)
            {
                Log(candidate + ": " + error.Message);
            }
        }
        return null;
    }

    public bool HasOtherPixVersions() => RegisteredPix().Any(record =>
        !record.Name.Contains("(" + PixVersion + ")") && !(record.Version?.StartsWith(PixVersion + ".", StringComparison.Ordinal) ?? false));

    private static IEnumerable<(string Name, string? Version, string? Path)> RegisteredPix()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var records = hklm.OpenSubKey(SetupRegistry);
            if (records == null) continue;
            foreach (string key in records.GetSubKeyNames())
            {
                using var record = records.OpenSubKey(key);
                if (record?.GetValue("DisplayName") is string name &&
                    name.StartsWith("Microsoft PIX", StringComparison.OrdinalIgnoreCase))
                    yield return (name, record.GetValue("DisplayVersion") as string, record.GetValue("InstallLocation") as string);
            }
        }
    }

    public async Task<string> DownloadOfficial(IProgress<string> report, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Root);
        var file = Path.Combine(Root, "official-pix-" + Guid.NewGuid().ToString("N") + ".exe");
        var uri = new Uri((string)manifest.Attribute("Installer")!);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != MicrosoftDownloadHost)
            throw new InvalidDataException("The official installer must come from download.microsoft.com over HTTPS.");
        try
        {
            using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }))
            using (var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long? length = response.Content.Headers.ContentLength;
                using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                var buffer = new byte[65536];
                int size;
                long total = 0;
                long announced = -1;
                while ((size = await input.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) != 0)
                {
                    await output.WriteAsync(buffer, 0, size, cancellation).ConfigureAwait(false);
                    total += size;
                    if (announced != total / 1048576)
                    {
                        announced = total / 1048576;
                        report.Report(SetupWindow.T("下载官方 PIX · ", "Downloading official PIX · ") +
                            announced + (length.HasValue ? " / " + (length.Value / 1048576) + " MB" : " MB"));
                    }
                }
            }
            cancellation.ThrowIfCancellationRequested();
            report.Report(SetupWindow.T("正在验证微软数字签名…", "Verifying the Microsoft digital signature…"));
            await Task.Run(() => VerifyMicrosoftSignature(file), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return file;
        }
        catch
        {
            TryDeleteFile(file);
            throw;
        }
    }

    private void VerifyMicrosoftSignature(string file)
    {
        const string script = "$s=Get-AuthenticodeSignature -LiteralPath $env:PIX_WORKBENCH_DOWNLOAD; " +
            "if ($s.Status -eq 'Valid' -and $s.SignerCertificate.GetNameInfo(" +
            "[System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName,$false) -eq 'Microsoft Corporation') {exit 0}; " +
            "Write-Output $s.Status; exit 1";
        string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = Command(powershell, "-NoLogo -NoProfile -NonInteractive -Command " + Quote(script));
        start.EnvironmentVariables["PIX_WORKBENCH_DOWNLOAD"] = file;
        if (Run(start, "Microsoft signature verification") != 0)
            throw new InvalidDataException("The official download did not pass Microsoft Authenticode verification.");
    }

    public string RunOfficial(string file)
    {
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }) ??
                throw new IOException("Could not start the Microsoft installer.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Windows cancelled the Microsoft installer.", error);
        }
        using (process)
        {
            process.WaitForExit();
            if (process.ExitCode == 1602 || process.ExitCode == 1223 || process.ExitCode == unchecked((int)0x80070642))
                throw new OperationCanceledException("The Microsoft installer was cancelled.");
            if (process.ExitCode == 3010 || process.ExitCode == 1641)
                throw new IOException("Microsoft setup requests a Windows restart. Restart Windows and open this setup again.");
            if (process.ExitCode != 0)
                throw new IOException($"Microsoft setup exited with code {process.ExitCode} (0x{process.ExitCode:X8}).");
        }
        return FindSource() ?? throw new IOException("The Microsoft installer finished without a verified PIX " + PixVersion + " installation. Choose its folder or retry.");
    }

    public void Install(string source, IProgress<string> report)
    {
        if (IsInstalled()) return;
        if (Directory.Exists(installed))
            throw new IOException("An incomplete workbench folder already exists. Move it aside and retry: " + installed);

        report.Report(SetupWindow.T("正在校验官方 PIX 文件…", "Checking the official PIX files…"));
        Validate(source);
        var dotnet = FindDotnet();
        Directory.CreateDirectory(Root);
        var stage = Path.Combine(Root, "install-" + Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(stage, "tools");
        var copy = Path.Combine(stage, "pix");
        if (stage.StartsWith(Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the actual folder containing WinPix.exe, away from the workbench installation root.");

        Directory.CreateDirectory(payload);
        try
        {
            report.Report(SetupWindow.T("正在复制 PIX 到工作台目录…", "Copying PIX into the workbench folder…"));
            var robocopy = Path.Combine(Environment.SystemDirectory, "robocopy.exe");
            if (Run(Command(robocopy, Quote(source) + " " + Quote(copy) +
                " /E /XJ /COPY:DAT /DCOPY:DAT /R:1 /W:1 /NFL /NDL /NJH /NP /XD " +
                Quote("PIX on WindowsState") + " /XF *.wpix *.wpix.tmp *.bak"), "Copy PIX") >= 8)
                throw new IOException("PIX files could not be copied. Check free space and access to the two folders.");
            Validate(copy);

            report.Report(SetupWindow.T("正在应用汉化和工作台补丁…", "Applying the localization and workbench patches…"));
            using (var archive = new ZipArchive(Resource("WorkbenchPayload.zip"), ZipArchiveMode.Read))
                archive.ExtractToDirectory(payload);
            RunPatch(dotnet, Path.Combine(payload, @"localizer\PixLocalization.dll"),
                "apply " + Quote(source) + " " + Quote(Path.Combine(payload, "catalog.json")) + " " + Quote(copy));
            RunPatch(dotnet, Path.Combine(payload, @"patcher\FrameWorkbench.Patcher.dll"),
                Quote(copy) + " " + Quote(Path.Combine(payload, "FrameWorkbench.UI.dll")));
            Directory.CreateDirectory(Path.Combine(copy, "Licenses", "FrameWorkbench"));
            foreach (string notice in Directory.EnumerateFiles(Path.Combine(payload, "licenses")))
                File.Copy(notice, Path.Combine(copy, "Licenses", "FrameWorkbench", Path.GetFileName(notice)));
            File.WriteAllText(Path.Combine(copy, "workbench-release.txt"), Version);
            Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
            Directory.Move(copy, installed);
            Log("Installed to " + installed);
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (IOException error) { Log(error.Message); }
            catch (UnauthorizedAccessException error) { Log(error.Message); }
        }
    }

    public void Launch(string? capture)
    {
        FindDotnet();
        if (!IsInstalled()) throw new IOException("The workbench installation is incomplete: " + installed);
        Process.Start(new ProcessStartInfo(Launcher)
        {
            Arguments = capture == null ? "" : Quote(capture),
            WorkingDirectory = installed,
            UseShellExecute = true
        })?.Dispose();
    }

    private void Validate(string source)
    {
        var version = XElement.Load(Path.Combine(source, "version.xml"));
        if ((string?)version.Element("Version") != PixVersion || (string?)version.Element("Build") != (string?)manifest.Attribute("PixBuild"))
            throw new InvalidDataException("This release requires the official PIX " + PixVersion + " x64 build.");
        foreach (var (name, expected) in sourceFiles)
        {
            using var input = File.OpenRead(Path.Combine(source, name));
            using var sha = SHA256.Create();
            var actual = BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected SHA-256 for " + name + ". Choose the matching official PIX installation.");
        }
    }

    private static string FindDotnet()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        string exe = Path.Combine(root, "dotnet.exe");
        if (File.Exists(exe) && new[] { "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App" }.All(framework =>
        {
            string path = Path.Combine(root, "shared", framework);
            return Directory.Exists(path) && Directory.EnumerateDirectories(path, "10.*").Any(version =>
                System.Version.TryParse(Path.GetFileName(version), out var parsed) && parsed.Major == 10);
        }))
            return exe;
        throw new IOException("Install the x64 .NET 10 Desktop Runtime using the official PIX installer, then try again.");
    }

    private void RunPatch(string dotnet, string tool, string arguments)
    {
        if (Run(Command(dotnet, Quote(tool) + " " + arguments), Path.GetFileName(tool)) != 0)
            throw new IOException("The workbench patch could not be applied. Detailed output is in " + LogPath);
    }

    private int Run(ProcessStartInfo start, string title)
    {
        Log(title);
        using var process = Process.Start(start) ?? throw new IOException("Could not start " + title);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Log(output.GetAwaiter().GetResult());
        Log(errors.GetAwaiter().GetResult());
        Log($"Exit code: {process.ExitCode}");
        return process.ExitCode;
    }

    public void Log(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        try
        {
            Directory.CreateDirectory(Root);
            File.AppendAllText(LogPath, DateTimeOffset.Now.ToString("O") + " " + message + Environment.NewLine);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void TryDeleteFile(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static ProcessStartInfo Command(string filename, string args) => new(filename, args)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
    };

    private static Stream Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ??
        throw new InvalidDataException("Setup is missing " + name);

    private static string Quote(string value) => "\"" + value.TrimEnd('\\') + "\"";
}
