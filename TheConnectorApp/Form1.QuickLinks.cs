using System.Diagnostics;
using TheConnectorApp.Services;

namespace TheConnectorApp;

public partial class Form1
{
    // 2026-04-29: Meridian portal lives behind the corporate VPN/LAN with
    // Microsoft 2FA. Always open in the user's default browser via
    // UseShellExecute=true — the in-app WebView2 doesn't carry the OS-level
    // SSO session and the user already has 2FA cached in their normal browser.
    private const string MeridianUrl =
        "https://apps.example.com/MERIDIAN_WEBSITE/Pilot%20Notification?";

    // Single source of truth for "which identifier does a quick-link send."
    // SN-attached devices look up by serial (SN-000); everything else keeps the
    // existing tail lookup. internal so the test assembly can call it directly
    // (it is pure — referencing Form1 here does not construct the form).
    // NOTE: asset-number (AssetID/sentinel) routing is intentionally NOT added
    // here — see the SN-separation spec, Future Work (Asset-Panda-only, may not
    // ship). Keeping this SN-or-tail means Quickbase is never affected by any
    // future Asset-Panda-specific asset-number routing.
    //
    // Validate AND return the trimmed serial: IsValidSnSerialString trims before
    // validating, so returning the raw e.Serial could leak surrounding
    // whitespace into the QB filter / AP search_term for an untrimmed serial.
    internal static string ResolveSearchIdentifier(TailEntry e)
    {
        var serial = e.Serial.Trim();
        return TailEntry.IsValidSnSerialString(serial) ? serial : e.Tail;
    }

    // AssetID-only device: a no-SN sentinel (Rochester / Field-Storage spare hardware)
    // identified by its AssetID. SN-Orphan is hard-excluded up front — it has a real
    // serial and stays a Quickbase + capture_systems device; excluding it explicitly
    // means malformed CSV data (e.g. an SN-Orphan row with a missing serial) can never
    // misclassify it as Asset-Panda-only and strip its Quickbase access.
    internal static bool IsAssetIdOnlyDevice(TailEntry e)
    {
        if (e.Tail.StartsWith("SN-Orphan", StringComparison.OrdinalIgnoreCase)) return false;
        return TailEntry.TailIsSentinel(e.Tail)
            && !TailEntry.IsValidSnSerialString(e.Serial)
            && !string.IsNullOrWhiteSpace(e.AssetId);
    }

    // Asset-Panda-specific search resolution: returns the value to search AND whether
    // it targets the asset_items page. AssetID-only devices search their (trimmed)
    // AssetID at asset_items; everything else reuses the shared SN-or-tail resolver and
    // the value-sniff in GetAssetSearchUrl (SN → capture_systems, tail → locations).
    internal static (string Value, bool AssetItems) ResolveAssetPandaSearch(TailEntry e)
        => IsAssetIdOnlyDevice(e)
            ? (e.AssetId.Trim(), true)
            : (ResolveSearchIdentifier(e), false);

    // Pure quick-link enablement policy — testable without WinForms.
    //   Qb          → DPL / EVMx / MXO / PCL
    //   Ap          → Asset Panda
    //   General     → Meridian
    //   Logs        → Logs (General AND a configured local path)
    //   FlightAware → FlightAware (General AND a real, non-sentinel tail number)
    // AssetID-only devices disable everything except Asset Panda. FlightAware
    // additionally requires a real aircraft tail — sentinels (SN-Orphan,
    // Rochester / Field-Storage) have no registration to track, so it stays off.
    internal static (bool Qb, bool Ap, bool General, bool Logs, bool FlightAware) ResolveQuickLinkEnablement(
        bool hasTailSelected, bool busy, bool qbReady, bool apReady,
        string? ftpLocalPath, TailEntry? currentEntry)
    {
        bool assetIdOnly = hasTailSelected
            && currentEntry is not null
            && IsAssetIdOnlyDevice(currentEntry);
        // A real tail = a selected, non-sentinel device. FlightAware tracks by
        // aircraft registration, so SN-Orphan / Rochester (and an unknown entry)
        // never qualify.
        bool hasRealTail = currentEntry is not null
            && !TailEntry.TailIsSentinel(currentEntry.Tail);

        bool qb          = hasTailSelected && !busy && qbReady && !assetIdOnly;
        bool ap          = hasTailSelected && !busy && apReady;   // AP unaffected by the restriction
        bool general     = hasTailSelected && !busy && !assetIdOnly;
        bool logs        = general && !string.IsNullOrWhiteSpace(ftpLocalPath);
        bool flightAware = general && hasRealTail;
        return (qb, ap, general, logs, flightAware);
    }

