using System.Windows;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using TrayImage = System.Drawing.Icon;

namespace Apap.Desktop;

internal sealed partial class Shell
{
    private Forms.NotifyIcon? _tray;
    private TrayImage? _trayImage;
    private string? _currentIcon;
    private string? _shortcutIcon;

    internal void ActivateWorkbench()
    {
        if (!IsVisible || _closing.IsCancellationRequested) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        var target = OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.IsEnabled) ?? this;
        target.Activate();
    }

    private void AttachBranding()
    {
        // A shell owns its tray entry. Closing still follows SessionController's normal exit path.
        Closed += (_, _) => ReleaseTray();
        ApplyBranding("star", initial: true);
    }

    private void ReleaseTray()
    {
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _tray = null;
        }
        _trayImage?.Dispose();
        _trayImage = null;
    }

    private void ApplyBranding(string? name, bool initial = false)
    {
        if (name is not ("star" or "sakura" or "classic" or "chick" or "star-q")) return;
        var file = Path.Combine(AppContext.BaseDirectory, "web", "brand", name + ".ico");
        if (_currentIcon != file)
        {
            try
            {
                using var stream = File.OpenRead(file);
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                Icon = decoder.Frames.MaxBy(frame => frame.PixelWidth);
                if (_tray == null)
                {
                    _tray = new Forms.NotifyIcon { Text = Title, ContextMenuStrip = new Forms.ContextMenuStrip() };
                    _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ActivateWorkbench(); };
                    _tray.ContextMenuStrip.Items.Add(T("appearance.show"), null, (_, _) => ActivateWorkbench());
                    _tray.ContextMenuStrip.Items.Add(T("appearance.quit"), null, (_, _) =>
                    {
                        if (IsEnabled && !_closing.IsCancellationRequested) Close();
                        else ActivateWorkbench();
                    });
                }
                stream.Position = 0;
                var previous = _trayImage;
                _trayImage = new TrayImage(stream, Forms.SystemInformation.SmallIconSize);
                try { _tray.Icon = _trayImage; }
                finally { previous?.Dispose(); }
                _tray.Visible = true;
                _currentIcon = file;
            }
            catch (Exception error)
            {
                // Optional shell decorations must not prevent the workbench from opening.
                ReleaseTray();
                _currentIcon = null;
                System.Diagnostics.Trace.TraceWarning("Application icon: {0}", error);
                return;
            }
        }
        // Wait for the saved preference from WebView before touching any existing link.
        if (initial || _shortcutIcon == file) return;
        _shortcutIcon = file;
        _ = UpdateShortcutAsync(create: false);
    }

    private async Task UpdateShortcutAsync(bool create)
    {
        try
        {
            if (_currentIcon == null || Environment.ProcessPath is not { } exe ||
                !Path.GetFileName(exe).Equals("APAP-NEXT.exe", StringComparison.OrdinalIgnoreCase))
                throw new DataError("appearance.failed");
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (desktop.Length == 0) throw new DataError("appearance.failed");
            await DesktopShortcut.UpdateAsync(desktop, exe, _controller.Root, _currentIcon, create);
        }
        catch (Exception error)
        {
            if (create && error is DataError) throw;
            if (create) throw new DataError("appearance.failed", error);
            System.Diagnostics.Trace.TraceWarning("Desktop icon: {0}", error);
        }
    }
}
