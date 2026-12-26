using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web.Components.Pages.Admin;
using oao.Web.Services;

namespace oao.Tests.Components;

/// <summary>What the setup and the settings page write to appsettings.json.</summary>
public sealed class SettingsFileTests : IDisposable
{
    private const string CurrentAcme = """{ "EmailAddress": "" }""";
    private const string OldAcme =
        """{ "AcceptTermsOfService": true, "DomainNames": [ "old.example.com" ], "EmailAddress": "" }""";

    private readonly string _folder = Directory.CreateTempSubdirectory("oao-settings-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Setup_WritesTheDomainAndTheEmailAddressOnly()
    {
        WriteSettings(CurrentAcme);

        await SaveSetupAsync("new.example.com", "admin@example.com");

        var root = ReadSettings();
        Assert.Equal("new.example.com", (string?)root["oao"]!["Domain"]);
        AssertJson("""{ "EmailAddress": "admin@example.com" }""", root["Acme"]);
    }

    [Fact]
    public async Task Setup_WithoutADomain_LeavesTheEmailAddressEmpty()
    {
        WriteSettings(CurrentAcme);

        await SaveSetupAsync(domain: null, email: null);

        AssertJson(CurrentAcme, ReadSettings()["Acme"]);
    }

    [Fact]
    public async Task Setup_AcceptsAnOlderFile()
    {
        WriteSettings(OldAcme);

        await SaveSetupAsync("new.example.com", "admin@example.com");

        var root = ReadSettings();
        Assert.Equal("new.example.com", (string?)root["oao"]!["Domain"]);
        Assert.Equal("admin@example.com", (string?)root["Acme"]!["EmailAddress"]);
    }

    [Theory]
    [InlineData(CurrentAcme)]
    [InlineData(OldAcme)]
    public async Task SettingsPage_ChangesTheDomainOnly(string acme)
    {
        WriteSettings(acme);
        var expected = ReadSettings();
        expected["oao"]!["Domain"] = "new.example.com";

        await using var context = new BunitContext();
        context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        context.Services.AddSingleton(CreateEnvironment());
        var page = context.Render<AdminSettings>();
        page.Find("input").Change("new.example.com");
        await page.Find("button").ClickAsync();

        Assert.Contains("Domain saved.", page.Markup);
        AssertJson(expected.ToJsonString(), ReadSettings());
    }

    private static void AssertJson(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Expected {expected} but got {actual}");

    private Task SaveSetupAsync(string? domain, string? email) =>
        new SetupSettingsService(
                CreateEnvironment(), NullLogger<SetupSettingsService>.Instance, new EphemeralDataProtectionProvider())
            .SaveSettingsAsync(
                Path.Combine(_folder, "oao.db"), Path.Combine(_folder, "Checkpoints"),
                Path.Combine(_folder, "References"), Path.Combine(_folder, "Output"),
                9001, 9099, domain, email);

    private IWebHostEnvironment CreateEnvironment()
    {
        var environment = new Mock<IWebHostEnvironment>();
        environment.Setup(e => e.ContentRootPath).Returns(_folder);
        return environment.Object;
    }

    private string SettingsPath => Path.Combine(_folder, "appsettings.json");

    private JsonNode ReadSettings() => JsonNode.Parse(File.ReadAllText(SettingsPath))!;

    private void WriteSettings(string acme) => File.WriteAllText(SettingsPath, $$"""
        {
          "ConnectionStrings": { "Default": "" },
          "oao": { "DataRoot": "", "PortRange": { "Start": 9001, "End": 9099 }, "Domain": "", "DatabaseKey": "" },
          "Acme": {{acme}}
        }
        """);
}