    private async Task LaunchQuickbaseAsync(string table)
    {
        if (!RequireTailSelected(out var selected, includeCurrent: true)) return;
        await _quickLinksModule!.LaunchQuickbaseAsync(table, ResolveSearchIdentifier(selected));
    }

    private async Task LaunchAssetPandaAsync()
    {
        if (!RequireTailSelected(out var selected, includeCurrent: true)) return;
        var (value, assetItems) = ResolveAssetPandaSearch(selected);
        await _quickLinksModule!.LaunchAssetPandaAsync(value, assetItems);
    }

    private async Task LaunchFlightAwareAsync()
    {
        if (!RequireTailSelected(out var selected, includeCurrent: true)) return;
        await _quickLinksModule!.LaunchFlightAwareAsync(selected.Tail);
    }

    private async void DplButton_Click(object? sender, EventArgs e)
    { try { await LaunchQuickbaseAsync("dpl"); } catch (Exception ex) { LogAndShowQuickLinkError("DPL", ex); } }

    private async void EvmxButton_Click(object? sender, EventArgs e)
    { try { await LaunchQuickbaseAsync("evmx"); } catch (Exception ex) { LogAndShowQuickLinkError("EVMx", ex); } }

    private async void MxoButton_Click(object? sender, EventArgs e)
    { try { await LaunchQuickbaseAsync("mxorder"); } catch (Exception ex) { LogAndShowQuickLinkError("MXO", ex); } }

    private async void PclButton_Click(object? sender, EventArgs e)
    { try { await LaunchQuickbaseAsync("pilotchecklist"); } catch (Exception ex) { LogAndShowQuickLinkError("PCL", ex); } }

    private async void AssetPandaButton_Click(object? sender, EventArgs e)
    { try { await LaunchAssetPandaAsync(); } catch (Exception ex) { LogAndShowQuickLinkError("AssetPanda", ex); } }

    private async void FlightAwareButton_Click(object? sender, EventArgs e)
    { try { await LaunchFlightAwareAsync(); } catch (Exception ex) { LogAndShowQuickLinkError("FlightAware", ex); } }

    private void MeridianButton_Click(object? sender, EventArgs e)
    {
        try
        {
            // UseShellExecute=true hands the URL to Windows so the OS opens
            // it with whatever default browser the user has — picks up their
            // existing Microsoft 2FA cookies and VPN routes.
            Process.Start(new ProcessStartInfo
            {
                FileName = MeridianUrl,
                UseShellExecute = true
            })?.Dispose();
            AssistantLogger.Info($"Opening Meridian {MeridianUrl}");
        }
        catch (Exception ex)
        {
            LogAndShowQuickLinkError("Meridian", ex);
        }
    }

    private void LogAndShowQuickLinkError(string name, Exception ex)
    {
        AssistantLogger.Error($"{name} launch failed", ex);
        _messagingModule.ShowError($"{name} Launch Failed", ex.Message);
    }

