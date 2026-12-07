using System;
using System.IO;
using System.Threading.Tasks;
using System.Security;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

public sealed class ShellPipeAuthenticationTests
{
    [Fact]
    public void ActualPipeAclGrantsOnlyTheCurrentLogonSid()
    {
        using var pipe = ShellPipe.Create(Guid.NewGuid());
        var stream = (NamedPipeServerStream)typeof(ShellPipe).GetField("stream", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pipe)!;
        uint error = GetSecurityInfo(stream.SafePipeHandle, 6, 4, out _, out _, out _, out _, out var descriptor);
        Assert.Equal(0u, error);
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new RawSecurityDescriptor(bytes, 0);
            Assert.True(security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected));
            Assert.NotNull(security.DiscretionaryAcl);
            Assert.Equal(1, security.DiscretionaryAcl.Count);
            var ace = Assert.IsType<CommonAce>(security.DiscretionaryAcl[0]);
            Assert.Equal(AceQualifier.AccessAllowed, ace.AceQualifier);
            Assert.True(ace.SecurityIdentifier.IsWellKnown(WellKnownSidType.LogonIdsSid));
            using var identity = WindowsIdentity.GetCurrent();
            // WindowsIdentity.Groups intentionally filters out logon SIDs;
            // WindowsPrincipal uses the OS membership check instead.
            Assert.True(new WindowsPrincipal(identity).IsInRole(ace.SecurityIdentifier));
            Assert.NotEqual(identity.User, ace.SecurityIdentifier);
        }
        finally { LocalFree(descriptor); }
    }

    [Fact]
    public void RetainedProcessIdentityRejectsWrongPidStaleCreationAndClosedHandle()
    {
        using var process = ShellCompanionProcess.Native.OpenProcess(0x101000, false, (uint)Environment.ProcessId);
        Assert.False(process.IsInvalid);
        long creation = ShellCompanionProcess.Native.CreationTime(process);
        ShellCompanionProcess.Native.RequireLiveIdentity(process, creation, (uint)Environment.ProcessId);
        Assert.Throws<SecurityException>(() => ShellCompanionProcess.Native.RequireLiveIdentity(process, creation, 0));
        Assert.Throws<SecurityException>(() => ShellCompanionProcess.Native.RequireLiveIdentity(process, creation + 1, (uint)Environment.ProcessId));
        Assert.Throws<SecurityException>(() => ShellCompanionProcess.Native.RequireLiveIdentity(process, creation, (uint)Environment.ProcessId + 1));
        process.Dispose();
        Assert.Throws<SecurityException>(() => ShellCompanionProcess.Native.RequireLiveIdentity(process, creation, (uint)Environment.ProcessId));
    }

    [Fact]
    public void RuntimeFileGuardBlocksWriteDeleteAndDirectoryReplacementUntilDisposed()
    {
        var root = Path.Combine(Path.GetTempPath(), "connector-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "delayed.dll");
        File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
        try
        {
            using (var guards = new TerminalFileGuards())
            {
                guards.Open(file);
                Assert.Throws<IOException>(() => File.Open(file, FileMode.Open, FileAccess.Write).Dispose());
                Assert.Throws<IOException>(() => File.Delete(file));
                Assert.Throws<IOException>(() => Directory.Move(root, root + "-moved"));
            }
            File.Delete(file);
            Assert.False(File.Exists(file));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(root + "-moved")) Directory.Delete(root + "-moved", true);
        }
    }
    [DllImport("advapi32", SetLastError = true)] private static extern uint GetSecurityInfo(SafePipeHandle handle, uint type, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32")] private static extern IntPtr LocalFree(IntPtr memory);
}
