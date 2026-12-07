using Microsoft.VisualBasic.FileIO;
using System.Text.RegularExpressions;

namespace TheConnectorApp;

internal sealed class TailEntry
{
    public string Tail { get; }
    public string Serial { get; }
    public string Ip { get; }
    public string Category { get; }
    public string AssetId { get; }                            // 2026-05-11 (v7.0.7): new
    public string DeviceStatus { get; }
    public string ReservationPlane { get; }
    public string ShipDestination { get; }
    public string VisibleTail => TailIsSentinel(Tail) && !string.IsNullOrEmpty(AssetId) ? AssetId : Tail;
    public string DestinationTail => !string.IsNullOrEmpty(ShipDestination) ? ShipDestination : ReservationPlane;
    public string AssignmentDetails
    {
        get
        {
            var details = new List<string>();
            if (DeviceStatus.Equals("In-Transit", StringComparison.OrdinalIgnoreCase)
                || DeviceStatus.Equals("In Transit", StringComparison.OrdinalIgnoreCase)
                || (DeviceStatus.Equals("Reserved", StringComparison.OrdinalIgnoreCase) && ReservationPlane.Length == 0))
                details.Add(DeviceStatus);
            if (ShipDestination.Length > 0) details.Add($"Ship to: {ShipDestination}");
            if (ReservationPlane.Length > 0) details.Add($"Reserved: {ReservationPlane}");
            return string.Join("; ", details);
        }
    }
    public bool IsSnSerial => IsValidSnSerialString(Serial);
    public string Display
    {
        get
        {
            // Unassigned (N/A), SN-Orphan and Rochester rows use AssetId
            // in the visible tail position.
            // Identity stays on Tail; this is presentation only. Empty
            // AssetId (test CSV missing the column) falls back to the
            // literal tail.
            var visibleTail = VisibleTail;

            // 2026-05-10 (v7.0.5): treat "N/A" serial as blank — Rochester /
            // Field Storage rows literally carry "N/A" in the SN column and
            // displaying "Rochester-Office - N/A" is noise. The empty-serial
            // case still collapses the dash too.
            var serialPart = string.IsNullOrWhiteSpace(Serial)
                || string.Equals(Serial, "N/A", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : $" - {Serial}";
            var aircardPart = !string.IsNullOrWhiteSpace(Category) && Category.Contains("air card", StringComparison.OrdinalIgnoreCase)
                ? " (Aircard)"
                : string.Empty;
            var details = AssignmentDetails;
            return $"{visibleTail}{serialPart}{aircardPart}" + (details.Length > 0 ? $" ({details})" : string.Empty);
        }
    }

    public TailEntry(string tail, string serial, string ip, string category, string assetId = "",
        string deviceStatus = "", string reservationPlane = "", string shipDestination = "")
    {
        Tail = tail;
        Serial = serial;
        Ip = ip;
        Category = category;
        // 2026-05-11 (v7.0.7): AssetId carries the CSV's per-row AssetID for
        // display-alias purposes (TailIsSentinel rows substitute it for Tail
        // in the visible label). Optional parameter so existing constructor
        // existing source call sites retain their defaults; missing CSV column falls back
        // to empty string and Display reverts to the literal tail.
        AssetId = assetId ?? string.Empty;
        DeviceStatus = deviceStatus.Trim();
        ReservationPlane = NormalizeDestinationTail(reservationPlane);
        ShipDestination = NormalizeDestinationTail(shipDestination);
    }

    public static List<TailEntry> LoadFromCsv(string csvPath)
    {
        if (!File.Exists(csvPath))
        {
            throw new FileNotFoundException("Could not find aircraft_ip_report.csv in the Reports folder next to the executable.", csvPath);
        }

        var entries = new List<TailEntry>();

        using var parser = new TextFieldParser(csvPath);
        parser.TextFieldType = FieldType.Delimited;
        parser.SetDelimiters(",");

        if (parser.EndOfData)
        {
            return entries;
        }

        var headers = parser.ReadFields() ?? Array.Empty<string>();
        int idxTail = GetIndex(headers, "AssociatedTailNumber");
        int idxSerial = GetIndex(headers, "AssociatedSerialNumber");
        int idxIp = GetIndex(headers, "IPAddress");
        int idxCategory = GetIndex(headers, "DeviceCategory");
        int idxAssetId = GetIndex(headers, "AssetID");          // 2026-05-11 (v7.0.7) — not required; -1 when absent
        int idxStatus = GetIndex(headers, "DeviceStatus");
        int idxReservation = GetIndex(headers, "ReservationPlane");
        int idxShipDestination = GetIndex(headers, "ShipDestination");
        if (idxShipDestination < 0) idxShipDestination = GetIndex(headers, "Ship Destination (Location)");

        var missing = new List<string>();
        if (idxTail < 0) missing.Add("AssociatedTailNumber");
        if (idxIp < 0) missing.Add("IPAddress");
        if (missing.Count > 0)
        {
            throw new InvalidDataException($"Missing required column(s) in aircraft_ip_report.csv: {string.Join(", ", missing)}");
        }

        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields();
            if (fields is null)
            {
                continue;
            }

            string tail = GetField(fields, idxTail);
            string serial = GetField(fields, idxSerial);
            string ip = GetField(fields, idxIp);
            string category = GetField(fields, idxCategory);
            string assetId = GetField(fields, idxAssetId);  // 2026-05-11 (v7.0.7); "" when column missing

            var tailTrimmed = tail.Trim();
            if (tailTrimmed.Length == 0 || string.Equals(tailTrimmed, "N/A", StringComparison.OrdinalIgnoreCase))
            {
                // Keep unassigned devices addressable by their per-row AssetID.
                // A common sentinel retains the existing per-tab (tail, IP) identity.
                if (string.IsNullOrWhiteSpace(assetId) || assetId.Trim().Equals("N/A", StringComparison.OrdinalIgnoreCase)) continue;
                tailTrimmed = "N/A";
            }
            if (string.IsNullOrWhiteSpace(ip)) continue;

            entries.Add(new TailEntry(
                tailTrimmed,
                serial.Trim(),
                ip.Trim(),
                category?.Trim() ?? string.Empty,
                assetId.Trim(),
                GetField(fields, idxStatus),
                GetField(fields, idxReservation),
                GetField(fields, idxShipDestination)));
        }

        // 2026-05-10 (v7.0.5): bucket-based sort — normal-tail rows first
        // (SN-* serials, then non-SN), then SN-Orphan rows (devices with no
        // tail assigned in Quickbase but a real serial), then Rochester /
        // Field Storage rows at the very bottom.
        //
        // 2026-05-11 (v7.0.8): within sentinel buckets only, also sort by
        // Category (groups Rochester Air Cards together, WiFi Routers
        // together) and then by AssetID for stable within-group ordering.
        // The conditional sort keys evaluate to empty / 0 for non-sentinel
        // rows so they're no-ops there — existing non-sentinel sort is
        // untouched.
        //
        // 2026-05-11 (v7.0.9): Air Cards sort AFTER everything else within
        // the sentinel bucket (user preference — routers used more often,
        // aircards belong at the bottom). The "isAircard 0/1" key sits in
        // front of the Category alphabetical key so the two-tier ordering
        // is "non-aircard categories first (alphabetical), then aircard".
        return entries
            .OrderBy(SortBucket)
            .ThenBy(e => TailIsSentinel(e.Tail)
                && !string.IsNullOrEmpty(e.Category)
                && e.Category.Contains("air card", StringComparison.OrdinalIgnoreCase)
                ? 1 : 0)
            .ThenBy(e => TailIsSentinel(e.Tail) ? (e.Category ?? string.Empty) : string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(e => IsValidSnSerialString(e.Serial))
            .ThenBy(e => e.Serial, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Tail, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => TailIsSentinel(e.Tail) ? (e.AssetId ?? string.Empty) : string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // 2026-05-11 (v7.0.7): Canonical "this tail is non-informative" predicate.
    // Includes N/A devices with no assigned tail. Consulted by SortBucket
    // (bucket assignment) and Display (AssetID-aliasing decision). A future
    // sentinel pattern (e.g., "Lab-*") gets added here in one place and the
    // call sites continue to work without modification.
    internal static bool TailIsSentinel(string tail)
    {
        if (string.IsNullOrEmpty(tail)) return false;
        return tail.Trim().Equals("N/A", StringComparison.OrdinalIgnoreCase)
            || tail.StartsWith("SN-Orphan", StringComparison.OrdinalIgnoreCase)
            || tail.Contains("rochester", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDestinationTail(string value)
    {
        var tail = value.Trim().ToUpperInvariant();
        // Shipping locations may be offices, airports, or street addresses.
        // Only recognizable aircraft registrations are shown as destination tails.
        return Regex.IsMatch(tail, @"\A(?:N[0-9]{1,5}[A-Z]{0,2}|[A-Z]{1,2}-[A-Z0-9]{3,5})\z", RegexOptions.CultureInvariant)
            ? tail : string.Empty;
    }

    // Lower bucket = higher in the dropdown.
    //   0 = normal aircraft / device row (non-sentinel)
    //   1 = SN-Orphan (CSV literally carries tail "SN-Orphan" — device has a
    //       real serial but is not yet assigned to a tail in Quickbase)
    //   2 = Unassigned / Rochester / Field Storage hardware
    //
    // 2026-05-11 (v7.0.7): early-returns through TailIsSentinel so the
    // sentinel-membership rule has one home. Bucket disambiguation
    // (SN-Orphan vs Rochester) stays inline because it's specific to
    // ordering, not membership.
    private static int SortBucket(TailEntry e)
    {
        if (!TailIsSentinel(e.Tail)) return 0;
        return e.Tail.StartsWith("SN-Orphan", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }

    // Canonical "this serial denotes a Pacific/SSH device" predicate. Anywhere
    // that today branches on "starts with SN-" must call through this — sort,
    // edit-commit composition, and override classification. The contract is:
    //   trimmed serial matches the regex ^SN-\d+$ (ASCII '0'-'9' only)
    // Hits:
    //   "SN-005", "SN-1", "SN-123456"  → true
    // Misses:
    //   "", "N/A", "SN-", "SN-foo", "ABC123", "SN-٥" (Arabic-Indic 5),
    //   whitespace → false
    internal static bool IsValidSnSerialString(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        var trimmed = serial.Trim();
        if (trimmed.Length < 4) return false;            // need "SN-" + ≥1 digit
        if (!trimmed.StartsWith("SN-", StringComparison.OrdinalIgnoreCase)) return false;
        // ASCII digits only — char.IsDigit would accept non-ASCII digit forms
        // (Arabic-Indic, Devanagari, etc.) which the SN convention does not allow.
        for (int i = 3; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    internal static int GetIndex(IReadOnlyList<string> headers, string name)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            if (string.Equals(headers[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    internal static string GetField(IReadOnlyList<string> fields, int index)
    {
        if (index < 0 || index >= fields.Count) return string.Empty;
        return fields[index] ?? string.Empty;
    }
}
