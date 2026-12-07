using System;
using System.Drawing;
using Xunit;

namespace TheConnectorApp.Tests;

public class QuickLinkIconOwnershipTests
{
    [Fact]
    public void ReplaceOwnedIcon_PublishesOnlySuccessfulReplacement()
    {
        Image? current = new Bitmap(1, 1);
        var original = current;
        Bitmap? replacement = null;

        try
        {
            var failure = new InvalidOperationException("decode failed");
            Exception? reported = null;

            Form1.ReplaceOwnedIcon(
                ref current,
                () => throw failure,
                ex => reported = ex);

            Assert.Same(failure, reported);
            Assert.Same(original, current);
            Assert.Equal(1, original.Width);

            replacement = new Bitmap(2, 2);
            reported = null;

            Form1.ReplaceOwnedIcon(
                ref current,
                () => replacement,
                ex => reported = ex);

            Assert.Null(reported);
            Assert.Same(replacement, current);
            Assert.Throws<ArgumentException>(() => _ = original.Width);
        }
        finally
        {
            current?.Dispose();
            if (!ReferenceEquals(current, original))
                original.Dispose();
            if (replacement is not null && !ReferenceEquals(current, replacement))
                replacement.Dispose();
        }
    }
}
