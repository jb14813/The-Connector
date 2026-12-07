using System;
using System.Drawing;
using System.Windows.Forms;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class TrayManagerTests
{
    [StaFact(Timeout = 10_000)]
    public void Dispose_DoesNotDisposeCallerOwnedIcon()
    {
        using var owner = new Form();
        var icon = (Icon)SystemIcons.Application.Clone();

        try
        {
            using var manager = new TrayManager(owner);
            manager.Initialize("The Connector Test", icon, visible: false);

            manager.Dispose();

            Assert.NotEqual(IntPtr.Zero, icon.Handle);
        }
        finally
        {
            icon.Dispose();
        }
    }
}
