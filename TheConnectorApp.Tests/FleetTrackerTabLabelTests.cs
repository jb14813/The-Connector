using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Xunit;

namespace TheConnectorApp.Tests;

// v7.11.6: the Fleet and Copy side tabs spell their word down the strip in
// upright letters, one per row.
public sealed class FleetTrackerTabLabelTests
{
    [Fact]
    public void Fit_PicksTheLargestSizeWhoseStackFitsTheStrip()
    {
        // Five letters, each 0.5 em wide and 0.7 em tall, with 0.2 em gaps:
        // the 48 px length decides (4.3 em <= 48).
        float em = FleetTrackerTabForm.FitStackedLabelEm(
            letterInks: e => Letters(5, 0.5f * e, 0.7f * e),
            bandWidth: 10,
            bandLength: 48,
            gapPerEm: 0.2f);

        Assert.Equal(11f, em);
    }

    [Fact]
    public void Fit_IsLimitedByTheWidestLetter()
    {
        float em = FleetTrackerTabForm.FitStackedLabelEm(
            letterInks: e => Letters(2, 1f * e, 0.5f * e),
            bandWidth: 10,
            bandLength: 48,
            gapPerEm: 0.2f);

        Assert.Equal(10f, em);
    }

    [Fact]
    public void Fit_FallsBackToTheMinimumWhenNothingFits()
    {
        float em = FleetTrackerTabForm.FitStackedLabelEm(
            letterInks: e => Letters(5, e, 100f * e),
            bandWidth: 10,
            bandLength: 48,
            gapPerEm: 0.2f);

        Assert.Equal(6f, em);
    }

    [Fact]
    public void Layout_StacksUprightLettersTopToBottomAndCentresThem()
    {
        var slots = FleetTrackerTabForm.LayoutStackedLetters(
            new[] { new SizeF(6, 8), new SizeF(3, 9), new SizeF(6, 6) },
            new Rectangle(0, 0, 12, 60),
            gap: 2);

        // 8 + 9 + 6 plus two 2 px gaps = 27 px, centred in 60 px: the stack starts at 16.5.
        Assert.Equal(3, slots.Count);
        Assert.Equal(new RectangleF(3f, 16.5f, 6f, 8f), slots[0]);
        Assert.Equal(new RectangleF(4.5f, 26.5f, 3f, 9f), slots[1]);
        Assert.Equal(new RectangleF(3f, 37.5f, 6f, 6f), slots[2]);
    }

    [Fact]
    public void Fleet_IsSpelledDownTheStripInUprightLetters()
    {
        var letters = LetterBlobs("Fleet", 12, 60);

        Assert.Equal(5, letters.Count);
        // An upright 'l' is a tall, thin stroke; turned on its side it would be wide and flat.
        Assert.True(letters[1].Height > 2 * letters[1].Width, $"'l' ink {letters[1]} is not upright");
        AssertInsideAndCentred(letters, 12, 60);
    }

    [Fact]
    public void Copy_IsSpelledDownTheStripInUprightLetters()
    {
        var letters = LetterBlobs("Copy", 12, 60);

        Assert.Equal(4, letters.Count);
        AssertInsideAndCentred(letters, 12, 60);
    }

    [Fact]
    public void BothTabs_ShareOneLetterSize()
    {
        // The capitals F and C are the same height when both tabs share a size.
        var fleetF = LetterBlobs("Fleet", 12, 60)[0];
        var copyC = LetterBlobs("Copy", 12, 60)[0];

        Assert.InRange(copyC.Height - fleetF.Height, -1, 1);
    }

    [Fact]
    public void Letters_GrowWithTheStripAtHigherDpi()
    {
        var at100 = LetterBlobs("Fleet", 12, 60)[0];
        var at150 = LetterBlobs("Fleet", 18, 90)[0];

        Assert.True(at150.Height > at100.Height, $"150% 'F' {at150} is not larger than 100% 'F' {at100}");
    }

    private static IReadOnlyList<SizeF> Letters(int count, float width, float height)
    {
        var letters = new List<SizeF>();
        for (int i = 0; i < count; i++) letters.Add(new SizeF(width, height));
        return letters;
    }

    private static void AssertInsideAndCentred(IReadOnlyList<Rectangle> letters, int width, int height)
    {
        foreach (var letter in letters)
        {
            Assert.True(letter.Left >= 0 && letter.Right <= width, $"letter {letter} leaves the strip");
            Assert.InRange(letter.Left + letter.Width / 2f, width / 2f - 1.5f, width / 2f + 1.5f);
        }

        int top = letters[0].Top;
        int bottom = letters[letters.Count - 1].Bottom;
        Assert.True(top >= 3 && bottom <= height - 3, $"stack {top}..{bottom} reaches the rounded ends");
        Assert.InRange((top + bottom) / 2f, height / 2f - 1.5f, height / 2f + 1.5f);
    }

    // Draws the label white on black, then splits the lit pixels into letters:
    // runs of rows that contain ink, each with the columns its ink spans.
    private static List<Rectangle> LetterBlobs(string label, int width, int height)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Black);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            FleetTrackerTabForm.DrawVerticalLabel(
                g, label, new Rectangle(0, 0, width, height), Color.White,
                SystemFonts.SmallCaptionFont?.FontFamily ?? FontFamily.GenericSansSerif);
        }

        var blobs = new List<Rectangle>();
        int runTop = -1, left = width, right = -1;
        for (int y = 0; y <= height; y++)
        {
            int rowLeft = width, rowRight = -1;
            if (y < height)
            {
                for (int x = 0; x < width; x++)
                {
                    if (bitmap.GetPixel(x, y).GetBrightness() < 0.35f) continue;
                    rowLeft = Math.Min(rowLeft, x);
                    rowRight = Math.Max(rowRight, x);
                }
            }

            if (rowRight >= 0)
            {
                if (runTop < 0) runTop = y;
                left = Math.Min(left, rowLeft);
                right = Math.Max(right, rowRight);
            }
            else if (runTop >= 0)
            {
                blobs.Add(Rectangle.FromLTRB(left, runTop, right + 1, y));
                runTop = -1;
                left = width;
                right = -1;
            }
        }

        Assert.NotEmpty(blobs);
        return blobs;
    }
}
