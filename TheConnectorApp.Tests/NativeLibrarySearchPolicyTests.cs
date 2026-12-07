using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class NativeLibrarySearchPolicyTests
{
    [Fact]
    public void ProductionAssembly_RestrictsKnownWindowsImportsToSystem32()
    {
        var assembly = typeof(Form1).Assembly;
        var policy = assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();

        Assert.NotNull(policy);
        Assert.Equal(DllImportSearchPath.System32, policy.Paths);

        var importedLibraries = assembly.GetTypes()
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.Instance))
            .Select(method => method.GetCustomAttribute<DllImportAttribute>()?.Value)
            .Where(library => library is not null)
            .Select(library => library!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "advapi32.dll",
                "dwmapi.dll",
                "gdi32.dll",
                "kernel32.dll",
                "user32.dll",
                "wintrust.dll",
            },
            importedLibraries);
    }
}
