using System.ComponentModel;
using System.Runtime.InteropServices;
using MailBridge.App.ViewModels;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace MailBridge.App.Services;

/// <summary>
/// The notification-area icon: tooltip and overlay colour follow the state; the menu offers Open, a status
/// line, Pause, Resume, Delta now, Errors and Exit. It is also where opt-in notifications are shown.
/// </summary>
public sealed class TrayIcon : INotifier, IDisposable
{
    private readonly ShellViewModel _shell;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _status, _pause, _resume, _delta, _errors;
    private readonly Drawing.Icon _baseIcon;
    private Drawing.Icon? _current;
    private IntPtr _currentHandle;
    private StatusCategory? _shown;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    public TrayIcon(ShellViewModel shell, Action open, Action<string> openPage, Func<Task> exit)
    {
        _shell = shell;
        _baseIcon = LoadBaseIcon();
        var menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("&Open MailBridge", null, (_, _) => open()) { Font = new Drawing.Font(menu.Font, Drawing.FontStyle.Bold) };
        _status = new Forms.ToolStripMenuItem("Connecting…") { Enabled = false };
        _pause = new Forms.ToolStripMenuItem("&Pause", null, (_, _) => shell.PauseAllCommand.Execute(null));
        _resume = new Forms.ToolStripMenuItem("&Resume", null, (_, _) => shell.ResumeAllCommand.Execute(null));
        _delta = new Forms.ToolStripMenuItem("&Delta now", null, (_, _) => shell.DeltaNowCommand.Execute(null));
        _errors = new Forms.ToolStripMenuItem("&Errors and warnings", null, (_, _) => openPage("issues"));
        var exitItem = new Forms.ToolStripMenuItem("E&xit…", null, async (_, _) => await exit());
        menu.Items.AddRange([openItem, _status, new Forms.ToolStripSeparator(), _pause, _resume, _delta, _errors, new Forms.ToolStripSeparator(), exitItem]);

        _icon = new Forms.NotifyIcon { Icon = _baseIcon, Text = "MailBridge", ContextMenuStrip = menu, Visible = true };
        _icon.DoubleClick += (_, _) => open();
        _icon.BalloonTipClicked += (_, _) => open();
        shell.PropertyChanged += OnShellChanged;
        Refresh();
    }

    private static Drawing.Icon LoadBaseIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && Drawing.Icon.ExtractAssociatedIcon(exe) is { } icon) return icon;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or Win32Exception) { }
        return Drawing.SystemIcons.Application;
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.Summary) or nameof(ShellViewModel.IsPaused) or nameof(ShellViewModel.Connection) or nameof(ShellViewModel.AttentionCount)) Refresh();
    }

    private void Refresh()
    {
        _icon.Text = _shell.TrayTooltip;
        _status.Text = "Status: " + _shell.TrayStatusLine;
        var connected = _shell.IsConnected;
        _pause.Enabled = connected && !_shell.IsPaused;
        _resume.Enabled = connected && _shell.IsPaused;
        _delta.Enabled = connected && !_shell.IsPaused;
        _errors.Text = _shell.AttentionCount > 0 ? $"&Errors and warnings ({_shell.AttentionCount})" : "&Errors and warnings";
        var category = _shell.Summary.Category;
        if (category == _shown) return;
        _shown = category;
        SetOverlay(category);
    }

    /// <summary>Draws a small coloured dot on the application icon: green healthy, blue working, amber waiting, red problem, grey not running.</summary>
    private void SetOverlay(StatusCategory category)
    {
        var colour = category switch
        {
            StatusCategory.Healthy => Drawing.Color.FromArgb(0x2E, 0xB8, 0x6C),
            StatusCategory.Backfilling or StatusCategory.Reconciling => Drawing.Color.FromArgb(0x1E, 0x6B, 0xFF),
            StatusCategory.Paused or StatusCategory.WaitingForUser or StatusCategory.Attention => Drawing.Color.FromArgb(0xE3, 0xA0, 0x08),
            StatusCategory.Offline or StatusCategory.OutlookUnavailable or StatusCategory.SafetyStop => Drawing.Color.FromArgb(0xD9, 0x30, 0x25),
            _ => Drawing.Color.FromArgb(0x8A, 0x94, 0xA6),
        };
        try
        {
            using var bitmap = new Drawing.Bitmap(32, 32);
            using (var g = Drawing.Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawIcon(_baseIcon, new Drawing.Rectangle(0, 0, 32, 32));
                using var white = new Drawing.SolidBrush(Drawing.Color.White);
                using var fill = new Drawing.SolidBrush(colour);
                g.FillEllipse(white, 17, 17, 15, 15);
                g.FillEllipse(fill, 19, 19, 11, 11);
            }
            var handle = bitmap.GetHicon();
            var icon = Drawing.Icon.FromHandle(handle);
            _icon.Icon = icon;
            _current?.Dispose();
            if (_currentHandle != IntPtr.Zero) DestroyIcon(_currentHandle);
            _current = icon;
            _currentHandle = handle;
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException)
        {
            _icon.Icon = _baseIcon;   // the plain icon is still correct; only the colour hint is lost
        }
    }

    public void Notify(string title, string message, NotificationKind kind) =>
        _icon.ShowBalloonTip(8000, title, message, kind switch
        {
            NotificationKind.Error => Forms.ToolTipIcon.Error,
            NotificationKind.Warning => Forms.ToolTipIcon.Warning,
            _ => Forms.ToolTipIcon.Info,
        });

    public void Dispose()
    {
        _shell.PropertyChanged -= OnShellChanged;
        _icon.Visible = false;
        _icon.Dispose();
        _current?.Dispose();
        if (_currentHandle != IntPtr.Zero) DestroyIcon(_currentHandle);
    }
}
