using System.Text;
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
}
