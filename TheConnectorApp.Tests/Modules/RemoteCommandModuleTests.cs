using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TheConnectorApp;
using TheConnectorApp.Modules;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

public class RemoteCommandModuleTests
{
    [Fact]
    public async Task RunMainCommand_Success_ForwardsArgumentsAndRaisesOrderedLifecycle()
    {
        var service = new FakeRemoteCommandService();
        var module = new RemoteCommandModule(service);
        var events = new List<string>();
        module.CommandStarted += () => events.Add("started");
        module.CommandCompleted += () => events.Add("completed");
        module.MessageRequested += (_, _, _) => events.Add("message");
        service.MainHandler = (password, command) =>
        {
            events.Add("service");
            Assert.True(module.IsRunning);
            Assert.Equal("secret", password);
            Assert.Equal("sudo reboot", command);
            return Task.FromResult((true, string.Empty));
        };

        await module.RunMainCommandAsync(
            RemoteCommandKind.Restart,
            "secret", "sudo reboot", "Reboot failed", "Reboot Error");

        Assert.Equal(["started", "service", "completed"], events);
        Assert.False(module.IsRunning);
        Assert.Equal(1, service.MainCalls);
    }

    [Fact]
    public async Task RunMainCommand_Failure_RaisesExactRequestedMessage()
    {
        var service = new FakeRemoteCommandService
        {
            MainHandler = (_, _) => Task.FromResult((false, "permission denied")),
        };
        var module = new RemoteCommandModule(service);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.RunMainCommandAsync(
            RemoteCommandKind.Restart,
            "secret", "sudo reboot", "Reboot failed", "Reboot Error");

        var message = Assert.Single(messages);
        Assert.Equal(("Reboot failed: permission denied", "Reboot Error", true), message);
        Assert.False(module.IsRunning);
    }

    [Theory]
    [InlineData("Connection closed")]
    [InlineData("socket failure")]
    [InlineData("Object disposed")]
    [InlineData("peer RESET the stream")]
    public async Task RunMainCommand_ExpectedTransportDisconnect_IsNotReported(string error)
    {
        var service = new FakeRemoteCommandService
        {
            MainHandler = (_, _) => Task.FromResult((false, error)),
        };
        var module = new RemoteCommandModule(service);
        int completed = 0;
        int messages = 0;
        module.CommandCompleted += () => completed++;
        module.MessageRequested += (_, _, _) => messages++;

        await module.RunMainCommandAsync(
            RemoteCommandKind.Shutdown,
            "secret", "sudo shutdown now", "Shutdown failed", "Shutdown Error");

        Assert.Equal(0, messages);
        Assert.Equal(1, completed);
        Assert.False(module.IsRunning);
    }

    [Fact]
    public async Task RunMainCommand_ExpectedDisconnectStillReportsNonTransportFailure()
    {
        var service = new FakeRemoteCommandService
        {
            MainHandler = (_, _) => Task.FromResult((false, "permission denied")),
        };
        var module = new RemoteCommandModule(service);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.RunMainCommandAsync(
            RemoteCommandKind.Shutdown,
            "secret", "sudo shutdown now", "Shutdown failed", "Shutdown Error");

        Assert.Equal(
            ("Shutdown failed: permission denied", "Shutdown Error", true),
            Assert.Single(messages));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunMainCommand_NonTransportException_IsReportedForEveryCommandKind(
        bool powerCommand)
    {
        var service = new FakeRemoteCommandService
        {
            MainHandler = (_, _) => throw new InvalidOperationException("command exploded"),
        };
        var module = new RemoteCommandModule(service);
        var messages = new List<(string Message, string Title, bool IsError)>();
        int completed = 0;
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));
        module.CommandCompleted += () => completed++;

        await module.RunMainCommandAsync(
            powerCommand ? RemoteCommandKind.Shutdown : RemoteCommandKind.SfcsRestart,
            "secret", "sudo shutdown now", "Shutdown failed", "Shutdown Error");

