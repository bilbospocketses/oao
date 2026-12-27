using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Middleware;
using oao.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace oao.Tests.Auth;

public class SetupGuardMiddlewareTests
{
    private static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o =>
            o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddIdentityCore<AppUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>();
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task RedirectsToSetup_WhenNoUsersExist()
    {
        var sp = BuildServices();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var middleware = new SetupGuardMiddleware(_ => Task.CompletedTask);
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.Path = "/";

        await middleware.InvokeAsync(context);

        Assert.Equal(302, context.Response.StatusCode);
        Assert.Equal("/setup", context.Response.Headers.Location.ToString());
    }

    [Fact]
    public async Task AllowsSetupPath_WhenNoUsersExist()
    {
        var sp = BuildServices();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var nextCalled = false;
        var middleware = new SetupGuardMiddleware(_ => { nextCalled = true; return Task.CompletedTask; });
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.Path = "/setup";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task AllowsAnyPath_WhenUsersExist()
    {
        var sp = BuildServices();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        var userMgr = sp.GetRequiredService<UserManager<AppUser>>();
        await userMgr.CreateAsync(new AppUser
        {
            UserName = "admin",
            DisplayName = "Admin",
            CreatedAt = DateTimeOffset.UtcNow
        }, "Test123!@");

        var nextCalled = false;
        var middleware = new SetupGuardMiddleware(_ => { nextCalled = true; return Task.CompletedTask; });
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.Path = "/";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task BlocksSetupPath_WhenUsersExist()
    {
        var sp = BuildServices();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        var userMgr = sp.GetRequiredService<UserManager<AppUser>>();
        await userMgr.CreateAsync(new AppUser
        {
            UserName = "admin",
            DisplayName = "Admin",
            CreatedAt = DateTimeOffset.UtcNow
        }, "Test123!@");

        var nextCalled = false;
        var middleware = new SetupGuardMiddleware(_ => { nextCalled = true; return Task.CompletedTask; });
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.Path = "/setup";

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(302, context.Response.StatusCode);
        Assert.Equal("/", context.Response.Headers.Location.ToString());
    }

    [Theory]
    [InlineData("/_framework/blazor.js")]
    [InlineData("/_blazor")]
    [InlineData("/css/site.css")]
    public async Task AllowsStaticResources_Regardless(string path)
    {
        // No users exist, but static resources should still pass through
        var sp = BuildServices();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var nextCalled = false;
        var middleware = new SetupGuardMiddleware(_ => { nextCalled = true; return Task.CompletedTask; });
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.Path = path;

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task AllowsFileExtensionPaths_Regardless()
    {
        // No users exist, but paths with file extensions should pass through
        var sp = BuildServices();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var nextCalled = false;
        var middleware = new SetupGuardMiddleware(_ => { nextCalled = true; return Task.CompletedTask; });
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.Path = "/some-file.js";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task CachesSetupComplete_OnSubsequentRequests()
    {
        var sp = BuildServices();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        var userMgr = sp.GetRequiredService<UserManager<AppUser>>();
        await userMgr.CreateAsync(new AppUser
        {
            UserName = "admin",
            DisplayName = "Admin",
            CreatedAt = DateTimeOffset.UtcNow
        }, "Test123!@");

        var nextCallCount = 0;
        var middleware = new SetupGuardMiddleware(_ => { nextCallCount++; return Task.CompletedTask; });

        // First request — queries DB and caches _setupComplete = true
        var context1 = new DefaultHttpContext { RequestServices = sp };
        context1.Request.Path = "/";
        await middleware.InvokeAsync(context1);
        Assert.Equal(1, nextCallCount);

        // Second request — uses an EMPTY database (no users).
        // If the middleware re-queried, it would find zero users and redirect to /setup.
        // The fact that it calls next proves the cached _setupComplete is used.
        var emptyServices = new ServiceCollection();
        emptyServices.AddDbContext<AppDbContext>(o =>
            o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        emptyServices.AddLogging();
        var emptySp = emptyServices.BuildServiceProvider();
        var emptyDb = emptySp.GetRequiredService<AppDbContext>();
        emptyDb.Database.EnsureCreated();

        var context2 = new DefaultHttpContext { RequestServices = emptySp };
        context2.Request.Path = "/dashboard";
        await middleware.InvokeAsync(context2);

        // next was called (not redirected to /setup), proving cache was used
        Assert.Equal(2, nextCallCount);
    }

    [Fact]
    public async Task BlocksNonSetupPaths_WhileInteractiveSetupInProgress_EvenAfterUserExists()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o =>
            o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddIdentityCore<AppUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>();
        services.AddLogging();

        var env = new Mock<IWebHostEnvironment>();
        env.Setup(e => e.ContentRootPath).Returns(AppContext.BaseDirectory);
        var setupSettings = new SetupSettingsService(
            env.Object,
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());
        services.AddSingleton(setupSettings);

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        // Simulate Step 5 having created the admin user while Step 6 is still in progress.
        Assert.True(setupSettings.TryBeginInteractiveSetup());
        var userMgr = sp.GetRequiredService<UserManager<AppUser>>();
        await userMgr.CreateAsync(new AppUser
        {
            UserName = "admin",
            DisplayName = "Admin",
            CreatedAt = DateTimeOffset.UtcNow
        }, "Test123!@");

        var nextCalled = false;
        var middleware = new SetupGuardMiddleware(_ => { nextCalled = true; return Task.CompletedTask; });

        var loginContext = new DefaultHttpContext { RequestServices = sp };
        loginContext.Request.Path = "/api/auth/login";
        await middleware.InvokeAsync(loginContext);

        Assert.False(nextCalled);
        Assert.Equal(302, loginContext.Response.StatusCode);
        Assert.Equal("/setup", loginContext.Response.Headers.Location.ToString());

        // /setup itself stays reachable so Step 6 can finish.
        var setupContext = new DefaultHttpContext { RequestServices = sp };
        setupContext.Request.Path = "/setup";
        await middleware.InvokeAsync(setupContext);
        Assert.True(nextCalled);

        // Once interactive setup finishes, ordinary routes open normally.
        setupSettings.EndInteractiveSetup();
        nextCalled = false;
        var homeContext = new DefaultHttpContext { RequestServices = sp };
        homeContext.Request.Path = "/";
        await middleware.InvokeAsync(homeContext);
        Assert.True(nextCalled);
    }
}
