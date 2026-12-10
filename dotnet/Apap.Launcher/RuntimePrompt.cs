using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Apap.Launcher;

internal sealed class RuntimePrompt : Form
{
    private readonly Action<LauncherEnvironment> _startDesktop;
    private readonly RuntimeRow _desktop;
    private readonly RuntimeRow _aspNet;
    private readonly RuntimeRow _webView;
    private readonly Button _recheck = new() { AutoSize = true, Text = "重新检测" };
    private readonly Button _start = new() { AutoSize = true, Text = "启动 APAP" };
    private LauncherEnvironment _status;

    public RuntimePrompt(LauncherEnvironment status, Action<LauncherEnvironment> startDesktop)
    {
        _status = status;
        _startDesktop = startDesktop;
        Text = "APAP 启动器";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowIcon = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(570, 248);
        Font = SystemFonts.MessageBoxFont;

        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 3,
            RowCount = 5, GrowStyle = TableLayoutPanelGrowStyle.FixedSize,
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (var index = 0; index < panel.RowCount; index++)
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var intro = new Label { AutoSize = true, Text = "安装缺少的运行环境后，点「重新检测」。", Margin = new Padding(3, 4, 3, 12) };
        panel.Controls.Add(intro, 0, 0);
        panel.SetColumnSpan(intro, 3);
        _desktop = AddRow(panel, 1, ".NET 10 Desktop Runtime (x64)", LauncherEnvironment.DesktopDownload);
        _aspNet = AddRow(panel, 2, "ASP.NET Core Runtime 10 (x64)", LauncherEnvironment.AspNetDownload);
        _webView = AddRow(panel, 3, "Microsoft Edge WebView2 Runtime", LauncherEnvironment.WebView2Download);

        var close = new Button { AutoSize = true, Text = "退出", DialogResult = DialogResult.Cancel };
        close.Click += (_, _) => Close();
        var actions = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(0, 14, 0, 0) };
        actions.Controls.AddRange([_recheck, _start, close]);
        panel.Controls.Add(actions, 0, 4);
        panel.SetColumnSpan(actions, 3);
        Controls.Add(panel);
        CancelButton = close;

        _recheck.Click += async (_, _) => await RefreshStatusAsync();
        _start.Click += (_, _) => TryStart();
        ShowStatus(status);
    }

    public bool Started { get; private set; }

    private RuntimeRow AddRow(TableLayoutPanel panel, int row, string name, string url)
    {
        var label = new Label { AutoSize = true, Text = name, Anchor = AnchorStyles.Left };
        var status = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        var download = new Button { AutoSize = true, Text = "官方下载", Anchor = AnchorStyles.Right };
        download.Click += (_, _) =>
        {
            try { using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception error) { ShowError(error); }
        };
        panel.Controls.Add(label, 0, row);
        panel.Controls.Add(status, 1, row);
        panel.Controls.Add(download, 2, row);
        return new RuntimeRow(status, download);
    }

    private async Task RefreshStatusAsync()
    {
        _recheck.Enabled = _start.Enabled = false;
        try
        {
            var refreshed = await Task.Run(LauncherEnvironment.Detect);
            if (!IsDisposed)
                ShowStatus(refreshed);
        }
        catch (Exception error)
        {
            if (!IsDisposed)
                ShowError(error);
        }
        finally
        {
            if (!IsDisposed)
                _recheck.Enabled = true;
        }
    }

    private void ShowStatus(LauncherEnvironment status)
    {
        _status = status;
        _desktop.Show(status.Runtime.Desktop, status.Runtime.DesktopAvailable);
        _aspNet.Show(status.Runtime.AspNet, status.Runtime.AspNetAvailable);
        _webView.Show(status.WebView2, status.WebView2 is not null);
        _start.Enabled = status.CanStart;
        AcceptButton = status.CanStart ? _start : _recheck;
    }

    private void TryStart()
    {
        if (!_status.CanStart)
            return;

        try
        {
            _startDesktop(_status);
            Started = true;
            Close();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void ShowError(Exception error) => MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);

    private sealed class RuntimeRow(Label status, Button download)
    {
        public void Show(Version? version, bool available)
        {
            status.Text = available ? $"已安装 {version}" : version is null ? "未检测到" : $"{version} 缺少配套 .NET";
            download.Enabled = !available;
        }
    }
}
