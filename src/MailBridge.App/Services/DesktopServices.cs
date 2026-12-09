using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using MailBridge.App.ViewModels;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Hosting;
using Microsoft.Win32;

namespace MailBridge.App.Services;

/// <summary>Confirmation and reason prompts, owned by the main window when it is visible.</summary>
public sealed class DialogService(Func<Window?> owner) : IDialogService
{
    private bool? Show(PromptWindow window)
    {
        var o = owner();
        if (o is { IsVisible: true }) window.Owner = o;
        else { window.WindowStartupLocation = WindowStartupLocation.CenterScreen; window.Topmost = true; window.ShowInTaskbar = true; }
        return window.ShowDialog();
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK") =>
        Task.FromResult(Show(new PromptWindow(title, message, confirmText, askReason: false)) == true);

    public Task<string?> AskReasonAsync(string title, string message)
    {
        var w = new PromptWindow(title, message, "Record and continue", askReason: true);
        return Task.FromResult(Show(w) == true && !string.IsNullOrWhiteSpace(w.Reason) ? w.Reason.Trim() : null);
    }

    public Task ShowMessageAsync(string title, string message)
    {
        Show(new PromptWindow(title, message, "Close", askReason: false, showCancel: false));
        return Task.CompletedTask;
    }
}

public sealed class FilePicker(Func<Window?> owner) : IFilePicker
{
    public string? OpenFile(string title, string filter)
    {
        var d = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return d.ShowDialog(owner()) == true ? d.FileName : null;
    }

    public string? SaveFile(string title, string filter, string defaultName)
    {
        var d = new SaveFileDialog { Title = title, Filter = filter, FileName = defaultName, OverwritePrompt = true };
        return d.ShowDialog(owner()) == true ? d.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var d = new OpenFolderDialog { Title = title };
        return d.ShowDialog(owner()) == true ? d.FolderName : null;
    }
}

/// <summary>
/// Interactive Microsoft sign-in in this process (it needs a window). Tokens go to the per-user protected cache
/// that the background agent shares; this class never sees, stores or logs them.
/// </summary>
public sealed class SignInService(AppPaths paths, Func<Window?> owner) : ISignInService
{
    private readonly Dictionary<string, MicrosoftIdentity> _identities = new(StringComparer.OrdinalIgnoreCase);

    private EntraOptions Options(string overrideClientId) => MachineConfig.Load(paths).ToEntra(overrideClientId.Trim());

    public bool HasClientId(string overrideClientId) => Guid.TryParse(Options(overrideClientId).ClientId, out _);

    private MicrosoftIdentity Identity(EntraOptions options)
    {
        if (!_identities.TryGetValue(options.ClientId, out var identity))
            _identities[options.ClientId] = identity = new MicrosoftIdentity(options, paths.Identity);
        // The window handle is read here, on the UI thread; the sign-in itself continues on other threads.
        var handle = owner() is { } w ? new WindowInteropHelper(w).EnsureHandle() : IntPtr.Zero;
        identity.ParentWindow = () => handle;
        return identity;
    }

    public Task<SignInResult> SignInAsync(string overrideClientId, string tenantId, string? loginHint, CancellationToken ct = default)
    {
        var options = Options(overrideClientId);
        if (!Guid.TryParse(options.ClientId, out _))
            throw new AuthenticationRequiredException("No Entra application (client) id is configured. Enter it under Settings, or install with ENTRA_CLIENT_ID=<guid>. See docs/entra-setup.md.");
        return Identity(options).SignInAsync(options.ClientId, tenantId, loginHint, ct);
    }

    public Task SignOutAsync(TargetMailbox mailbox)
    {
        var options = Options(mailbox.Setting("clientId"));
        return Guid.TryParse(options.ClientId, out _) ? Identity(options).SignOutAsync(mailbox) : Task.CompletedTask;
    }
}

public sealed class ShellService : IShellService
{
    public void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            MessageBox.Show($"Windows could not open:\n{path}\n\n{ex.Message}", ShellViewModel.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public string? LicencesPath
    {
        get
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "licences");
            if (Directory.Exists(folder)) return folder;
            var file = Path.Combine(AppContext.BaseDirectory, "docs", "third-party-licences.md");
            return File.Exists(file) ? file : null;
        }
    }

    public string ApplicationVersion =>
        (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "").Split('+')[0] is { Length: > 0 } v
            ? v : Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";
}

/// <summary>
/// Light, dark or follow Windows. The controls come from the in-box Fluent theme (Application.ThemeMode);
/// the brand colours come from the matching Brand dictionary.
/// </summary>
public sealed class ThemeService : IThemeService
{
    private string _mode = "System";

    public ThemeService() => SystemEvents.UserPreferenceChanged += (_, e) =>
    {
        if (e.Category == UserPreferenceCategory.General && _mode == "System")
            Application.Current?.Dispatcher.BeginInvoke(() => Apply("System"));
    };

    public static bool WindowsUsesLightTheme()
    {
        try { return Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")?.GetValue("AppsUseLightTheme") is not 0; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return true; }
    }

    public void Apply(string theme)
    {
        var app = Application.Current;
        if (app == null) return;
        _mode = theme is "Light" or "Dark" ? theme : "System";
        app.ThemeMode = _mode switch { "Light" => ThemeMode.Light, "Dark" => ThemeMode.Dark, _ => ThemeMode.System };
        var dark = _mode == "Dark" || (_mode == "System" && !WindowsUsesLightTheme());
        var brand = new ResourceDictionary { Source = new Uri(dark ? "pack://application:,,,/MailBridge.UI;component/Themes/Brand.Dark.xaml" : "pack://application:,,,/MailBridge.UI;component/Themes/Brand.Light.xaml") };
        var merged = app.Resources.MergedDictionaries;
        for (var i = 0; i < merged.Count; i++)
            if (merged[i].Contains("BrandThemeName")) { merged[i] = brand; return; }
        merged.Add(brand);
    }
}
