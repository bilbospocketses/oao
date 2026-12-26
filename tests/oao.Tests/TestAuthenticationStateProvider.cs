using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace oao.Tests;

/// <summary>Answers with one fixed visitor.</summary>
public sealed class TestAuthenticationStateProvider(ClaimsPrincipal visitor) : AuthenticationStateProvider
{
    public static TestAuthenticationStateProvider Admin => SignedIn("Admin");
    public static TestAuthenticationStateProvider User => SignedIn("User");
    public static TestAuthenticationStateProvider SignedOut => new(new ClaimsPrincipal(new ClaimsIdentity()));

    public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
        Task.FromResult(new AuthenticationState(visitor));

    private static TestAuthenticationStateProvider SignedIn(string role) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test")));
}
