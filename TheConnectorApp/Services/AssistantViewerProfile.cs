namespace TheConnectorApp.Services;

// The site a visible assistant window is opened for.
internal enum AssistantViewerSite
{
    Quickbase,
    AssetPanda,
    FlightAware
}

// How a visible assistant window's WebView2 profile is created.
// 2026-09-10 (v7.12.0): Asset Panda honours a search URL only on the first page
// load of a session, and every window used to share one profile (with the
// hidden login and with each other), so a new tail/SN opened on the previous
// result. Each Asset Panda window now gets its own in-memory (InPrivate)
// profile, seeded with the login cookies and discarded when it closes.
// Quickbase and FlightAware keep the shared profile they have always used.
internal sealed record AssistantViewerProfile(bool IsPrivate, string? ProfileName)
{
    public static AssistantViewerProfile Shared { get; } = new(false, null);

    public static AssistantViewerProfile For(AssistantViewerSite site) => site switch
    {
        // A fresh name per window: WebView2 keeps an InPrivate profile alive
        // until its last window closes, so two open windows sharing a name
        // would share one session again.
        AssistantViewerSite.AssetPanda => new(true, $"AssetPandaViewer-{Guid.NewGuid():N}"),
        _ => Shared,
    };
}
