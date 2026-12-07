using System.Reflection;
using System.Windows.Forms;
using TheConnectorApp;
using TheConnectorApp.CopyStations;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class CopyStationFormTests
{
    [StaFact]
    public void Widths_UsePreferredCopyWidthAndSharedMinimum()
    {
        using var form = new CopyStationForm();
        Assert.Equal(FleetTrackerViewLayout.Scale(CopyStationViewLayout.PreferredLogicalWidth, form.DeviceDpi), form.GetPreferredWidth(form.DeviceDpi));
        Assert.Equal(FleetTrackerViewLayout.Scale(FleetTrackerDockGeometry.MinimumSidecarWidth, form.DeviceDpi), form.GetMinimumWidth(form.DeviceDpi));
    }

    [StaFact]
    public void SingleClickOnDeviceLine_HighlightsWithoutRequestingSelection()
    {
        using var form = new CopyStationForm();
        form.UpdateSnapshot(CopyStationViewLayoutTests.NineRowSnapshot());
        int requested = 0;
        form.SelectionRequested += _ => requested++;

        Mouse(form, "OnMouseDown", LineY(form, 1));

        Assert.Equal("buy-imgwork01", Selected(form)?.DeviceName);
        Assert.Equal(0, requested);
    }

    [StaFact]
    public void ClickOnHeaderLine_DoesNothing()
    {
        using var form = new CopyStationForm();
        form.UpdateSnapshot(CopyStationViewLayoutTests.NineRowSnapshot());
        int requested = 0;
        form.SelectionRequested += _ => requested++;

        Mouse(form, "OnMouseDown", LineY(form, 0));
        Mouse(form, "OnMouseDoubleClick", LineY(form, 0));

        Assert.Null(Selected(form));
        Assert.Equal(0, requested);
    }

    [StaFact]
    public void DoubleClickOnDeviceLine_RaisesSelectionWithThatEntry()
    {
        using var form = new CopyStationForm();
        form.UpdateSnapshot(CopyStationViewLayoutTests.NineRowSnapshot());
        CopyStationEntry? requested = null;
        form.SelectionRequested += entry => requested = entry;

        Mouse(form, "OnMouseDoubleClick", LineY(form, 2)); // BUY copy station

        Assert.Equal("hw-copy-station-07", requested?.DeviceName);
    }

    [StaFact]
    public void SnapshotRefresh_WithNewEntryObjects_ClearsStaleHighlight()
    {
        using var form = new CopyStationForm();
        form.UpdateSnapshot(CopyStationViewLayoutTests.NineRowSnapshot());
        Mouse(form, "OnMouseDown", LineY(form, 1));
        Assert.NotNull(Selected(form));

        form.UpdateSnapshot(CopyStationViewLayoutTests.NineRowSnapshot()); // fresh objects = inventory reload

        Assert.Null(Selected(form));
    }

    [StaFact]
    public void ClearSelectionHighlight_ClearsSelected()
    {
        using var form = new CopyStationForm();
        form.UpdateSnapshot(CopyStationViewLayoutTests.NineRowSnapshot());
        Mouse(form, "OnMouseDown", LineY(form, 1));

        form.ClearSelectionHighlight();

        Assert.Null(Selected(form));
    }

    [StaFact]
    public void UnavailableState_IsExposedForPainting()
    {
        using var form = new CopyStationForm();
        form.SetInventoryUnavailable(true);
        Assert.True((bool)typeof(CopyStationForm).GetField("_inventoryUnavailable", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!);
        form.SetInventoryUnavailable(false);
        Assert.False((bool)typeof(CopyStationForm).GetField("_inventoryUnavailable", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!);
    }

    private static int LineY(CopyStationForm form, int line) =>
        FleetTrackerViewLayout.Margin(form.DeviceDpi) + line * FleetTrackerViewLayout.RowHeight(form.DeviceDpi) + 1;

    private static void Mouse(CopyStationForm form, string method, int y) =>
        typeof(CopyStationForm)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(form, [new MouseEventArgs(MouseButtons.Left, 1, 30, y, 0)]);

    private static CopyStationEntry? Selected(CopyStationForm form) =>
        typeof(CopyStationForm)
            .GetField("_selectedEntry", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(form) as CopyStationEntry;
}