    private void UpdateQuickLinkButtons(bool hasTailSelected)
    {
        // 2026-09-09 (v7.9.2): a Copy selection is a real override TailEntry, so
        // callers pass true; the per-tab gate turns that into the no-tail branch
        // (hidden + disabled as one group). Read here, not at the five call
        // sites, so state-change, ready-callback, accept, clear and tab-switch
        // refreshes all honor it (spec §9).
        bool copyStationSelected = hasTailSelected && ActiveTabIsCopy;
        hasTailSelected = hasTailSelected && !ActiveTabIsCopy;

        // 2026-09-10 (v7.11.3): a Copy selection shows its own link, Beaver, in
        // the first quick-link slot instead. v8.0.2 dropped the Guide link.
        if (_copyBeaverButton is not null) _copyBeaverButton.Visible = copyStationSelected;

        bool qbReady = _quickLinksModule?.QbReady ?? false;
        bool apReady = _quickLinksModule?.ApReady ?? false;
        bool busy = _quickLinksModule?.IsBusy ?? false;
        var (enabledQb, enabledAp, enabledGeneral, enabledLogs, enabledFlightAware) = ResolveQuickLinkEnablement(
            hasTailSelected, busy, qbReady, apReady, _ftpLocalPath, _currentTailEntry);

        dplButton.Visible = hasTailSelected;
        evmxButton.Visible = hasTailSelected;
        mxoButton.Visible = hasTailSelected;
        pclButton.Visible = hasTailSelected;
        assetPandaButton.Visible = hasTailSelected;
        meridianButton.Visible = hasTailSelected;
        flightAwareButton.Visible = hasTailSelected;
        logsButton.Visible = hasTailSelected;

        dplButton.Enabled = enabledQb;
        evmxButton.Enabled = enabledQb;
        mxoButton.Enabled = enabledQb;
        pclButton.Enabled = enabledQb;
        assetPandaButton.Enabled = enabledAp;
        // Meridian needs no session warmup or credentials — enabled whenever a tail
        // is selected and we're not mid-launch, EXCEPT it greys out for AssetID-only
        // devices (folded into enabledGeneral).
        meridianButton.Enabled = enabledGeneral;
        // FlightAware tracks by aircraft registration, so it's disabled for any
        // device without a real (non-sentinel) tail — SN-Orphan, Rochester, etc.
        flightAwareButton.Enabled = enabledFlightAware;
        logsButton.Enabled = enabledLogs;
    }

    // Keep icon targets in the same logical coordinate system as the WinForms
    // DPI-scaled buttons.
    internal static void ReplaceOwnedIcon(
        ref Image? ownedIcon,
        Func<Image> createReplacement,
        Action<Exception> onError)
    {
        try
        {
            var replacement = createReplacement();
            var previous = ownedIcon;
            ownedIcon = replacement;
            previous?.Dispose();
        }
        catch (Exception ex)
        {
            onError(ex);
        }
    }

    private void LoadQuickbaseIcon()
    {
        var path = Path.Combine(AppPaths.BaseDirectory, "Assets", "qb.png");
        if (File.Exists(path))
        {
            ReplaceOwnedIcon(
                ref _qbIcon,
                () =>
                {
                    using var img = Image.FromFile(path);
                    // Scale down to a tiny glyph that can sit left of centered text without crowding.
                    int targetHeight = ScaleLogical(12);
                    int targetWidth = Math.Max(ScaleLogical(10), img.Width * targetHeight / img.Height);
                    return new Bitmap(img, new Size(targetWidth, targetHeight));
                },
                ex => AssistantLogger.Error("Failed to load Quickbase icon", ex));
        }
    }

    private void LoadAssetPandaIcon()
    {
        var path = Path.Combine(AppPaths.BaseDirectory, "Assets", "ap.png");
        if (File.Exists(path))
        {
            ReplaceOwnedIcon(
                ref _apIcon,
                () =>
                {
                    using var img = Image.FromFile(path);
                    int targetHeight = ScaleLogical(12);
                    int targetWidth = Math.Max(ScaleLogical(10), img.Width * targetHeight / img.Height);
                    return new Bitmap(img, new Size(targetWidth, targetHeight));
                },
                ex => AssistantLogger.Error("Failed to load AssetPanda icon", ex));
        }
    }

    private void LoadFlightAwareIcon()
    {
        var path = Path.Combine(AppPaths.BaseDirectory, "Assets", "flightaware.png");
        if (File.Exists(path))
        {
            ReplaceOwnedIcon(
                ref _flightAwareIcon,
                () =>
                {
                    using var img = Image.FromFile(path);
                    int targetHeight = ScaleLogical(11);
                    int targetWidth = Math.Max(ScaleLogical(10), img.Width * targetHeight / img.Height);
                    targetWidth = Math.Min(ScaleLogical(14), targetWidth);
                    return new Bitmap(img, new Size(targetWidth, targetHeight));
                },
                ex => AssistantLogger.Error("Failed to load FlightAware icon", ex));
        }
    }

