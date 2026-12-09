using MailBridge.App.ViewModels;
using MailBridge.Engine;
using MailBridge.Ipc;

namespace MailBridge.Host.Tests;

/// <summary>
/// The desktop application's connection to the agent: an agent that stopped by itself is started again, an
/// agent that was stopped on purpose never is.
/// </summary>
public class GatewayTests
{
    private sealed class Launcher(HostFixture f) : IAgentLauncher
    {
        public int Starts { get; private set; }
        public string? TryStart() { Starts++; f.StartHost(); return null; }
    }

    private static AgentGateway Gateway(HostFixture f, Launcher launcher, Func<bool>? signalled = null) =>
        new(ct => AgentClient.ConnectAsync(300, f.Pipe, ct), launcher, [20, 40, 80, 160, 320], signalled);

    [Fact]
    public async Task An_agent_that_crashed_is_started_again()
    {
        await using var f = new HostFixture();
        var launcher = new Launcher(f);
        await using var gateway = Gateway(f, launcher);
        Assert.True(await gateway.EnsureConnectedAsync());
        Assert.Equal(0, launcher.Starts);

        await f.StopHostAsync();                                        // the process is gone; nobody asked for that
        // The next poll either fails on the lost connection or already reconnects; both lead to the same place.
        try { await gateway.CallAsync<EngineStatus>(Api.Status); } catch (AgentNotRunningException) { }

        Assert.True(await gateway.EnsureConnectedAsync());              // the agent is brought back, as before
        Assert.Equal(1, launcher.Starts);
        Assert.False(gateway.StopRequested);
        Assert.Equal(AgentConnection.Connected, gateway.Connection);
        Assert.NotNull(await gateway.CallAsync<EngineStatus>(Api.Status));
    }

    [Fact]
    public async Task Shutdown_asked_through_the_application_is_not_followed_by_a_relaunch()
    {
        await using var f = new HostFixture();
        var launcher = new Launcher(f);
        await using var gateway = Gateway(f, launcher);
        await gateway.CallAsync(Api.Shutdown);                          // Exit in the notification-area menu
        Assert.True(gateway.StopRequested);
        await f.Host.Service.ShutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await f.StopHostAsync();                                        // the agent process exits

        // The window's timer keeps asking for status until the application itself has gone.
        for (var tick = 0; tick < 3; tick++)
        {
            await Assert.ThrowsAsync<AgentNotRunningException>(() => gateway.CallAsync<EngineStatus>(Api.Status));
            Assert.False(await gateway.EnsureConnectedAsync());
        }
        Assert.Equal(0, launcher.Starts);
        Assert.Equal(1, f.HostStarts);
        Assert.Equal(AgentConnection.Unavailable, gateway.Connection);
        Assert.Equal(AgentGateway.StoppedOnPurpose, gateway.ConnectionError);
    }

    [Fact]
    public async Task Shutdown_from_the_command_line_is_not_followed_by_a_relaunch()
    {
        await using var f = new HostFixture();
        var launcher = new Launcher(f);
        var signalled = false;                                          // the per-user shutdown event of the real application
        await using var gateway = Gateway(f, launcher, () => signalled);
        Assert.True(await gateway.EnsureConnectedAsync());

        // MailBridge.exe --shutdown: signal first, then ask the agent over its own connection.
        signalled = true;
        await using (var cli = await f.ClientAsync()) await cli.CallAsync(Api.Shutdown);
        await f.StopHostAsync();

        // The application may not have handled the signal yet; its next status poll must not undo the shutdown.
        await Assert.ThrowsAsync<AgentNotRunningException>(() => gateway.CallAsync<EngineStatus>(Api.Status));
        Assert.False(await gateway.EnsureConnectedAsync());
        Assert.Equal(0, launcher.Starts);
        Assert.True(gateway.StopRequested);
        Assert.Equal(AgentGateway.StoppedOnPurpose, gateway.ConnectionError);
    }

    [Fact]
    public async Task Stopping_on_the_signal_asks_the_agent_to_exit_and_never_throws()
    {
        await using var f = new HostFixture();
        var launcher = new Launcher(f);
        await using var gateway = Gateway(f, launcher);
        Assert.True(await gateway.EnsureConnectedAsync());
        await gateway.StopAgentAsync(TimeSpan.FromSeconds(10));
        await f.Host.Service.ShutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(gateway.StopRequested);

        await f.StopHostAsync();
        await gateway.StopAgentAsync(TimeSpan.FromSeconds(1));          // already gone: nothing to do, nothing thrown
        await Assert.ThrowsAsync<AgentNotRunningException>(() => gateway.CallAsync<EngineStatus>(Api.Status));
        Assert.False(await gateway.EnsureConnectedAsync());
        Assert.Equal(0, launcher.Starts);
    }

    [Fact]
    public async Task A_refused_local_state_removal_is_not_a_stop_but_a_confirmed_one_is()
    {
        await using var f = new HostFixture();
        var launcher = new Launcher(f);
        await using var gateway = Gateway(f, launcher);

        var refused = await Assert.ThrowsAsync<IpcException>(() => gateway.CallAsync<LocalStateRemoved>(Api.LocalStateRemove, new RemoveLocalStateArgs("delete it")));
        Assert.Equal(IpcErrors.Invalid, refused.Code);
        Assert.False(gateway.StopRequested);
        await f.StopHostAsync();                                        // a crash afterwards is still recovered
        try { await gateway.CallAsync<EngineStatus>(Api.Status); } catch (AgentNotRunningException) { }
        Assert.True(await gateway.EnsureConnectedAsync());
        Assert.Equal(1, launcher.Starts);

        var removed = await gateway.CallAsync<LocalStateRemoved>(Api.LocalStateRemove, new RemoveLocalStateArgs(LocalState.ConfirmationText));
        Assert.Empty(removed.Remaining);
        Assert.True(gateway.StopRequested);
        await f.Host.Service.ShutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await f.StopHostAsync();
        await Assert.ThrowsAsync<AgentNotRunningException>(() => gateway.CallAsync<EngineStatus>(Api.Status));
        Assert.False(await gateway.EnsureConnectedAsync());             // no fresh agent on an empty database
        Assert.Equal(1, launcher.Starts);
        Assert.False(File.Exists(f.Paths.Database));
    }
}
