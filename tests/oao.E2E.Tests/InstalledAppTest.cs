using Microsoft.Playwright;

namespace oao.E2E.Tests;

/// <summary>A test on an app that is set up: it has an admin, a data folder and a Fish Speech server.</summary>
[Collection(BrowserCollection.Name)]
public abstract class InstalledAppTest(Browser browser) : IAsyncLifetime
{
    protected const string Name = "admin";
    protected const string Password = "Test123!@#";

    private protected InstallFolder Folder { get; } = new();
    private protected FakeFishSpeech FishSpeech { get; } = FakeFishSpeech.Start();
    private protected AppHost Host { get; private set; } = null!;
    protected string Key { get; private set; } = null!;

    /// <summary>The app's first page, not signed in.</summary>
    protected IPage Page { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(Folder.Data, "Checkpoints", "s2-pro"));
        Folder.ChangeSettings(settings =>
        {
            settings["oao"]!["DataRoot"] = Folder.Data;
            settings["oao"]!["PortRange"]!["Start"] = FishSpeech.Port;
            settings["oao"]!["PortRange"]!["End"] = FishSpeech.Port;
        });
        Host = new AppHost(Folder);
        Key = await Host.AddAdminAsync(Name, Password);
        Page = await browser.OpenAsync(Host.Address);
    }

    public async Task DisposeAsync()
    {
        await Page.Context.CloseAsync();
        await Host.DisposeAsync();
        await FishSpeech.DisposeAsync();
        Folder.Dispose();
    }

    protected Task SignInAsync() => Page.SignInAsync(Name, Password, Key);
}
