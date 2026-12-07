using CommunityToolkit.Mvvm.ComponentModel;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

/// <summary>Base of every page: busy/error/notice state and one place where agent failures become text.</summary>
public abstract partial class PageViewModel(AppServices services) : ObservableObject
{
    protected AppServices Services { get; } = services;
    protected IAgentGateway Agent => Services.Agent;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _notice;

    public abstract string Title { get; }
    /// <summary>False while the engineer is in the middle of editing, so a timer never replaces what they typed.</summary>
    public virtual bool AutoRefresh => true;

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _backgroundError;

    protected abstract Task LoadCoreAsync();

    /// <summary>Loads the page's data. Loads never overlap: a timer refresh and a command wait for each other.</summary>
    protected async Task LoadAsync()
    {
        await _loadGate.WaitAsync();
        try { await LoadCoreAsync(); }
        finally { _loadGate.Release(); }
    }

    /// <summary>Reloads the page from the agent. <paramref name="background"/> refreshes do not flash the busy indicator.</summary>
    public Task RefreshAsync(bool background = false) => RunAsync(LoadAsync, background);

    protected async Task<bool> RunAsync(Func<Task> action, bool background = false)
    {
        if (!background) { Error = null; Notice = null; IsBusy = true; _backgroundError = false; }
        try
        {
            await action();
            // A timer refresh only clears an error that an earlier timer refresh raised, never one from a command.
            if (background && _backgroundError) { Error = null; _backgroundError = false; }
            return true;
        }
        catch (Exception ex) when (Describe(ex) is { } text)
        {
            if (background && Error == null) _backgroundError = true;
            if (!background || Error == null || _backgroundError) Error = text;
            return false;
        }
        finally { if (!background) IsBusy = false; }
    }

    /// <summary>Text for the failures a page can meet; null for anything unexpected (which should surface as a crash report, not be hidden).</summary>
    public static string? Describe(Exception ex) => ex switch
    {
        AgentNotRunningException => "The MailBridge background agent is not running, so nothing can be shown or changed. It is restarted automatically; if this stays, exit MailBridge from the notification area and start it again.",
        IpcException ipc => ipc.Message,
        OperationCanceledException => "Cancelled.",
        TimeoutException => "The background agent did not answer in time.",
        IOException or UnauthorizedAccessException => ex.Message,
        MailBridge.Core.AuthenticationRequiredException or MailBridge.Core.ProviderUnavailableException => ex.Message,
        _ => null,
    };
}
