using Microsoft.VisualBasic.FileIO;

namespace TheConnectorApp.CopyStations;

// Owns the copy_station_info.csv schema. Deliberately separate from
// TailEntry.LoadFromCsv: different columns, different identity ((DeviceName, IP)
// instead of tail/serial), and all-or-nothing validation so a partial file can
// never replace a known-good inventory (spec §6.2, §11).
internal static class CopyStationCsvParser
{
    private static readonly string[] RequiredColumns =
    [
        "Location Code", "Location", "Device Type", "Device Name", "IP Address", "Remote Access"
    ];

    // Whitelist for the Remote Access column (spec §6.2). SSH (v7.11.9) marks a
    // copy station with no VNC server; RDP and VNC stay informational.
    private static readonly string[] AllowedRemoteAccess = ["RDP", "VNC", "SSH"];

    public static List<CopyStationEntry> Load(string csvPath)
    {
        if (!File.Exists(csvPath))
        {
            throw new FileNotFoundException("Could not find copy_station_info.csv beside the aircraft report.", csvPath);
        }

        using var parser = new TextFieldParser(csvPath);
        parser.TextFieldType = FieldType.Delimited;
        parser.SetDelimiters(",");
        parser.HasFieldsEnclosedInQuotes = true; // "St. George, UT" carries a comma

        if (parser.EndOfData)
        {
            throw new InvalidDataException("copy_station_info.csv is empty.");
        }

        var headers = (parser.ReadFields() ?? Array.Empty<string>())
            .Select(header => header.Trim())
            .ToArray();
        var indexes = new int[RequiredColumns.Length];
        var missing = new List<string>();
        for (int column = 0; column < RequiredColumns.Length; column++)
        {
            indexes[column] = TailEntry.GetIndex(headers, RequiredColumns[column]); // case-insensitive
            if (indexes[column] < 0)
            {
                missing.Add(RequiredColumns[column]);
            }
        }

        if (missing.Count > 0)
        {
            throw new InvalidDataException(
                $"Missing required column(s) in copy_station_info.csv: {string.Join(", ", missing)}");
        }

        var entries = new List<CopyStationEntry>();
        // (DeviceName, IP) is the stable identity. Conflicting duplicates reject
        // the whole file rather than silently picking one (spec §6.2).
        var ipByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nameByIp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int rowNumber = 1; // header is row 1; first data row reports as row 2
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields();
            rowNumber++;
            if (fields is null)
            {
                continue;
            }

            var values = new string[RequiredColumns.Length];
            for (int column = 0; column < RequiredColumns.Length; column++)
            {
                values[column] = TailEntry.GetField(fields, indexes[column]).Trim();
                if (values[column].Length == 0)
                {
                    throw new InvalidDataException(
                        $"copy_station_info.csv row {rowNumber}: '{RequiredColumns[column]}' is blank.");
                }
            }

            var entry = new CopyStationEntry(values[0], values[1], values[2], values[3], values[4], values[5]);
            if (!IsStrictIpv4(entry.Ip))
            {
                throw new InvalidDataException(
                    $"copy_station_info.csv row {rowNumber}: 'IP Address' '{entry.Ip}' is not a valid IPv4 address.");
            }

            if (!AllowedRemoteAccess.Contains(entry.RemoteAccess, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"copy_station_info.csv row {rowNumber}: 'Remote Access' must be RDP, VNC or SSH.");
            }

            if (ipByName.TryGetValue(entry.DeviceName, out var existingIp)
                && !string.Equals(existingIp, entry.Ip, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"copy_station_info.csv row {rowNumber}: device '{entry.DeviceName}' already listed with a different IP.");
            }

            if (nameByIp.TryGetValue(entry.Ip, out var existingName)
                && !string.Equals(existingName, entry.DeviceName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"copy_station_info.csv row {rowNumber}: IP '{entry.Ip}' already listed for a different device.");
            }

            if (ipByName.ContainsKey(entry.DeviceName))
            {
                continue; // exact duplicate row (same name, same IP): keep the first
            }

            ipByName[entry.DeviceName] = entry.Ip;
            nameByIp[entry.Ip] = entry.DeviceName;
            entries.Add(entry);
        }

        if (entries.Count == 0)
        {
            // Header-only is a failure on purpose: the refresh service keeps the
            // last good snapshot when the parser throws (spec §6.3).
            throw new InvalidDataException("copy_station_info.csv has no device rows.");
        }

        return Sort(entries);
    }

    // Deterministic order (spec §5.2): location code, then Windows workstation
    // before Copy station before anything else, then device type text, device
    // name, and IP for ties.
    public static List<CopyStationEntry> Sort(IEnumerable<CopyStationEntry> entries) =>
        entries
            .OrderBy(entry => entry.LocationCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => DeviceTypeRank(entry.DeviceType))
            .ThenBy(entry => entry.DeviceType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Ip, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int DeviceTypeRank(string deviceType)
    {
        if (string.Equals(deviceType, "Windows workstation", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(deviceType, "Copy station", StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    // IPAddress.TryParse accepts "10.32.4" (as 10.32.0.4) and IPv6; the
    // inventory must be four dotted decimal octets.
    private static bool IsStrictIpv4(string text)
    {
        var parts = text.Split('.');
        if (parts.Length != 4) return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.Length > 3 || !part.All(char.IsAsciiDigit)) return false;
            if (int.Parse(part) > 255) return false;
        }

        return true;
    }
}
