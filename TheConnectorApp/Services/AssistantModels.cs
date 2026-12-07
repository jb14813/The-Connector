namespace TheConnectorApp.Services;

internal sealed class TableConfig
{
    public string Name { get; set; } = string.Empty;
    public string DBID { get; set; } = string.Empty;
    public string ReportID { get; set; } = "1";
    public int? FilterFieldId { get; set; }
    public string? FilterOp { get; set; }
}

internal sealed class AppConfig
{
    public string QuickbaseRealm { get; set; } = string.Empty;
    public string LoginPath { get; set; } = string.Empty;
    public List<TableConfig> Tables { get; set; } = new();
}

internal sealed class AssetPandaConfig
{
    public string BaseUrl { get; set; } = string.Empty;
    public string LoginPath { get; set; } = "/users/sign_in";
    public string AppBaseUrl { get; set; } = string.Empty;
    // Tail / non-SN lookup — unchanged.
    public string SearchPath { get; set; } = "/locations?search_term={tail}#linked-changes-log-block";
    // 2026-06-08: SN-device lookup page. SN-### values route here (capture_systems)
    // instead of the tail SearchPath above. See device-identifier SN-separation spec.
    public string SnSearchPath { get; set; } = "/capture_systems?search_term={tail}";
    // 2026-06-08: AssetID-only spare-hardware lookup (Rochester / Field-Storage).
    // These devices aren't in Quickbase and have no serial; search by AssetID here.
    public string AssetItemsSearchPath { get; set; } = "/asset_items?search_term={tail}";
}
