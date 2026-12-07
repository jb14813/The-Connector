using System.Collections.Generic;
using System.Diagnostics;

namespace TheConnectorApp.Tests;

internal sealed record TestProcessCall(string FileName, string? Arguments);

internal sealed class TestProcessStarter
{
    public List<TestProcessCall> Calls { get; } = new();
    public List<ProcessStartInfo> StartInfos { get; } = new();

    public Process? Start(ProcessStartInfo startInfo)
    {
        StartInfos.Add(startInfo);
        Calls.Add(new TestProcessCall(startInfo.FileName, startInfo.Arguments));
        return null;
    }
}
