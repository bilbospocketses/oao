using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using RegexMatch = System.Text.RegularExpressions.Match;
using Bunit;
using Bunit.Extensions.WaitForHelpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web.Components.Layout;
using oao.Web.Components.Pages;
using oao.Web.Components.Shared;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Services;

namespace oao.Tests.Components;

public sealed class AccessibilityTests
{
    private static readonly Regex FormControlRegex = new(
        @"<(?<tag>input|select|textarea|InputText|InputSelect|InputNumber|InputCheckbox|InputTextArea|InputFile|InputDate|InputRadio|InputRadioGroup)(?=[\s/>])(?<attrs>(?:""[^""]*""|'[^']*'|[^<>])*?)/?>",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex LabelForRegex = new(
        @"<label\b(?<attrs>(?:""[^""]*""|'[^']*'|[^<>])*?)>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex AttrRegex = new(
        @"(?<name>[A-Za-z_:][A-Za-z0-9_.:-]*)\s*=\s*(?:""(?<val>[^""]*)""|'(?<val>[^']*)')",
        RegexOptions.Compiled);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "oao.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate oao.sln above test output directory.");
    }

    [Fact]
    public void AllPages_EveryVisibleFormControl_HasMatchingLabelForAndUniqueId()
    {
        var componentsDir = Path.Combine(FindRepoRoot(), "src", "oao.Web", "Components");
        var (totalControlsChecked, violations) = ScanDirectoryForFormLabelViolations(componentsDir);

        Assert.True(totalControlsChecked >= 50, $"Expected at least 50 visible form controls across components, found {totalControlsChecked}.");
        Assert.True(violations.Count == 0,
            $"Found {violations.Count} unlabeled or improperly paired form control(s):\n" + string.Join("\n", violations));
    }

    private static (int TotalControlsChecked, List<string> Violations) ScanDirectoryForFormLabelViolations(string rootDir)
    {
        var razorFiles = Directory.GetFiles(rootDir, "*.razor", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(razorFiles);

        var violations = new List<string>();
        var totalControlsChecked = 0;

        foreach (var file in razorFiles)
        {
            var relativePath = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            var content = File.ReadAllText(file);

            var labelTargets = new HashSet<string>(StringComparer.Ordinal);
            foreach (RegexMatch labelMatch in LabelForRegex.Matches(content))
            {
                var forValue = GetAttr(labelMatch.Groups["attrs"].Value, "for");
                if (!string.IsNullOrWhiteSpace(forValue))
                    labelTargets.Add(forValue);
            }

            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (RegexMatch match in FormControlRegex.Matches(content))
            {
                var tag = match.Groups["tag"].Value;
                var attrs = match.Groups["attrs"].Value;

                if (string.Equals(tag, "input", StringComparison.OrdinalIgnoreCase))
                {
                    var type = GetAttr(attrs, "type");
                    if (string.Equals(type, "hidden", StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                totalControlsChecked++;
                var id = GetAttr(attrs, "id");
                var line = content[..match.Index].Count(c => c == '\n') + 1;

                if (string.IsNullOrWhiteSpace(id))
                {
                    violations.Add($"{relativePath}:{line}: <{tag}> is missing an id attribute.");
                    continue;
                }

                if (!seenIds.Add(id))
                {
                    violations.Add($"{relativePath}:{line}: <{tag} id=\"{id}\"> has a duplicate id.");
                }

                if (!labelTargets.Contains(id))
                {
                    violations.Add($"{relativePath}:{line}: <{tag} id=\"{id}\"> has no matching <label for=\"{id}\">.");
                }
            }
        }

        return (totalControlsChecked, violations);
    }

    [Fact]
    public async Task ConfirmDialog_HasDialogAriaAttributes_EscapeCancels_AndManagesFocusViaJsInterop()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var confirmed = false;
        var canceled = false;

        var dialog = context.Render<ConfirmDialog>(parameters => parameters
            .Add(p => p.Title, "Delete Item")
            .Add(p => p.Message, "Are you sure?")
            .Add(p => p.ConfirmText, "Delete")
            .Add(p => p.OnConfirm, EventCallback.Factory.Create(this, () => confirmed = true))
            .Add(p => p.OnCancel, EventCallback.Factory.Create(this, () => canceled = true)));

        await dialog.InvokeAsync(() => dialog.Instance.Show());

        var modal = dialog.Find("[role='dialog']");
        Assert.Equal("true", modal.GetAttribute("aria-modal"));
        var labeledBy = modal.GetAttribute("aria-labelledby");
        Assert.False(string.IsNullOrWhiteSpace(labeledBy));
        var titleEl = dialog.Find($"#{labeledBy}");
        Assert.Equal("Delete Item", titleEl.TextContent.Trim());

        // Focus entry & trap helper invoked on open
        Assert.Contains(context.JSInterop.Invocations, inv => inv.Identifier == "oaoDialog.open");

        // Escape triggers Cancel, NEVER Confirm
        await modal.KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        Assert.False(dialog.Instance.IsVisible);
        Assert.True(canceled);
        Assert.False(confirmed);
        Assert.Contains(context.JSInterop.Invocations, inv => inv.Identifier == "oaoDialog.close");
    }

    [Fact]
    public async Task ConfirmDialog_ConfirmButton_InvokesOnConfirmOnly_AndClosesFocusTrap()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var confirmed = false;
        var canceled = false;

        var dialog = context.Render<ConfirmDialog>(parameters => parameters
            .Add(p => p.Title, "Remove Model")
            .Add(p => p.Message, "Remove model?")
            .Add(p => p.ConfirmText, "Remove")
            .Add(p => p.OnConfirm, EventCallback.Factory.Create(this, () => confirmed = true))
            .Add(p => p.OnCancel, EventCallback.Factory.Create(this, () => canceled = true)));

        await dialog.InvokeAsync(() => dialog.Instance.Show());
        await dialog.Find("button.btn-danger").ClickAsync();

        Assert.False(dialog.Instance.IsVisible);
        Assert.True(confirmed);
        Assert.False(canceled);
        Assert.Contains(context.JSInterop.Invocations, inv => inv.Identifier == "oaoDialog.close");
    }

    [Fact]
    public async Task ConfirmDialog_Confirm_InvokesOnConfirmBeforeClosingFocusTrap()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var events = new List<string>();
        context.JSInterop.SetupVoid("oaoDialog.close", _ => true)
            .SetVoidResult();

        var dialog = context.Render<ConfirmDialog>(parameters => parameters
            .Add(p => p.Title, "Remove Model")
            .Add(p => p.Message, "Remove model?")
            .Add(p => p.ConfirmText, "Remove")
            .Add(p => p.OnConfirm, EventCallback.Factory.Create(this, () =>
            {
                var closeAlreadyCalled = context.JSInterop.Invocations.Any(i => i.Identifier == "oaoDialog.close");
                events.Add(closeAlreadyCalled ? "close-before-confirm" : "confirm-before-close");
            })));

        await dialog.InvokeAsync(() => dialog.Instance.Show());
        await dialog.Find("button.btn-danger").ClickAsync();

        Assert.Equal(["confirm-before-close"], events);
        Assert.Contains(context.JSInterop.Invocations, inv => inv.Identifier == "oaoDialog.close");
    }

    [Fact]
    public async Task AppRazor_DialogFocusScript_TrapsTabIncludingDialogContainer_AndFallsBackToHeading()
    {
        var appRazorPath = Path.Combine(FindRepoRoot(), "src", "oao.Web", "Components", "App.razor");
        var source = File.ReadAllText(appRazorPath);
        var scriptMatch = Regex.Match(source, @"<script>\s*(?<body>window\.submitSigninForm[\s\S]*?)</script>", RegexOptions.Singleline);
        Assert.True(scriptMatch.Success, "Could not find inline dialog focus script in App.razor.");

        var harness = """
            const vm = require('vm');
            const assert = require('assert');

            function makeElement(tag, opts) {
                opts = opts || {};
                const attrs = Object.assign({}, opts.attrs || {});
                const listeners = Object.create(null);
                const el = {
                    tagName: tag.toUpperCase(),
                    isConnected: opts.isConnected !== undefined ? opts.isConnected : true,
                    disabled: Boolean(opts.disabled),
                    offsetParent: opts.hidden ? null : {},
                    children: opts.children || [],
                    focusCalled: 0,
                    focus() {
                        this.focusCalled++;
                        document.activeElement = this;
                    },
                    addEventListener(type, fn) {
                        listeners[type] = listeners[type] || [];
                        listeners[type].push(fn);
                    },
                    removeEventListener(type, fn) {
                        if (!listeners[type]) return;
                        listeners[type] = listeners[type].filter(f => f !== fn);
                    },
                    dispatchKeyDown(key, shiftKey) {
                        const evt = {
                            key,
                            shiftKey: Boolean(shiftKey),
                            defaultPrevented: false,
                            preventDefault() { this.defaultPrevented = true; }
                        };
                        for (const fn of (listeners.keydown || []).slice()) fn(evt);
                        return evt;
                    },
                    contains(node) {
                        if (node === this) return true;
                        return this.children.some(c => c === node || (c.contains && c.contains(node)));
                    },
                    querySelectorAll() {
                        return this.children.filter(c => c.focusable && !c.disabled);
                    },
                    hasAttribute(name) {
                        return Object.prototype.hasOwnProperty.call(attrs, name);
                    },
                    setAttribute(name, value) {
                        attrs[name] = String(value);
                    },
                    getAttribute(name) {
                        return Object.prototype.hasOwnProperty.call(attrs, name) ? attrs[name] : null;
                    }
                };
                if (opts.focusable) el.focusable = true;
                return el;
            }

            const heading = makeElement('h2');
            const trigger = makeElement('button', { focusable: true });
            const outside = makeElement('button', { focusable: true });
            const cancelBtn = makeElement('button', { focusable: true });
            const confirmBtn = makeElement('button', { focusable: true });
            const dialogEl = makeElement('div', { children: [cancelBtn, confirmBtn] });

            const document = {
                activeElement: trigger,
                documentElement: makeElement('html'),
                getElementById() { return null; },
                querySelector(sel) {
                    if (sel.indexOf('h1') >= 0 || sel.indexOf('h2') >= 0 || sel.indexOf('h3') >= 0) return heading;
                    return null;
                }
            };
            const window = {};
            const sandbox = { window, document };
            vm.createContext(sandbox);
            vm.runInContext(SCRIPT_SOURCE, sandbox);

            const api = window.oaoDialog;
            assert.ok(api, 'window.oaoDialog must be defined');

            // 1. Open moves focus to initialFocusEl (cancelBtn)
            api.open('d1', dialogEl, cancelBtn);
            assert.strictEqual(document.activeElement, cancelBtn, 'open should focus cancelBtn');

            // 2. Shift+Tab on first wraps to last
            let evt = dialogEl.dispatchKeyDown('Tab', true);
            assert.strictEqual(evt.defaultPrevented, true, 'Shift+Tab on first must preventDefault');
            assert.strictEqual(document.activeElement, confirmBtn, 'Shift+Tab on first must focus last');

            // 3. Tab on last wraps to first
            evt = dialogEl.dispatchKeyDown('Tab', false);
            assert.strictEqual(evt.defaultPrevented, true, 'Tab on last must preventDefault');
            assert.strictEqual(document.activeElement, cancelBtn, 'Tab on last must focus first');

            // 4. Tab on first (not last) does NOT trap
            evt = dialogEl.dispatchKeyDown('Tab', false);
            assert.strictEqual(evt.defaultPrevented, false, 'Tab on first should allow normal navigation');

            // 5. M2: clicking non-focusable dialog text focuses dialogEl; Shift+Tab must stay inside dialog (go to last)
            document.activeElement = dialogEl;
            evt = dialogEl.dispatchKeyDown('Tab', true);
            assert.strictEqual(evt.defaultPrevented, true, 'Shift+Tab from dialogEl must preventDefault (M2)');
            assert.strictEqual(document.activeElement, confirmBtn, 'Shift+Tab from dialogEl must focus last button (M2)');

            // 6. Focus outside dialog wraps inside on Tab and Shift+Tab
            document.activeElement = outside;
            evt = dialogEl.dispatchKeyDown('Tab', false);
            assert.strictEqual(evt.defaultPrevented, true);
            assert.strictEqual(document.activeElement, cancelBtn);
            document.activeElement = outside;
            evt = dialogEl.dispatchKeyDown('Tab', true);
            assert.strictEqual(evt.defaultPrevented, true);
            assert.strictEqual(document.activeElement, confirmBtn);

            // 7. Close restores focus when trigger is connected and enabled
            api.close('d1');
            assert.strictEqual(document.activeElement, trigger, 'close should restore connected enabled trigger');

            // 8. M3: Close focuses page heading (with tabindex=-1) when trigger was removed
            const removedTrigger = makeElement('button', { focusable: true });
            document.activeElement = removedTrigger;
            api.open('d2', dialogEl, cancelBtn);
            removedTrigger.isConnected = false;
            api.close('d2');
            assert.strictEqual(document.activeElement, heading, 'close must focus heading when trigger is removed (M3)');
            assert.strictEqual(heading.getAttribute('tabindex'), '-1', 'heading must receive tabindex=-1');

            // 9. M3: Close focuses page heading when trigger was disabled
            const disabledTrigger = makeElement('button', { focusable: true });
            document.activeElement = disabledTrigger;
            api.open('d3', dialogEl, cancelBtn);
            disabledTrigger.disabled = true;
            api.close('d3');
            assert.strictEqual(document.activeElement, heading, 'close must focus heading when trigger is disabled (M3)');

            process.stdout.write('OK\n');
            """;

        var scriptJson = System.Text.Json.JsonSerializer.Serialize(scriptMatch.Groups["body"].Value);
        var fullJs = $"const SCRIPT_SOURCE = {scriptJson};\n{harness}";

        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start node to execute App.razor dialog script.");
        await proc.StandardInput.WriteAsync(fullJs);
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.True(proc.ExitCode == 0, $"Dialog script test failed (exit {proc.ExitCode}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("OK", stdout);
    }

    [Fact]
    public void FormControlLabelScanner_DetectsInputDateInputRadioInputRadioGroup_AndComponentsOutsidePages()
    {
        var tempRoot = Directory.CreateTempSubdirectory("oao-a11y-scan-").FullName;
        try
        {
            var sharedDir = Path.Combine(tempRoot, "Shared");
            Directory.CreateDirectory(sharedDir);
            File.WriteAllText(
                Path.Combine(sharedDir, "SampleForm.razor"),
                """
                <InputDate @bind-Value="_date" />
                <InputRadio Value="1" />
                <InputRadioGroup @bind-Value="_choice" />
                """);

            var (checkedCount, violations) = ScanDirectoryForFormLabelViolations(tempRoot);
            Assert.Equal(3, checkedCount);
            Assert.Equal(3, violations.Count);
            Assert.Contains(violations, v => v.Contains("Shared/SampleForm.razor") && v.Contains("<InputDate>"));
            Assert.Contains(violations, v => v.Contains("Shared/SampleForm.razor") && v.Contains("<InputRadio>"));
            Assert.Contains(violations, v => v.Contains("Shared/SampleForm.razor") && v.Contains("<InputRadioGroup>"));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task MainLayout_ToastCloseButton_HasAccessibleCloseLabel()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.AddAuthorization().SetAuthorized("user").SetRoles("User");

        var dbName = Guid.NewGuid().ToString();
        context.Services.AddDbContextFactory<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        context.Services.AddSingleton(eventBus);
        context.Services.AddSingleton<GpuMetricsState>();

        var layout = context.Render<MainLayout>(p => p.Add(x => x.Body, builder => builder.AddContent(0, "Body")));

        eventBus.RaiseTtsNotification(new TtsNotificationEvent(
            UserId: null,
            Text: "Hello",
            OutputFileName: "hello.wav",
            DurationMs: 250,
            Success: true,
            Error: null));

        try
        {
            layout.WaitForAssertion(() =>
            {
                var closeButton = layout.Find("button.btn-close");
                Assert.Equal("Close", closeButton.GetAttribute("aria-label"));
            }, timeout: TimeSpan.FromSeconds(120));
        }
        catch (WaitForFailedException ex)
        {
            Assert.Fail(
                $"HUNG: waited 120 s for MainLayout TTS notification toast close button (button.btn-close) with aria-label=\"Close\" to render: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    [Fact]
    public async Task GenerationHistory_HasVisuallyHiddenActionsHeader_AndRowContextualButtonLabels()
    {
        await using var context = new BunitContext();
        context.AddAuthorization().SetAuthorized("admin").SetRoles("Admin");

        var dbName = Guid.NewGuid().ToString();
        context.Services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        context.Services.AddDbContextFactory<AppDbContext>(o => o.UseInMemoryDatabase(dbName), ServiceLifetime.Scoped);
        context.Services.AddIdentityCore<AppUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
        context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        context.Services.AddSingleton(new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        var factory = context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            var profile = new ModelProfile
            {
                Name = "s2-pro",
                CheckpointPath = "/checkpoints/s2-pro",
                ImageTag = "fishaudio/fish-speech:server-cuda",
                HostPort = 9001,
                Status = ModelStatus.Running
            };
            db.ModelProfiles.Add(profile);
            await db.SaveChangesAsync();

            db.GenerationLogs.Add(new GenerationLog
            {
                ModelProfileId = profile.Id,
                InputText = "Hello world",
                Format = "wav",
                DurationMs = 420,
                OutputFileName = "sample-001.wav",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var page = context.Render<GenerationHistory>();

        var lastHeader = page.FindAll("thead th").Last();
        var hiddenSpan = lastHeader.QuerySelector("span.visually-hidden");
        Assert.NotNull(hiddenSpan);
        Assert.Equal("Actions", hiddenSpan!.TextContent.Trim());

        var dlLink = page.Find("a[download]");
        Assert.Equal("DL", dlLink.TextContent.Trim());
        var dlLabel = dlLink.GetAttribute("aria-label");
        Assert.False(string.IsNullOrWhiteSpace(dlLabel));
        Assert.Contains("sample-001.wav", dlLabel!, StringComparison.Ordinal);

        var delButton = page.Find("tbody button");
        Assert.Equal("Del", delButton.TextContent.Trim());
        var delLabel = delButton.GetAttribute("aria-label");
        Assert.False(string.IsNullOrWhiteSpace(delLabel));
        Assert.Contains("sample-001.wav", delLabel!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dashboard_GpuProgressBar_HasAriaValueAttributesAndLabel()
    {
        await using var context = new BunitContext();
        context.AddAuthorization().SetAuthorized("user").SetRoles("User");

        var dbName = Guid.NewGuid().ToString();
        context.Services.AddDbContextFactory<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        context.Services.AddSingleton(new Mock<IDockerOrchestratorService>().Object);
        context.Services.AddSingleton(new Mock<IContainerLogService>().Object);
        var gpuState = new GpuMetricsState();
        gpuState.Update(new GpuMetricsEvent(MemoryUsedMb: 4096, MemoryTotalMb: 8192, UtilizationPercent: 35));
        context.Services.AddSingleton(gpuState);
        context.Services.AddSingleton(new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        var page = context.Render<Dashboard>();

        var progressBar = page.Find("[role='progressbar']");
        Assert.Equal("50", progressBar.GetAttribute("aria-valuenow"));
        Assert.Equal("0", progressBar.GetAttribute("aria-valuemin"));
        Assert.Equal("100", progressBar.GetAttribute("aria-valuemax"));
        Assert.False(string.IsNullOrWhiteSpace(progressBar.GetAttribute("aria-label")));
        Assert.Equal("4096 / 8192 MB", progressBar.TextContent.Trim());
    }

    [Fact]
    public async Task Logs_ScrollablePane_IsKeyboardFocusableWithAriaLabel()
    {
        await using var context = new BunitContext();
        context.AddAuthorization().SetAuthorized("user").SetRoles("User");

        var dbName = Guid.NewGuid().ToString();
        context.Services.AddDbContextFactory<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        context.Services.AddSingleton(new Mock<IContainerLogService>().Object);

        var factory = context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ModelProfiles.Add(new ModelProfile
            {
                Name = "active",
                CheckpointPath = "/checkpoints/active",
                ImageTag = "fishaudio/fish-speech:server-cuda",
                HostPort = 9001,
                ContainerId = "abcdef1234567890",
                Status = ModelStatus.Running
            });
            await db.SaveChangesAsync();
        }

        var page = context.Render<Logs>();

        var pane = page.Find("div.bg-dark.border");
        Assert.Equal("0", pane.GetAttribute("tabindex"));
        Assert.False(string.IsNullOrWhiteSpace(pane.GetAttribute("aria-label")));
    }

    private static string? GetAttr(string attrs, string name)
    {
        foreach (RegexMatch m in AttrRegex.Matches(attrs))
        {
            if (string.Equals(m.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase))
                return m.Groups["val"].Value;
        }

        return null;
    }
}
