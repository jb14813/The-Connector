using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

public class ProjectDependencyTests
{
    [Fact]
    public void WebView2DependencyIsRestoreOwnedAndWinFormsOnly()
    {
        var project = LoadProjectFile();
        var ns = project.Root?.Name.Namespace ?? XNamespace.None;

        var webView2Package = project
            .Descendants(ns + "PackageReference")
            .SingleOrDefault(reference =>
                string.Equals((string?)reference.Attribute("Include"), "Microsoft.Web.WebView2", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(webView2Package);
        Assert.Equal("1.0.3719.77", (string?)webView2Package.Attribute("Version"));

        var manualWebView2References = project
            .Descendants()
            .Attributes("Include")
            .Select(attribute => attribute.Value)
            .Where(value => value.Contains(@"packages\WebView2", StringComparison.OrdinalIgnoreCase)
                || value.Contains("packages/WebView2", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(manualWebView2References);

        var removesWpfReference = project
            .Descendants(ns + "Reference")
            .Any(reference =>
                string.Equals((string?)reference.Attribute("Remove"), "@(Reference)", StringComparison.Ordinal)
                && string.Equals(
                    (string?)reference.Attribute("Condition"),
                    "'%(Reference.Filename)' == 'Microsoft.Web.WebView2.Wpf'",
                    StringComparison.Ordinal));

        Assert.True(removesWpfReference);
    }

    private static XDocument LoadProjectFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "The Connector.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return XDocument.Load(Path.Combine(directory.FullName, "TheConnectorApp", "TheConnectorApp.csproj"));
    }
}
