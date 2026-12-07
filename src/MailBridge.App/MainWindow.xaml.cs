using System.ComponentModel;
using System.Windows;
using MailBridge.App.ViewModels;

namespace MailBridge.App;

public partial class MainWindow : Window
{
    private readonly Action _hideToTray;
    private bool _allowClose;

    public MainWindow(ShellViewModel shell, Action hideToTray)
    {
        _hideToTray = hideToTray;
        InitializeComponent();
        DataContext = shell;
    }

    /// <summary>Called only by Exit in the notification-area menu, after the engineer confirmed.</summary>
    public void AllowClose() => _allowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            // Closing the window does not stop monitoring: it goes to the notification area.
            e.Cancel = true;
            _hideToTray();
        }
        base.OnClosing(e);
    }
}
