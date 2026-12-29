using Microsoft.Playwright;
using oao.Web;
using static Microsoft.Playwright.Assertions;

namespace oao.E2E.Tests;

public sealed class MainPagesTests(Browser browser) : InstalledAppTest(browser)
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromMilliseconds(Browser.HangGuardMs);

    [Fact]
    public async Task SignIn_WithAWrongCode_IsRefused()
    {
        await Page.EnterPasswordAsync(Name, Password);
        await Page.EnterCodeAsync(Totp.WrongCode(Key));

        await Expect(Page.GetByText("Invalid code. Please try again.")).ToBeVisibleAsync();
        await Page.GotoAsync("/");
        await Expect(Page.Live("#login-username")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Deploy_OnCpu_AppearsOnTheDashboard_AndCanBeStoppedAndStarted()
    {
        await SignInAsync();

        var model = await DeployOnCpuAsync("narrator");

        await Expect(model).ToContainTextAsync("CPU");
        var container = Assert.Single(Host.Docker.Containers);
        Assert.Equal(PlatformDefaults.DefaultCpuImageTag, container.Image);
        Assert.Null(container.HostConfig.DeviceRequests);
        await FishSpeech.HealthChecked.WaitAsync(HangGuard);

        await model.GetByRole(AriaRole.Button, new() { Name = "Stop" }).ClickAsync();
        await Page.ConfirmAsync("Stop");
        await Expect(model).ToContainTextAsync("Stopped");

        await model.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Page.ConfirmAsync("Start");
        await Expect(model).ToContainTextAsync("Running");
        Assert.Single(Host.Docker.Containers);
    }

    [Fact]
    public async Task Voices_CanBeAddedAndDeleted()
    {
        await SignInAsync();
        await Page.OpenFromMenuAsync("Voices", "Voice Library");

        await Page.Button("Add Voice").ClickAsync();
        await Page.Locator("#voice-add-display-name").FillAsync("Narrator");
        await Page.Locator("#voice-add-id").FillAsync("narrator-1");
        await Page.Locator("#voice-add-audio-file").SetInputFilesAsync(
            new FilePayload { Name = "narrator.wav", MimeType = "audio/wav", Buffer = FakeDocker.Wav });
        await Page.Locator("#voice-add-transcript").FillAsync("The text of the sample.");
        // While the form is open, the button that opened it says "Cancel".
        await Page.Button("Add Voice").ClickAsync();

        var voice = Page.GetByRole(AriaRole.Row).Filter(new() { HasText = "narrator-1" });
        await Expect(voice).ToBeVisibleAsync();
        var voiceFolder = Path.Combine(Folder.Data, "References", "narrator-1");
        Assert.Equal(FakeDocker.Wav, await File.ReadAllBytesAsync(Path.Combine(voiceFolder, "sample.wav")));

        await voice.GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await Page.ConfirmAsync("Delete");

        await Expect(voice).ToBeHiddenAsync();
        Assert.False(Directory.Exists(voiceFolder));
    }

    [Fact]
    public async Task Speech_AJobFinishes_AndItsAudioIsServed()
    {
        await SignInAsync();
        await DeployOnCpuAsync("narrator");
        await Page.OpenFromMenuAsync("TTS", "TTS Playground");

        await Page.Locator("#tts-input-text").FillAsync("Good morning.");
        await Page.Button("Submit to Queue").ClickAsync();
        var job = Page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Good morning." });
        await Expect(job).ToContainTextAsync("Processing");
        Assert.Contains("Good morning.", await Host.Docker.SpeechRequest.WaitAsync(HangGuard));
        Host.Docker.FinishSpeech();
        await Expect(job).ToBeHiddenAsync();

        await Page.OpenFromMenuAsync("History", "Generation History");
        await Expect(job).ToBeVisibleAsync();
        var link = await job.GetByRole(AriaRole.Link).GetAttributeAsync("href");
        var audio = await Page.APIRequest.GetAsync(link!);
        Assert.Equal("audio/wav", audio.Headers["content-type"]);
        Assert.Equal(FakeDocker.Wav, await audio.BodyAsync());
    }

    [Fact]
    public async Task Speech_ARunningJob_CanBeCanceled()
    {
        await SignInAsync();
        await DeployOnCpuAsync("narrator");
        await Page.OpenFromMenuAsync("TTS", "TTS Playground");
        await Page.Locator("#tts-input-text").FillAsync("Good morning.");
        await Page.Button("Submit to Queue").ClickAsync();
        var job = Page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Good morning." });
        await Host.Docker.SpeechRequest.WaitAsync(HangGuard);
        await Expect(job).ToContainTextAsync("Processing");

        await job.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();

        await Expect(Page.GetByText("Canceled by user")).ToBeVisibleAsync();
        await Expect(job).ToContainTextAsync("Failed");
        Assert.False(Host.Docker.IsSpeaking);
        await Page.ReloadAsync();
        await Expect(Page.Live("table")).ToContainTextAsync("Canceled by user");
        await Expect(job).ToContainTextAsync("Failed");
    }

    [Fact]
    public async Task AdminSettings_SavesTheDomain()
    {
        await SignInAsync();
        await Page.OpenFromMenuAsync("Settings", "Admin Settings");

        await Page.Locator("#admin-settings-fqdn").FillAsync("oao.example.com");
        await Page.Button("Save").ClickAsync();

        await Expect(Page.GetByText("Domain saved.")).ToBeVisibleAsync();
        Assert.Equal("oao.example.com", (string?)Folder.ReadSettings()["oao"]!["Domain"]);
    }

    [Fact]
    public async Task Theme_StaysAfterAReload()
    {
        await SignInAsync();
        var html = Page.Locator("html");
        await Expect(html).ToHaveAttributeAsync("data-theme", "dark");

        await Page.Button("Light").ClickAsync();
        await Expect(html).ToHaveAttributeAsync("data-theme", "light");
        // The page changes at once and saves after that.
        await Page.EvaluateAsync("""
            async () => {
                while ((await (await fetch('/api/auth/theme')).json()).theme !== 'light');
            }
            """).WaitAsync(HangGuard);
        await Page.ReloadAsync();

        await Expect(Page.Live(".theme-toggle")).ToHaveTextAsync("Dark");
        await Expect(html).ToHaveAttributeAsync("data-theme", "light");
    }

    /// <summary>Deploys a model through the page. Returns its row on the dashboard, once it runs.</summary>
    private async Task<ILocator> DeployOnCpuAsync(string name)
    {
        Host.Downloads.AddImage(PlatformDefaults.DefaultCpuImageTag);
        await Page.OpenFromMenuAsync("Deploy", "Deploy Fish Speech Model");
        await Page.Locator("#deploy-model-name").FillAsync(name);
        await Page.Locator("#deploy-use-cpu").CheckAsync();
        await Expect(Page.Locator("#deploy-image-tag")).ToHaveValueAsync(PlatformDefaults.DefaultCpuImageTag);
        await Page.Button("Deploy Model").ClickAsync();

        await Expect(Page.Heading("Dashboard")).ToBeVisibleAsync();
        var model = Page.GetByRole(AriaRole.Row).Filter(new() { HasText = name });
        await Expect(model).ToContainTextAsync("Running");
        return model;
    }
}
