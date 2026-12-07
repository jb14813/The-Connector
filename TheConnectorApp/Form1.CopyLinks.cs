using System.Diagnostics;
using TheConnectorApp.CopyStations;
using TheConnectorApp.Services;

namespace TheConnectorApp;

// 2026-09-10 (v7.11.3): the Copy tab's quick link to Beaver. It shows for
// either station type once one is selected, in the first quick-link slot,
// which the hidden DPL button leaves free. It is built in code so
// Form1.Designer.cs is untouched; UpdateQuickLinkButtons owns its visibility.
// 2026-09-11 (v8.0.2): the Guide link and its Atlassian logo are gone. The
// owner dropped them because the Confluence page moves too often.
public partial class Form1
{
    private Button? _copyBeaverButton;
    // 2026-09-10 (v7.11.4): its icon, disposed with the other quick-link icons.
    private Image? _copyBeaverIcon;

    private void BuildCopyLinkButtons()
    {
        _copyBeaverButton = CreateCopyLinkButton("Beaver", CopyStationLinks.BeaverUrl);
        PlaceCopyLinkButtons();
        LoadCopyLinkIcons();
        ApplyCopyLinkIcons();
    }

    private Button CreateCopyLinkButton(string text, string url)
    {
        var button = new Button
        {
            Text = text,
            UseVisualStyleBackColor = true,
            Visible = false
        };
        button.Click += (_, _) => OpenCopyStationLink(text, url);
        mainPanel.Controls.Add(button);
        return button;
    }

    // Copies the DPL bounds, so the link follows the quick-link row through
    // the compact layout and DPI changes (ApplyMainLayout calls this).
    private void PlaceCopyLinkButtons()
    {
        if (_copyBeaverButton is not null) _copyBeaverButton.Bounds = dplButton.Bounds;
    }

    // 2026-09-10 (v7.11.4): the same style as the other quick-link icons, a
    // 12 px glyph left of centered text; ApplyDpiChangedLayout reloads it.
    // A missing file leaves the button text-only, like the others.
    private void LoadCopyLinkIcons()
    {
        LoadCopyLinkIcon(ref _copyBeaverIcon, "Beaver.png");
    }

    private void LoadCopyLinkIcon(ref Image? icon, string fileName)
    {
        var path = Path.Combine(AppPaths.BaseDirectory, "Assets", fileName);
        if (!File.Exists(path)) return;
        ReplaceOwnedIcon(
            ref icon,
            () =>
            {
                using var img = Image.FromFile(path);
                int targetHeight = ScaleLogical(12);
                // Capped like FlightAware so the wider Beaver glyph stays small.
                int targetWidth = Math.Min(ScaleLogical(14),
                    Math.Max(ScaleLogical(10), img.Width * targetHeight / img.Height));
                return new Bitmap(img, new Size(targetWidth, targetHeight));
            },
            ex => AssistantLogger.Error($"Failed to load {fileName} icon", ex));
    }

    private void ApplyCopyLinkIcons()
    {
        ApplyCopyLinkIcon(_copyBeaverButton, _copyBeaverIcon);
    }

    private void ApplyCopyLinkIcon(Button? button, Image? icon)
    {
        if (button is null || icon is null) return;
        button.Image = icon;
        button.ImageAlign = ContentAlignment.MiddleLeft;
        button.TextImageRelation = TextImageRelation.Overlay;
        button.TextAlign = ContentAlignment.MiddleCenter;
        button.Padding = new Padding(ScaleLogical(12), 0, 0, 0);
    }

    // Default browser, like Meridian: alpha is an internal host that the
    // in-app WebView2 cannot reach. The process launcher shows any failure.
    private void OpenCopyStationLink(string name, string url)
    {
        if (_processLauncher.LaunchProcess(new ProcessStartInfo { FileName = url, UseShellExecute = true }, $"{name} Launch Failed"))
        {
            AssistantLogger.Info($"Opening {name} {url}");
        }
    }
}
