using System.IO;
using System.Text;
using System.Windows.Threading;

namespace FrameWorkbench;

internal sealed class PixShaderWatch : IDisposable
{
    private readonly FileSystemWatcher watcher;
    private readonly DispatcherTimer debounce;
    private readonly CancellationTokenSource stop = new();
    private readonly Func<string, CancellationToken, Task> compile;
    private readonly Action<string> failure;
    private string lastHash;
    private bool busy;
    private bool pending;
    private bool disposed;

    internal string Job { get; }
    internal string FilePath { get; }

    internal PixShaderWatch(PixExportReceipt draft, byte[] seed, Dispatcher dispatcher,
        Func<string, CancellationToken, Task> compile, Action<string> failure)
    {
        if (draft.Kind != "shader-draft" || ChatStore.Hash(seed) != draft.Sha256)
            throw new InvalidDataException("Shader 监视需要经过核验的草稿。");
        Job = draft.JobId;
        _ = PixExportStore.Folder(Job); // Validate the ID before using it as a directory name.
        this.compile = compile;
        this.failure = failure;
        lastHash = draft.Sha256;
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PixFrameWorkbench", "ShaderDrafts", Job);
        Directory.CreateDirectory(folder);
        FilePath = Path.Combine(folder, "shader.hlsl");
        if (!File.Exists(FilePath))
            File.WriteAllBytes(FilePath, seed);
        debounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(450) };
        debounce.Tick += CompileSavedFile;
        watcher = new FileSystemWatcher(folder, "shader.hlsl") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Renamed += Changed;
        watcher.Error += (sender, error) => _ = dispatcher.InvokeAsync(() =>
        {
            if (!disposed) failure(error.GetException().Message);
        });
        watcher.EnableRaisingEvents = true;
        debounce.Start();

        void Changed(object context, FileSystemEventArgs args) => _ = dispatcher.InvokeAsync(Restart);
    }

    private void Restart()
    {
        if (disposed) return;
        pending = true;
        debounce.Stop();
        debounce.Start();
    }

    private async void CompileSavedFile(object? sender, EventArgs args)
    {
        debounce.Stop();
        if (disposed || busy) return;
        busy = true;
        pending = false;
        var token = stop.Token;
        try
        {
            if (new FileInfo(FilePath).Length > 16_000 * 4)
                throw new IOException("保存的 HLSL 超过监视编译的输入上限。");
            byte[] bytes = await File.ReadAllBytesAsync(FilePath, token);
            string hash = ChatStore.Hash(bytes);
            if (hash == lastHash) return;
            string source = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            if (source.Length > 16_000)
                throw new IOException("保存的 HLSL 超过监视编译的输入上限。");
            await compile(source, token);
            lastHash = hash;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or TimeoutException)
        {
            if (!disposed) failure(error.Message);
        }
        finally
        {
            busy = false;
            if (pending) Restart();
        }
    }

    public void Dispose()
    {
        disposed = true;
        watcher.Dispose();
        debounce.Stop();
        stop.Cancel();
        stop.Dispose();
    }
}
