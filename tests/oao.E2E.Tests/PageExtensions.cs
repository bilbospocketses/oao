using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Playwright;

namespace oao.E2E.Tests;

internal static class PageExtensions
{
    /// <summary>
    /// An element that answers. The server first sends each page as plain HTML, and replaces all of it once
    /// the page is connected; what is typed or clicked before that is lost. Needed once per page load.
    /// </summary>
    public static ILocator Live(this IPage page, string selector) =>
        page.Locator($"html[data-marked] {selector}:not([data-prerendered])");

    public static ILocator Button(this IPage page, string name) =>
        page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    public static ILocator Heading(this IPage page, string name) =>
        page.GetByRole(AriaRole.Heading, new() { Name = name, Exact = true });

    /// <summary>Goes to a page through the menu, and waits for its heading.</summary>
    public static async Task OpenFromMenuAsync(this IPage page, string link, string heading)
    {
        await page.GetByRole(AriaRole.Link, new() { Name = link, Exact = true }).ClickAsync();
        await Assertions.Expect(page.Heading(heading)).ToBeVisibleAsync();
    }

    /// <summary>Clicks the button of the open question dialog.</summary>
    public static Task ConfirmAsync(this IPage page, string button) =>
        page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = button, Exact = true }).ClickAsync();

    public static async Task EnterPasswordAsync(this IPage page, string name, string password)
    {
        await page.Live("#login-username").FillAsync(name);
        await page.Locator("#login-password").FillAsync(password);
        await page.Button("Sign In").ClickAsync();
    }

    public static async Task EnterCodeAsync(this IPage page, string code)
    {
        await page.Live("#login-totp-code").FillAsync(code);
        await page.Button("Verify").ClickAsync();
    }

    public static async Task SignInAsync(this IPage page, string name, string password, string key)
    {
        await page.EnterPasswordAsync(name, password);
        await page.EnterCodeAsync(Totp.Code(key));
        await Assertions.Expect(page.Live(".theme-toggle")).ToBeVisibleAsync();
        await Assertions.Expect(page.Heading("Dashboard")).ToBeVisibleAsync();
    }
}

/// <summary>The 6-digit codes of an authenticator app (RFC 6238, 30 seconds each).</summary>
internal static class Totp
{
    /// <summary>
    /// The app takes the codes from two steps before its own time to two steps after it. This is the last of
    /// them, so it stays valid for at least two minutes and cannot run out between here and the page.
    /// </summary>
    public static string Code(string key) => Code(key, Step + 2);

    /// <summary>A code that is not valid now, nor in the minutes a test may take.</summary>
    public static string WrongCode(string key)
    {
        var step = Step;
        var valid = Enumerable.Range(-10, 21).Select(i => Code(key, step + i)).ToHashSet();
        return Enumerable.Range(0, 100).Select(i => i.ToString("D6")).First(code => !valid.Contains(code));
    }

    private static long Step => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;

    private static string Code(string key, long step)
    {
        var message = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(message, step);
        var hash = HMACSHA1.HashData(FromBase32(key), message);
        var number = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(hash[^1] & 0xf)) & 0x7fffffff;
        return (number % 1_000_000).ToString("D6");
    }

    private static byte[] FromBase32(string text)
    {
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var letter in text)
        {
            buffer = (buffer << 5) | "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(letter);
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            bytes.Add((byte)(buffer >> bits));
            buffer &= (1 << bits) - 1;
        }
        return [.. bytes];
    }
}
