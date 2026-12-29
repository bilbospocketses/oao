using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web.Services;

namespace oao.Tests.Services;

/// <summary>On Windows these folders are only created, so there the tests assert just that.</summary>
public sealed class SharedFoldersTests : IDisposable
{
    private const UnixFileMode UserAll =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode SharedWithGroup =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.SetGroup;

    private readonly string _folder = Directory.CreateTempSubdirectory("oao-shared-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Prepare_CreatesTheFolder_AndOpensItToItsGroupOnLinux()
    {
        var path = Path.Combine(_folder, "new", "Checkpoints");

        SharedFolders.Prepare(path, NullLogger.Instance);

        Assert.True(Directory.Exists(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(SharedWithGroup, File.GetUnixFileMode(path) & SharedWithGroup);
    }

    [Fact]
    public void Prepare_AnExistingFolder_KeepsTheRestOfItsMode()
    {
        var path = Directory.CreateDirectory(Path.Combine(_folder, "Checkpoints")).FullName;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UserAll);

        SharedFolders.Prepare(path, NullLogger.Instance);

        Assert.True(Directory.Exists(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UserAll | SharedWithGroup, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Prepare_ALinkToAFolder_OpensThatFolderToItsGroupOnly()
    {
        var target = Directory.CreateDirectory(Path.Combine(_folder, "other-drive")).FullName;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(target, UserAll);
        var link = Path.Combine(_folder, "Checkpoints");
        Directory.CreateSymbolicLink(link, target);

        SharedFolders.Prepare(link, NullLogger.Instance);

        Assert.True(Directory.Exists(link));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UserAll | SharedWithGroup, File.GetUnixFileMode(target));
    }

    [Fact]
    public void Prepare_AFolderItMayNotChange_LogsAWarningAndDoesNotThrow()
    {
        var logger = new Mock<ILogger>();

        SharedFolders.Prepare(
            OperatingSystem.IsWindows() ? Path.Combine(_folder, "not|allowed") : "/proc/self",
            logger.Object);

        var entry = Assert.Single(logger.Invocations, i => i.Method.Name == nameof(ILogger.Log));
        Assert.Equal(LogLevel.Warning, entry.Arguments[0]);
    }

    [Fact]
    public void GroupId_IsTheFoldersGroupOnLinux_AndNullOnWindows()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? null : OwnGroupId(), SharedFolders.GroupId(_folder));
    }

    [Fact]
    public void GroupId_WithoutAFolder_IsNull()
    {
        Assert.Null(SharedFolders.GroupId(Path.Combine(_folder, "missing")));
    }

    private static string OwnGroupId()
    {
        using var id = Process.Start(new ProcessStartInfo("id", "-g") { RedirectStandardOutput = true })!;
        return id.StandardOutput.ReadToEnd().Trim();
    }
}