    private void LoadMeridianIcon()
    {
        var path = Path.Combine(AppPaths.BaseDirectory, "Assets", "Meridian.png");
        if (File.Exists(path))
        {
            ReplaceOwnedIcon(
                ref _meridianIcon,
                () =>
                {
                    using var img = Image.FromFile(path);
                    int targetHeight = ScaleLogical(12);
                    int targetWidth = Math.Max(ScaleLogical(10), img.Width * targetHeight / img.Height);
                    return new Bitmap(img, new Size(targetWidth, targetHeight));
                },
                ex => AssistantLogger.Error("Failed to load Meridian icon", ex));
        }
    }

    private void ApplyQuickbaseIcons()
    {
        if (_qbIcon is null) return;
        void Apply(Button btn)
        {
            if (btn is null) return;
            btn.Image = _qbIcon;
            btn.ImageAlign = ContentAlignment.MiddleLeft;
            btn.TextImageRelation = TextImageRelation.Overlay;
            btn.TextAlign = ContentAlignment.MiddleCenter;
            btn.Padding = new Padding(ScaleLogical(12), 0, 0, 0);
        }

        Apply(dplButton);
        Apply(evmxButton);
        Apply(mxoButton);
        Apply(pclButton);
    }

    private void ApplyAssetPandaIcon()
    {
        if (_apIcon is null) return;
        if (assetPandaButton is null) return;
        assetPandaButton.Image = _apIcon;
        assetPandaButton.ImageAlign = ContentAlignment.MiddleLeft;
        assetPandaButton.TextImageRelation = TextImageRelation.Overlay;
        assetPandaButton.TextAlign = ContentAlignment.MiddleCenter;
        assetPandaButton.Padding = new Padding(ScaleLogical(14), 0, 0, 0);
    }

    private void ApplyFlightAwareIcon()
    {
        if (_flightAwareIcon is null) return;
        if (flightAwareButton is null) return;
        flightAwareButton.Image = _flightAwareIcon;
        flightAwareButton.ImageAlign = ContentAlignment.MiddleLeft;
        flightAwareButton.TextImageRelation = TextImageRelation.Overlay;
        flightAwareButton.TextAlign = ContentAlignment.MiddleCenter;
        flightAwareButton.Padding = new Padding(ScaleLogical(12), 0, 0, 0);
    }

    private void ApplyMeridianIcon()
    {
        if (_meridianIcon is null) return;
        if (meridianButton is null) return;
        meridianButton.Image = _meridianIcon;
        // Meridian's source PNG is 253×103 — at 12 px tall the icon renders
        // ~30 px wide (vs ~14 for FlightAware, ~11 for AP/QB). Overlay-mode
        // would glue that wider icon to the left edge and let the centered
        // text overlap it. ImageBeforeText treats icon+text as one group and
        // centers the whole group in the button so they don't touch and the
        // visual reads as "centered" like the smaller-icon buttons do.
        meridianButton.ImageAlign = ContentAlignment.MiddleCenter;
        meridianButton.TextImageRelation = TextImageRelation.ImageBeforeText;
        meridianButton.TextAlign = ContentAlignment.MiddleCenter;
        meridianButton.Padding = Padding.Empty;
    }

    private void UpdateAssistantIndicators()
    {
        static Color Grey() => Color.DarkGray;
        static Color Red() => Color.IndianRed;
        static Color Green() => Color.SeaGreen;

        if (_quickLinksModule is null)
        {
            SetStatusDotColor(quickbaseStatusDot, Grey());
            SetStatusDotColor(assetStatusDot, Grey());
            UpdateQuickLinkButtons(_currentTailEntry is not null);
            return;
        }

        var qbCreds = _quickLinksModule.HasQbCreds;
        var apCreds = _quickLinksModule.HasApCreds;
        // Dots reflect whether the quick-link is ready to click, not the
        // hidden WebView's transient IsReady flag. The hidden session can be
        // repaired on the next QB/AP click; unrelated saves must not repaint a
        // previously usable link red just because the hidden session is stale.
        var qbHealthy = _quickLinksModule.QbIndicatorHealthy;
        var apHealthy = _quickLinksModule.ApIndicatorHealthy;

        // 2026-09-10 (v7.11.7): the state colour is painted as a circle (Form1.StatusDots.cs).
        SetStatusDotColor(quickbaseStatusDot, qbCreds ? (qbHealthy ? Green() : Red()) : Grey());
        SetStatusDotColor(assetStatusDot, apCreds ? (apHealthy ? Green() : Red()) : Grey());
        UpdateQuickLinkButtons(_currentTailEntry is not null);
    }
}
