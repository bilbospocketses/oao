using Microsoft.Playwright;
using oao.Web;
using static Microsoft.Playwright.Assertions;

namespace oao.E2E.Tests;

[Collection(BrowserCollection.Name)]
public sealed class SetupTests(Browser browser) : IDisposable
{
    private const string Name = "first-admin";
    private const string Password = "Test123!@#";

    private readonly InstallFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Setup_FromAnEmptyFolder_ToTheFirstSignIn()
    {
        string key;
        await using (var host = new AppHost(_folder))
            key = await RunSetupAsync(host);

        // The app asks for a restart after setup. This is the restart: a new host on the same folder.
        await using (var host = new AppHost(_folder))
        {
            var page = await browser.OpenAsync(host.Address);
            await page.SignInAsync(Name, Password, key);
            await page.Context.CloseAsync();
        }

        Assert.True(File.Exists(Path.Combine(_folder.Data, "oao.db")));
        Assert.False(File.Exists(_folder.FirstDatabase), "The restart must remove the database setup started with.");
    }

    /// <summary>Goes through all seven steps. Returns the key for the 6-digit codes.</summary>
    private async Task<string> RunSetupAsync(AppHost host)
    {
        var page = await browser.OpenAsync(host.Address);

        await ExpectStepAsync(page, 1);
        await page.Live("#setup-root-dir").FillAsync(_folder.Data);
        await page.Button("Next").ClickAsync();

        await ExpectStepAsync(page, 2);
        await page.Button("Next").ClickAsync();

        await ExpectStepAsync(page, 3);
        await page.GetByLabel("Run on CPU (no graphics card)").CheckAsync();
        await page.Button("Download Docker Image (about 3 GB on disk)").ClickAsync();
        await host.Downloads.WhenPullStarts(PlatformDefaults.DefaultCpuImageTag)
            .WaitAsync(TimeSpan.FromMilliseconds(Browser.HangGuardMs));
        host.Downloads.AddPullOutput("Pulling the first layer");
        await Expect(page.GetByText("Pulling the first layer")).ToBeVisibleAsync();
        host.Downloads.FinishPull();
        await page.Button("Next").ClickAsync();

        await ExpectStepAsync(page, 4);
        await page.Button("Generate").ClickAsync();
        await page.GetByLabel("I have saved this key").CheckAsync();
        await page.Button("Next").ClickAsync();

        await ExpectStepAsync(page, 5);
        await page.Locator("#setup-admin-username").FillAsync(Name);
        await page.Locator("#setup-admin-display-name").FillAsync("First Admin");
        await page.Locator("#setup-admin-password").FillAsync(Password);
        await page.Locator("#setup-admin-confirm-password").FillAsync(Password);
        await page.Button("Next").ClickAsync();

        await ExpectStepAsync(page, 6);
        var key = await page.Locator("#setup-totp-manual-key").InputValueAsync();
        await page.Locator("#setup-totp-code").FillAsync(Totp.Code(key));
        await page.Button("Complete Setup").ClickAsync();

        await ExpectStepAsync(page, 7);
        await Expect(page.GetByText("Database encryption: Enabled")).ToBeVisibleAsync();
        await page.Context.CloseAsync();
        return key;
    }

    private static Task ExpectStepAsync(IPage page, int step) =>
        Expect(page.GetByText($"Step {step} of 7")).ToBeVisibleAsync();
}
