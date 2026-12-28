using Microsoft.Playwright;

namespace oao.E2E.Tests;

/// <summary>One headless Chromium for all tests. They share a collection, so they run one after another.</summary>
public sealed class Browser : IAsyncLifetime
{
    /// <summary>Only a hang guard. Every wait ends on its event.</summary>
    internal const float HangGuardMs = 120_000;

    private IPlaywright _playwright = null!;
    private IBrowser _browser = null!;

    public async Task InitializeAsync()
    {
        Assertions.SetDefaultExpectTimeout(HangGuardMs);
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync();
    }

    public async Task DisposeAsync()
    {
        await _browser.DisposeAsync();
        _playwright.Dispose();
    }

    /// <summary>Opens a page in a browser context of its own, so with no cookies.</summary>
    internal async Task<IPage> OpenAsync(string address)
    {
        var context = await _browser.NewContextAsync(new() { BaseURL = address });
        context.SetDefaultTimeout(HangGuardMs);
        // The style sheet from the internet must not decide a test.
        await context.RouteAsync(url => !url.StartsWith(address, StringComparison.Ordinal), route => route.AbortAsync());
        // Marks what the server sent as plain HTML. See PageExtensions.Live.
        await context.AddInitScriptAsync("""
            document.addEventListener('DOMContentLoaded', () => {
                document.querySelectorAll('body *').forEach(e => e.setAttribute('data-prerendered', ''));
                document.documentElement.setAttribute('data-marked', '');
            });
            """);
        var page = await context.NewPageAsync();
        await page.GotoAsync("/");
        return page;
    }
}

[CollectionDefinition(Name)]
public sealed class BrowserCollection : ICollectionFixture<Browser>
{
    public const string Name = "Browser";
}
