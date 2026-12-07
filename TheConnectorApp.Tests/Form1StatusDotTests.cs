using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Forms;
using TheConnectorApp;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests;

// v7.11.7: the Quickbase and Asset Panda status dots next to Settings are drawn
// like the Fleet Tracker's: a smooth filled circle with a thin dark ring.
[Collection(CredentialStoreTestCollection.Name)]
public sealed class Form1StatusDotTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    [Fact]
    public void DrawStatusDot_IsASmoothFilledCircle()
    {
        var background = SystemColors.Control;
        using var bitmap = Draw(Color.SeaGreen, background);

        // Round: the corners show the background, not the dot.
        Assert.Equal(background.ToArgb(), bitmap.GetPixel(0, 0).ToArgb());
        Assert.Equal(background.ToArgb(), bitmap.GetPixel(11, 11).ToArgb());
        // Filled with the state colour.
        Assert.Equal(Color.SeaGreen.ToArgb(), bitmap.GetPixel(5, 5).ToArgb());
        // Smooth: anti-aliasing leaves blended shades along the edge.
        var shades = new HashSet<int>();
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                shades.Add(bitmap.GetPixel(x, y).ToArgb());
            }
        }

        Assert.True(shades.Count >= 6, $"only {shades.Count} shades: the edge is not anti-aliased");
    }

    [Fact]
    public void DrawStatusDot_HasAThinDarkRing()
    {
        // With the fill the same as the background, only the ring shows.
        var background = SystemColors.Control;
        using var bitmap = Draw(background, background);

        var edge = bitmap.GetPixel(0, 5);
        Assert.True(edge.GetBrightness() < background.GetBrightness() - 0.1f, $"edge {edge} shows no dark ring");
        Assert.True(Math.Abs(edge.R - edge.G) <= 8 && Math.Abs(edge.G - edge.B) <= 8, $"edge {edge} is not a neutral grey");
        Assert.Equal(background.ToArgb(), bitmap.GetPixel(5, 5).ToArgb());
    }

    [StaFact(Timeout = 30_000)]
    public void StatusDots_ArePaintedCirclesNotClippedSquares()
    {
        using var form = CreateOffscreenForm();
        var mainPanel = Field<Panel>(form, "mainPanel");
        foreach (var name in new[] { "quickbaseStatusDot", "assetStatusDot" })
        {
            var dot = Field<Panel>(form, name);
            Invoke(form, "SetStatusDotColor", dot, Color.SeaGreen);

            // No jagged Region clip, and the square behind the circle matches the panel it sits on.
            Assert.Null(dot.Region);
            Assert.Equal(mainPanel.BackColor.ToArgb(), dot.BackColor.ToArgb());

            using var bitmap = new Bitmap(dot.Width, dot.Height);
            dot.DrawToBitmap(bitmap, new Rectangle(0, 0, dot.Width, dot.Height));
            Assert.Equal(mainPanel.BackColor.ToArgb(), bitmap.GetPixel(0, 0).ToArgb());
            Assert.Equal(Color.SeaGreen.ToArgb(), bitmap.GetPixel(dot.Width / 2, dot.Height / 2).ToArgb());
        }
    }

    private static Bitmap Draw(Color fill, Color background)
    {
        var bitmap = new Bitmap(12, 12, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        Form1.DrawStatusDot(g, new Rectangle(0, 0, 12, 12), fill, background);
        return bitmap;
    }

    private static Form1 CreateOffscreenForm()
    {
        var form = new Form1
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ShowInTaskbar = true
        };
        form.Show();
        Application.DoEvents();
        return form;
    }

    private static T Field<T>(Form1 form, string name) =>
        (T)(typeof(Form1).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 field '{name}' was not found.")).GetValue(form)!;

    private static object? Invoke(Form1 form, string method, params object[] args) =>
        (typeof(Form1).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 method '{method}' was not found."))
            .Invoke(form, args);
}
