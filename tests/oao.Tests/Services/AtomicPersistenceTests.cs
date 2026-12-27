using System.Text;
using Microsoft.Extensions.Logging;
using oao.Web.Services;

namespace oao.Tests.Services;

public sealed class AtomicPersistenceTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("oao-atomic-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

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

    [Theory]
    [InlineData("src/oao.Web/Services/SetupSettingsService.cs")]
    [InlineData("src/oao.Web/Components/Pages/Admin/AdminSettings.razor")]
    [InlineData("src/oao.Web/Services/AcmeCertificateService.cs")]
    public void SensitiveWriters_DoNotWriteDirectlyInPlace(string relativePath)
    {
        var fullPath = Path.Combine(FindRepoRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        var source = File.ReadAllText(fullPath);

        Assert.DoesNotContain("File.WriteAllTextAsync(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("File.WriteAllBytesAsync(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("File.WriteAllText(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("File.WriteAllBytes(", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AtomicFileWriter_UsesSameDirectoryTempAndCleansUpOnFailure()
    {
        var targetPath = Path.Combine(_folder, "appsettings.json");
        await File.WriteAllTextAsync(targetPath, "{\"original\":true}");

        string? observedTempDir = null;
        string? observedTempName = null;

        await Assert.ThrowsAsync<IOException>(() =>
            AtomicFileWriter.WriteAllBytesAsync(
                targetPath,
                Encoding.UTF8.GetBytes("{\"partial\":"),
                async (fs, bytes, ct) =>
                {
                    observedTempDir = Path.GetDirectoryName(fs.Name);
                    observedTempName = Path.GetFileName(fs.Name);
                    await fs.WriteAsync(bytes.AsMemory(0, 4), ct);
                    throw new IOException("Simulated disk full");
                }));

        Assert.Equal(_folder, observedTempDir);
        Assert.NotNull(observedTempName);
        Assert.NotEqual("appsettings.json", observedTempName);
        Assert.EndsWith(".tmp", observedTempName, StringComparison.Ordinal);
        Assert.Equal("{\"original\":true}", await File.ReadAllTextAsync(targetPath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task AcmePersistAccount_WritesAtomically_WithRestrictiveModeAndCleanupOnFailure()
    {
        var accountPath = Path.Combine(_folder, "acme-account.json");
        const string original = "{\"AccountUrl\":\"https://old.example/acct/1\"}";
        const string updated = "{\"AccountUrl\":\"https://new.example/acct/2\"}";
        await File.WriteAllTextAsync(accountPath, original);

        // Mid-write failure preserves original file and deletes temp file
        await Assert.ThrowsAsync<IOException>(() =>
            AcmeCertificateService.PersistAccountAsync(
                accountPath,
                updated,
                writeAction: async (fs, bytes, ct) =>
                {
                    await fs.WriteAsync(bytes.AsMemory(0, 5), ct);
                    throw new IOException("Simulated crash");
                }));
        Assert.Equal(original, await File.ReadAllTextAsync(accountPath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));

        // Successful write replaces atomically without truncating existing inode on Unix
        if (!OperatingSystem.IsWindows())
        {
            using var oldHandle = new FileStream(
                accountPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            await AcmeCertificateService.PersistAccountAsync(accountPath, updated);

            oldHandle.Position = 0;
            using var reader = new StreamReader(oldHandle, Encoding.UTF8);
            Assert.Equal(original, await reader.ReadToEndAsync());
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(accountPath));
        }
        else
        {
            await AcmeCertificateService.PersistAccountAsync(accountPath, updated);
        }

        Assert.Equal(updated, await File.ReadAllTextAsync(accountPath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task AcmePersistAccount_InPlaceFallback_SetsRestrictiveModeBeforeWriting()
    {
        var readOnlyDir = Path.Combine(_folder, "acme-ro-dir");
        Directory.CreateDirectory(readOnlyDir);
        var accountPath = Path.Combine(readOnlyDir, "acme-account.json");
        const string original = "{\"AccountUrl\":\"https://old.example/acct/1\"}";
        const string updated = "{\"AccountUrl\":\"https://new.example/acct/2\"}";
        await File.WriteAllTextAsync(accountPath, original);
        var logger = new ListLogger();

        if (!OperatingSystem.IsWindows())
        {
            var wideMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(accountPath, wideMode);
            var origDirMode = File.GetUnixFileMode(readOnlyDir);
            try
            {
                File.SetUnixFileMode(readOnlyDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                UnixFileMode? modeBeforeWrite = null;

                await AcmeCertificateService.PersistAccountAsync(
                    accountPath,
                    updated,
                    writeAction: async (fs, bytes, ct) =>
                    {
                        if (!OperatingSystem.IsWindows())
                            modeBeforeWrite = File.GetUnixFileMode(accountPath);
                        await fs.WriteAsync(bytes, ct);
                    },
                    logger: logger);

                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, modeBeforeWrite);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(accountPath));
                Assert.Equal(updated, await File.ReadAllTextAsync(accountPath));
                Assert.Contains(logger.Messages, m => m.Contains("in place", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                File.SetUnixFileMode(readOnlyDir, origDirMode);
            }
        }
        else
        {
            await AcmeCertificateService.PersistAccountAsync(accountPath, updated, logger: logger);
            Assert.Equal(updated, await File.ReadAllTextAsync(accountPath));
        }
    }

    [Fact]
    public async Task AtomicFileWriter_InPlaceFallback_WhenSystemRefusesMode_StillWritesAndWarnsNamingFile()
    {
        var targetPath = Path.Combine(_folder, "mount-no-mode-cert.pfx");
        var original = new byte[] { 0x30, 0x82, 0x01, 0x01 };
        var updated = new byte[] { 0x30, 0x82, 0x02, 0x02, 0x03 };
        await File.WriteAllBytesAsync(targetPath, original);
        var logger = new ListLogger();
        var mountRefusalHResult = OperatingSystem.IsWindows() ? unchecked((int)0x80070011) : 18;
        var modeAttempted = false;

        await AtomicFileWriter.WriteAllBytesAsync(
            targetPath,
            updated,
            writeAction: null,
            unixMode: AcmeCertificateService.SensitiveFileMode,
            logger: logger,
            moveAction: (_, _) => throw new IOException("Invalid cross-device link", mountRefusalHResult),
            retryDelayAsync: (_, _) => Task.CompletedTask,
            setUnixModeAction: (_, _) =>
            {
                modeAttempted = true;
                throw new IOException("Operation not supported on mount");
            });

        Assert.Equal(updated, await File.ReadAllBytesAsync(targetPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(modeAttempted);
            Assert.Contains(
                logger.Messages,
                m => m.Contains(targetPath, StringComparison.Ordinal) &&
                     m.Contains("mode", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task AtomicFileWriter_InPlaceFallback_WithoutAskedMode_LeavesExistingModeUnchanged()
    {
        var targetPath = Path.Combine(_folder, "mount-unspecified-mode.json");
        await File.WriteAllTextAsync(targetPath, "{\"v\":1}");
        var wideMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(targetPath, wideMode);

        var logger = new ListLogger();
        var mountRefusalHResult = OperatingSystem.IsWindows() ? unchecked((int)0x80070011) : 18;
        var modeActionCalled = false;

        await AtomicFileWriter.WriteAllBytesAsync(
            targetPath,
            Encoding.UTF8.GetBytes("{\"v\":2}"),
            writeAction: null,
            unixMode: null,
            logger: logger,
            moveAction: (_, _) => throw new IOException("Invalid cross-device link", mountRefusalHResult),
            retryDelayAsync: (_, _) => Task.CompletedTask,
            setUnixModeAction: (_, _) => modeActionCalled = true);

        Assert.False(modeActionCalled);
        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(targetPath));
        Assert.Single(logger.Messages);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(wideMode, File.GetUnixFileMode(targetPath));
    }

    [Fact]
    public async Task AcmePersistCertificate_WritesAtomically_WithRestrictiveModeAndCleanupOnFailure()
    {
        var certPath = Path.Combine(_folder, "acme-cert.pfx");
        var original = new byte[] { 0x30, 0x82, 0x01, 0x01 };
        var updated = new byte[] { 0x30, 0x82, 0x02, 0x02, 0x03 };
        await File.WriteAllBytesAsync(certPath, original);

        // Mid-write failure preserves original file and deletes temp file
        await Assert.ThrowsAsync<IOException>(() =>
            AcmeCertificateService.PersistCertificateAsync(
                certPath,
                updated,
                writeAction: async (fs, bytes, ct) =>
                {
                    await fs.WriteAsync(bytes.AsMemory(0, 2), ct);
                    throw new IOException("Simulated crash");
                }));
        Assert.Equal(original, await File.ReadAllBytesAsync(certPath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));

        // Successful write replaces atomically without truncating existing inode on Unix
        if (!OperatingSystem.IsWindows())
        {
            using var oldHandle = new FileStream(
                certPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            await AcmeCertificateService.PersistCertificateAsync(certPath, updated);

            oldHandle.Position = 0;
            var oldBytes = new byte[original.Length];
            var read = await oldHandle.ReadAsync(oldBytes);
            Assert.Equal(original.Length, read);
            Assert.Equal(original, oldBytes);
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(certPath));
        }
        else
        {
            await AcmeCertificateService.PersistCertificateAsync(certPath, updated);
        }

        Assert.Equal(updated, await File.ReadAllBytesAsync(certPath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead)]
    public async Task AtomicFileWriter_PreservesExistingPermissions_AndCreatesTempPrivately(UnixFileMode originalMode)
    {
        var targetPath = Path.Combine(_folder, $"mode-{(int)originalMode}.json");
        await File.WriteAllTextAsync(targetPath, "{\"v\":1}");

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(targetPath, originalMode);

            UnixFileMode? observedTempMode = null;
            await AtomicFileWriter.WriteAllBytesAsync(
                targetPath,
                Encoding.UTF8.GetBytes("{\"v\":2}"),
                async (fs, bytes, ct) =>
                {
                    if (!OperatingSystem.IsWindows())
                        observedTempMode = File.GetUnixFileMode(fs.Name);
                    await fs.WriteAsync(bytes, ct);
                });

            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, observedTempMode);
            Assert.Equal(originalMode, File.GetUnixFileMode(targetPath));
        }
        else
        {
            var info = new FileInfo(targetPath);
            var security = info.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            info.SetAccessControl(security);

            await AtomicFileWriter.WriteAllTextAsync(targetPath, "{\"v\":2}");

            var updatedSecurity = new FileInfo(targetPath).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
            Assert.True(updatedSecurity.AreAccessRulesProtected);
        }

        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(targetPath));
    }

    [Fact]
    public async Task AtomicFileWriter_UnwritableFolderWritableFile_FallsBackToInPlaceWithSingleLogLine()
    {
        var readOnlyDir = Path.Combine(_folder, "ro-dir");
        Directory.CreateDirectory(readOnlyDir);
        var targetPath = Path.Combine(readOnlyDir, "appsettings.json");
        await File.WriteAllTextAsync(targetPath, "{\"v\":1}");
        var logger = new ListLogger();

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(targetPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var origDirMode = File.GetUnixFileMode(readOnlyDir);
            try
            {
                File.SetUnixFileMode(readOnlyDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                await AtomicFileWriter.WriteAllTextAsync(targetPath, "{\"v\":2}", logger: logger);
                Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(targetPath));
                Assert.Single(logger.Messages);
                Assert.Contains("in place", logger.Messages[0], StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                File.SetUnixFileMode(readOnlyDir, origDirMode);
            }
        }
        else
        {
            await AtomicFileWriter.WriteAllTextAsync(targetPath, "{\"v\":2}", logger: logger);
            Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(targetPath));
        }
    }

    [Fact]
    public async Task AtomicFileWriter_MoveRefusedByMount_FallsBackToInPlaceWithSingleLogLine()
    {
        var targetPath = Path.Combine(_folder, "mounted-appsettings.json");
        await File.WriteAllTextAsync(targetPath, "{\"v\":1}");
        var logger = new ListLogger();
        var moveAttempts = 0;

        // EXDEV (18) on Unix, ERROR_NOT_SAME_DEVICE (0x80070011) on Windows — single-file mount refusal
        var mountRefusalHResult = OperatingSystem.IsWindows() ? unchecked((int)0x80070011) : 18;

        await AtomicFileWriter.WriteAllBytesAsync(
            targetPath,
            Encoding.UTF8.GetBytes("{\"v\":2}"),
            writeAction: null,
            logger: logger,
            moveAction: (_, _) =>
            {
                moveAttempts++;
                throw new IOException("Invalid cross-device link", mountRefusalHResult);
            },
            retryDelayAsync: (_, _) => Task.CompletedTask);

        Assert.Equal(1, moveAttempts);
        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(targetPath));
        Assert.Single(logger.Messages);
        Assert.Contains("in place", logger.Messages[0], StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task AtomicFileWriter_MoveTransientLock_RetriesAndSucceeds()
    {
        var targetPath = Path.Combine(_folder, "retried.json");
        await File.WriteAllTextAsync(targetPath, "{\"v\":1}");
        var attempts = 0;
        var recordedDelays = new List<int>();
        var logger = new ListLogger();

        await AtomicFileWriter.WriteAllBytesAsync(
            targetPath,
            Encoding.UTF8.GetBytes("{\"v\":2}"),
            writeAction: null,
            logger: logger,
            moveAction: (src, dst) =>
            {
                attempts++;
                if (attempts < 3)
                    throw new IOException("Simulated antivirus lock", unchecked((int)0x80070020));
                File.Move(src, dst, overwrite: true);
            },
            retryDelayAsync: (ms, _) =>
            {
                recordedDelays.Add(ms);
                return Task.CompletedTask;
            });

        Assert.Equal(3, attempts);
        Assert.Equal([40, 80], recordedDelays);
        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(targetPath));
        Assert.Empty(logger.Messages);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task AtomicFileWriter_MovePersistentLock_StopsAfterMaxAttemptsWithoutInPlaceFallback()
    {
        var targetPath = Path.Combine(_folder, "locked.json");
        await File.WriteAllTextAsync(targetPath, "{\"v\":1}");
        var attempts = 0;
        var recordedDelays = new List<int>();
        var logger = new ListLogger();

        await Assert.ThrowsAsync<IOException>(() =>
            AtomicFileWriter.WriteAllBytesAsync(
                targetPath,
                Encoding.UTF8.GetBytes("{\"v\":2}"),
                writeAction: null,
                logger: logger,
                moveAction: (_, _) =>
                {
                    attempts++;
                    throw new IOException("Persistent lock", unchecked((int)0x80070020));
                },
                retryDelayAsync: (ms, _) =>
                {
                    recordedDelays.Add(ms);
                    return Task.CompletedTask;
                }));

        Assert.Equal(8, attempts);
        Assert.Equal([40, 80, 120, 160, 200, 240, 280], recordedDelays);
        Assert.Equal("{\"v\":1}", await File.ReadAllTextAsync(targetPath));
        Assert.Empty(logger.Messages);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task AtomicFileWriter_SymlinkTarget_UpdatesLinkedFileAndPreservesSymlink()
    {
        var realDir = Path.Combine(_folder, "real-target");
        Directory.CreateDirectory(realDir);
        var realPath = Path.Combine(realDir, "appsettings.real.json");
        var linkPath = Path.Combine(_folder, "appsettings.json");
        await File.WriteAllTextAsync(realPath, "{\"v\":1}");
        File.CreateSymbolicLink(linkPath, realPath);

        await AtomicFileWriter.WriteAllTextAsync(linkPath, "{\"v\":2}");

        var resolved = File.ResolveLinkTarget(linkPath, returnFinalTarget: true);
        Assert.NotNull(resolved);
        Assert.Equal(Path.GetFullPath(realPath), Path.GetFullPath(resolved!.FullName));
        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(realPath));
        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(linkPath));
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
