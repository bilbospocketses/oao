using static Microsoft.Playwright.Assertions;

namespace oao.E2E.Tests;

public sealed class ReconnectTests(Browser browser) : InstalledAppTest(browser)
{
    [Fact]
    public async Task Reconnect_AfterADroppedConnection_ThePageAnswersAgain()
    {
        await SignInAsync();
        // Blazor's own notice, shown while the page has no connection.
        var reconnecting = Page.Locator("#components-reconnect-modal .components-reconnect-dialog");

        await Page.Context.SetOfflineAsync(true);
        await Expect(reconnecting).ToBeVisibleAsync();
        await Page.Context.SetOfflineAsync(false);
        await Expect(reconnecting).ToBeHiddenAsync();

        await Page.Button("Light").ClickAsync();
        await Expect(Page.Button("Dark")).ToBeVisibleAsync();
    }
}