        Assert.Equal(
            ("Command failed unexpectedly: command exploded", "Error", true),
            Assert.Single(messages));
        Assert.Equal(1, completed);
        Assert.False(module.IsRunning);
    }

    [Fact(Timeout = 10_000)]
    public async Task RunMainCommand_WhileRunning_SkipsSecondInvocation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeRemoteCommandService
        {
            MainHandler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return (true, string.Empty);
            },
        };
        var module = new RemoteCommandModule(service);
        int started = 0;
        int completed = 0;
        module.CommandStarted += () => started++;
        module.CommandCompleted += () => completed++;

        var first = module.RunMainCommandAsync(
            RemoteCommandKind.SfcsRestart, "secret", "first", "failed", "Error");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(module.IsRunning);

            await module.RunMainCommandAsync(
                RemoteCommandKind.Restart, "secret", "second", "failed", "Error");

            Assert.Equal(1, service.MainCalls);
            Assert.Equal(1, started);
            Assert.Equal(0, completed);
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.Equal(1, completed);
        Assert.False(module.IsRunning);
    }

    [Fact(Timeout = 10_000)]
    public async Task RunMainCommand_ExposesOnlyTheRunningCommandKind()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeRemoteCommandService
        {
            MainHandler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return (true, string.Empty);
            },
        };
        var module = new RemoteCommandModule(service);

        var running = module.RunMainCommandAsync(
            RemoteCommandKind.SfcsRestart,
            "secret", "systemctl restart sfcs.service", "failed", "Error");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(RemoteCommandKind.SfcsRestart, module.RunningCommand);
        }
        finally
        {
            release.TrySetResult();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.Null(module.RunningCommand);
    }

    [Fact]
    public async Task RunCcsCommand_Success_ForwardsAllArguments()
    {
        var service = new FakeRemoteCommandService();
        var module = new RemoteCommandModule(service);
        int messages = 0;
        module.MessageRequested += (_, _, _) => messages++;
        service.CcsHandler = (user, password, command, port, useSudo) =>
        {
            Assert.Equal("ccs-user", user);
            Assert.Equal("ccs-pass", password);
            Assert.Equal("restart-service", command);
            Assert.Equal(22022, port);
            Assert.False(useSudo);
            Assert.True(module.IsRunning);
            return Task.FromResult((true, string.Empty));
        };

        await module.RunCcsCommandAsync(
            "ccs-user", "ccs-pass", "restart-service",
            "CCS command failed", "CCS Error", 22022, useSudo: false);

        Assert.Equal(1, service.CcsCalls);
        Assert.Equal(0, messages);
        Assert.False(module.IsRunning);
    }

    [Fact]
    public async Task RunCcsCommand_Failure_RaisesExactRequestedMessage()
    {
        var service = new FakeRemoteCommandService
        {
            CcsHandler = (_, _, _, _, _) => Task.FromResult((false, "not authorized")),
        };
        var module = new RemoteCommandModule(service);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.RunCcsCommandAsync(
            "ccs-user", "ccs-pass", "restart-service",
            "CCS command failed", "CCS Error", 22022);

        Assert.Equal(
            ("CCS command failed: not authorized", "CCS Error", true),
            Assert.Single(messages));
        Assert.False(module.IsRunning);
    }

    [Fact]
    public async Task RunCcsCommand_ServiceThrows_RaisesUnexpectedMessageAndRestoresState()
    {
        var service = new FakeRemoteCommandService
        {
            CcsHandler = (_, _, _, _, _) => throw new InvalidOperationException("ccs exploded"),
        };
        var module = new RemoteCommandModule(service);
        var messages = new List<(string Message, string Title, bool IsError)>();
        int completed = 0;
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));
        module.CommandCompleted += () => completed++;

        await module.RunCcsCommandAsync(
            "ccs-user", "ccs-pass", "restart-service",
            "CCS command failed", "CCS Error", 22022);

        Assert.Equal(
            ("Command failed unexpectedly: ccs exploded", "Error", true),
            Assert.Single(messages));
        Assert.Equal(1, completed);
        Assert.False(module.IsRunning);
    }

    [Fact]
    public async Task ConcreteMainService_Disconnected_PreservesAdapterWiring()
    {
        using var sshManager = new SshConnectionManager();
        var module = new RemoteCommandModule(new RemoteCommandService(sshManager));
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.RunMainCommandAsync(
            RemoteCommandKind.Restart,
            "secret", "sudo reboot", "Reboot failed", "Reboot Error");

        Assert.Equal(
            ("Reboot failed: Not connected.", "Reboot Error", true),
            Assert.Single(messages));
    }

    [Fact(Timeout = 10_000)]
    public async Task ConcreteCcsService_InvalidPort_PreservesAdapterWiringWithoutNetwork()
    {
        using var sshManager = new SshConnectionManager();
        var module = new RemoteCommandModule(new RemoteCommandService(sshManager));
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.RunCcsCommandAsync(
            "ccs-user", "ccs-pass", "restart-service",
            "CCS command failed", "CCS Error", ccsSftpPort: 0);

        var message = Assert.Single(messages);
        Assert.Equal("CCS Error", message.Title);
        Assert.True(message.IsError);
        Assert.StartsWith("CCS command failed: ", message.Message);
        Assert.Contains("requested address", message.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(module.IsRunning);
    }

    private sealed class FakeRemoteCommandService : IRemoteCommandService
    {
        public Func<string, string, Task<(bool Success, string Error)>> MainHandler { get; set; } =
            (_, _) => Task.FromResult((true, string.Empty));

        public Func<string, string, string, int, bool, Task<(bool Success, string Error)>> CcsHandler { get; set; } =
            (_, _, _, _, _) => Task.FromResult((true, string.Empty));

        public int MainCalls { get; private set; }
        public int CcsCalls { get; private set; }

        public Task<(bool Success, string Error)> RunMainSudoCommandAsync(string password, string command)
        {
            MainCalls++;
            return MainHandler(password, command);
        }

        public Task<(bool Success, string Error)> RunCcsSudoCommandAsync(
            string username,
            string password,
            string command,
            int localPort,
            bool useSudo = true)
        {
            CcsCalls++;
            return CcsHandler(username, password, command, localPort, useSudo);
        }
    }
}
