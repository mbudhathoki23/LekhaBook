using Bunit;
using RudhraLekha.UI.Pages.Import;

namespace RudhraLekha.UI.Tests;

public sealed class ImportOfflineTests : ComponentTestContext
{
    /// <summary>The server reads the file, so without an account there is nobody to read it and it must not be sent.</summary>
    [Fact]
    public void Books_kept_only_on_the_device_explain_the_account_instead_of_offering_a_file()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(new FakeSession(isLocalMode: true), new HttpClientHandler());

        var page = Render<ImportData>();

        Assert.Empty(page.FindAll("#import-file"));
        Assert.Contains("online account", page.Find(".import-needs-account").TextContent, StringComparison.Ordinal);
        Assert.Equal("upgrade", page.Find(".import-needs-account a").GetAttribute("href"));
    }
}
