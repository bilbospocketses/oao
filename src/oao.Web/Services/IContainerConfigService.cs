using Docker.DotNet.Models;
using oao.Web.Data.Entities;

namespace oao.Web.Services;

public interface IContainerConfigService
{
    /// <summary>Creates the data folders the container mounts and opens them to their group.</summary>
    void PrepareSharedFolders();
    CreateContainerParameters BuildCreateParams(ModelProfile profile);
    Task<int> AllocatePortAsync();
}
