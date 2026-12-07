using TheConnectorApp.CopyStations;
using Xunit;

namespace TheConnectorApp.Tests;

// v7.11.3: the Copy tab's quick links. 2026-09-11 (v8.0.2): the Guide link is
// gone, because its Confluence page moves too often, so Beaver is the only one.
public sealed class CopyStationLinksTests
{
    [Fact]
    public void Beaver_IsTheAlphaBeaverSite()
    {
        Assert.Equal("http://alpha/beaver/", CopyStationLinks.BeaverUrl);
    }
}
