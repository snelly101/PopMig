using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace MailBridge.App;

/// <summary>Confirmation, message and "reason" prompt. The confirm button stays disabled until a reason is typed.</summary>
public partial class PromptWindow : Window
{
    private readonly bool _askReason;

    public PromptWindow(string title, string message, string confirmText, bool askReason, bool showCancel = true)
    {
        _askReason = askReason;
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        AutomationProperties.SetName(MessageText, message);
        ConfirmButton.Content = confirmText;
        ReasonPanel.Visibility = askReason ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        ConfirmButton.IsEnabled = !askReason;
        Loaded += (_, _) => { if (askReason) ReasonBox.Focus(); else ConfirmButton.Focus(); };
    }

    public string Reason => ReasonBox.Text;

    private void OnReasonChanged(object sender, TextChangedEventArgs e)
    {
        if (_askReason) ConfirmButton.IsEnabled = !string.IsNullOrWhiteSpace(ReasonBox.Text);
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (_askReason && string.IsNullOrWhiteSpace(ReasonBox.Text)) return;
        DialogResult = true;
    }
}
