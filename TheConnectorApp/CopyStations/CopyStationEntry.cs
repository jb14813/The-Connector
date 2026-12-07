namespace TheConnectorApp.CopyStations;

// One row of copy_station_info.csv. Immutable so monitor snapshots and panel
// highlight can rely on reference identity across refreshes (same pattern as
// TailEntry for Fleet). This is NOT a TailEntry: it never enters _allEntries
// or the aircraft dropdown. The handoff into a tab builds a separate override
// TailEntry from VisibleIdentifier + Ip (spec §8.1).
internal sealed class CopyStationEntry
{
    public CopyStationEntry(
        string locationCode,
        string location,
        string deviceType,
        string deviceName,
        string ip,
        string remoteAccess)
    {
        LocationCode = (locationCode ?? string.Empty).Trim();
        Location = (location ?? string.Empty).Trim();
        DeviceType = (deviceType ?? string.Empty).Trim();
        DeviceName = (deviceName ?? string.Empty).Trim();
        Ip = (ip ?? string.Empty).Trim();
        RemoteAccess = (remoteAccess ?? string.Empty).Trim();
    }

    public string LocationCode { get; }
    public string Location { get; }
    public string DeviceType { get; }
    public string DeviceName { get; }
    public string Ip { get; }

    // Validated to RDP/VNC/SSH by the parser. It never routes: the tab's
    // Windows-vs-Linux type comes from the empty-serial Penta seed plus the live
    // RDP-vs-SSH race (spec §8.4). Only SSH changes anything (IsSshOnly).
    public string RemoteAccess { get; }

    // 2026-09-10 (v7.11.9): Remote Access SSH marks a station with no VNC
    // server (the Rochester lab), so its Copy tab keeps VNC disabled.
    public bool IsSshOnly => string.Equals(RemoteAccess, "SSH", StringComparison.OrdinalIgnoreCase);

    // The tail text handed to the Connector tab (spec §5.3).
    public string VisibleIdentifier => $"{Location}-{DeviceType}";

    // Group header text in the Copy panel (spec §5.2).
    public string GroupHeader => $"{LocationCode} - {Location}";
}
