using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace FrameWorkbench.Setup;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            string? source = null;
            string? capture = null;
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length) throw new ArgumentException("Expected a path after " + args[i]);
                var path = Path.GetFullPath(args[i + 1]);
                switch (args[i])
                {
                    case "--source": source = path; break;
                    case "--capture": capture = path; break;
                    default: throw new ArgumentException("Unknown option: " + args[i]);
                }
            }
            if (capture != null && !File.Exists(capture)) throw new FileNotFoundException("Capture not found.", capture);
            var installer = new Installer();
            using var mutex = new Mutex(true, @"Local\PixFrameWorkbenchSetup", out var first);
            if (!first)
                throw new InvalidOperationException(SetupWindow.T("安装程序已经打开。", "Setup is already open."));
            Application.Run(new SetupWindow(installer, source, capture));
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "PIX Frame Workbench", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Environment.ExitCode = 1;
        }
    }
}

internal sealed class SetupWindow : Form
{
    private readonly Installer installer;
    private readonly string? sourceOverride;
    private readonly string? capture;
    private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(530, 0), Margin = new Padding(0, 13, 0, 10) };
    private readonly Button install = new() { AutoSize = true };
    private readonly Button browse = new() { AutoSize = true };
    private readonly Button cancel = new() { AutoSize = true };
    private readonly ProgressBar progress = new() { Width = 530, Height = 6, Style = ProgressBarStyle.Marquee, Visible = false };
    private CancellationTokenSource? download;
    private bool busy;

    internal static string T(string zh, string en) =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? zh : en;

    public SetupWindow(Installer installer, string? sourceOverride, string? capture)
    {
        this.installer = installer;
        this.sourceOverride = sourceOverride;
        this.capture = capture;
        Text = "PIX Frame Workbench";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(566, 250);

        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            Padding = new Padding(17, 15, 17, 10), AutoScroll = true
        };
        panel.Controls.Add(new Label { Text = "PIX Frame Workbench " + installer.Version, AutoSize = true, Font = new Font(Font.FontFamily, 15) });
        panel.Controls.Add(new Label { Text = T("Windows x64  ·  适用于 PIX ", "Windows x64  ·  for PIX ") + installer.PixVersion, AutoSize = true });
        panel.Controls.Add(status);
        panel.Controls.Add(progress);
        var buttons = new FlowLayoutPanel { Height = 39, Width = 530, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        install.Text = T("安装官方 PIX", "Install official PIX");
        browse.Text = T("选择已有安装…", "Choose installed folder…");
        cancel.Text = T("关闭", "Close");
        buttons.Controls.Add(install);
        buttons.Controls.Add(browse);
        buttons.Controls.Add(cancel);
        panel.Controls.Add(buttons);
        Controls.Add(panel);

        install.Click += async (_, _) => await Acquire();
        browse.Click += async (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { ShowNewFolderButton = false, Description = "Select the folder containing WinPix.exe and version.xml" };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                await Run(() => Prepare(dialog.SelectedPath, new Progress<string>(ShowStatus)));
        };
        cancel.Click += (_, _) =>
        {
            if (download != null) download.Cancel();
            else Close();
        };
        FormClosing += (_, e) =>
        {
            if (!busy) return;
            e.Cancel = true;
            download?.Cancel();
        };
        Shown += async (_, _) => await Run(async () =>
        {
            if (await Task.Run(installer.IsInstalled))
            {
                Launch();
                return;
            }
            var source = sourceOverride ?? await Task.Run(installer.FindSource);
            if (source != null) await Prepare(source, new Progress<string>(ShowStatus));
            else ShowStatus(T("需要官方 PIX " + installer.PixVersion + "。可在此安装，或选择已有安装目录。",
                              "Official PIX " + installer.PixVersion + " is required. Install it here or choose its existing folder."));
        });
    }

    private Task Acquire() => Run(async () =>
    {
        if (installer.HasOtherPixVersions() && MessageBox.Show(this,
            T("检测到其他 PIX 版本。微软安装程序可能移除这些版本。是否打开官方安装向导？",
              "Other PIX versions are installed. Microsoft's installer may remove them. Open the official setup?"),
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        var report = new Progress<string>(ShowStatus);
        string file;
        using (download = new CancellationTokenSource())
        {
            cancel.Enabled = true;
            cancel.Text = T("取消下载", "Cancel download");
            try { file = await installer.DownloadOfficial(report, download.Token); }
            finally { download = null; cancel.Enabled = false; cancel.Text = T("关闭", "Close"); }
        }
        try
        {
            ShowStatus(T("正在等待微软安装向导。请在微软窗口中完成安装。", "Finish setup in the Microsoft installer window."));
            var source = await Task.Run(() => installer.RunOfficial(file));
            await Prepare(source, report);
        }
        finally { Installer.TryDeleteFile(file); }
    });

    private async Task Prepare(string source, IProgress<string> report)
    {
        await Task.Run(() => installer.Install(source, report));
        Launch();
    }

    private void Launch()
    {
        installer.Launch(capture);
        SetBusy(false);
        Close();
    }

    private async Task Run(Func<Task> action)
    {
        SetBusy(true);
        try { await action(); }
        catch (OperationCanceledException) { ShowStatus(T("已取消。可重试或选择已有安装。", "Cancelled. Retry or choose an installed folder.")); }
        catch (Exception error)
        {
            installer.Log(error.ToString());
            ShowStatus(error.Message + Environment.NewLine + T("日志 · ", "Log · ") + installer.LogPath);
        }
        finally { if (!IsDisposed) SetBusy(false); }
    }

    private void ShowStatus(string message)
    {
        if (!IsDisposed) status.Text = message;
    }

    private void SetBusy(bool value)
    {
        busy = value;
        progress.Visible = value;
        install.Enabled = browse.Enabled = cancel.Enabled = !value;
    }
}
