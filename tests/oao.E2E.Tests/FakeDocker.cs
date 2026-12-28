using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using Moq;

namespace oao.E2E.Tests;

/// <summary>
/// Docker as the app uses it, with the containers kept in memory. A call that is not set up here fails.
/// </summary>
internal sealed class FakeDocker
{
    private readonly ConcurrentDictionary<string, Container> _containers = new();
    private readonly ConcurrentDictionary<string, Exec> _execs = new();
    private readonly ConcurrentBag<NetworkResponse> _networks = [];
    private readonly TaskCompletionSource<string> _speechRequest =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Container(CreateContainerParameters Settings)
    {
        public volatile bool Running;
    }

    private sealed record Exec(string ContainerId, IList<string> Command)
    {
        public volatile bool Running;
    }

    public IDockerClient Client { get; }

    /// <summary>One second of silence.</summary>
    public static byte[] Wav { get; } = CreateWav();

    public CreateContainerParameters[] Containers => [.. _containers.Values.Select(c => c.Settings)];

    /// <summary>Completes with the request the app sends to Fish Speech, once it sends one.</summary>
    public Task<string> SpeechRequest => _speechRequest.Task;

    public FakeDocker()
    {
        var containers = new Mock<IContainerOperations>(MockBehavior.Strict);
        containers.Setup(c => c.CreateContainerAsync(It.IsAny<CreateContainerParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateContainerParameters settings, CancellationToken _) =>
            {
                var id = NewId();
                _containers[id] = new Container(settings);
                return new CreateContainerResponse { ID = id };
            });
        containers.Setup(c => c.StartContainerAsync(It.IsAny<string>(), It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, ContainerStartParameters _, CancellationToken _) => Find(id).Running = true);
        containers.Setup(c => c.StopContainerAsync(It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, ContainerStopParameters _, CancellationToken _) =>
            {
                Find(id).Running = false;
                return true;
            });
        // No address on the app's network, so the app uses the port on this machine.
        containers.Setup(c => c.InspectContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) =>
            {
                var running = Find(id).Running;
                return new ContainerInspectResponse
                {
                    ID = id,
                    State = new ContainerState { Running = running, Status = running ? "running" : "exited" }
                };
            });
        containers.Setup(c => c.GetContainerLogsAsync(It.IsAny<string>(), false, It.IsAny<ContainerLogsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MultiplexedStream(
                new MemoryStream(Encoding.UTF8.GetBytes("Startup complete\n")), multiplexed: false));

        var execs = new Mock<IExecOperations>(MockBehavior.Strict);
        execs.Setup(e => e.ExecCreateContainerAsync(It.IsAny<string>(), It.IsAny<ContainerExecCreateParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string containerId, ContainerExecCreateParameters settings, CancellationToken _) =>
            {
                var id = NewId();
                _execs[id] = new Exec(containerId, settings.Cmd);
                return new ContainerExecCreateResponse { ID = id };
            });
        execs.Setup(e => e.StartAndAttachContainerExecAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, bool _, CancellationToken _) =>
            {
                StartExec(_execs[id]);
                return new MultiplexedStream(new MemoryStream(), multiplexed: false);
            });
        execs.Setup(e => e.InspectContainerExecAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => new ContainerExecInspectResponse { Running = _execs[id].Running });

        var networks = new Mock<INetworkOperations>(MockBehavior.Strict);
        networks.Setup(n => n.ListNetworksAsync(It.IsAny<NetworksListParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _networks.ToList());
        networks.Setup(n => n.CreateNetworkAsync(It.IsAny<NetworksCreateParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NetworksCreateParameters settings, CancellationToken _) =>
            {
                var id = NewId();
                _networks.Add(new NetworkResponse { ID = id, Name = settings.Name });
                return new NetworksCreateResponse { ID = id };
            });

        var client = new Mock<IDockerClient>(MockBehavior.Strict);
        client.Setup(c => c.Containers).Returns(containers.Object);
        client.Setup(c => c.Exec).Returns(execs.Object);
        client.Setup(c => c.Networks).Returns(networks.Object);
        client.Setup(c => c.Dispose());
        Client = client.Object;
    }

    /// <summary>Writes the audio of the speech that is being made, and ends its command.</summary>
    public void FinishSpeech()
    {
        var exec = _execs.Values.Single(e => e.Running);
        File.WriteAllBytes(HostPath(exec, Argument(exec, "--output")), Wav);
        exec.Running = false;
    }

    /// <summary>Whether a request to Fish Speech is still running in a container.</summary>
    public bool IsSpeaking => _execs.Values.Any(e => e.Running);

    private void StartExec(Exec exec)
    {
        switch (exec.Command[0])
        {
            case "curl":
                exec.Running = true;
                _speechRequest.TrySetResult(File.ReadAllText(HostPath(exec, Argument(exec, "-d").TrimStart('@'))));
                break;
            case "pkill":
                foreach (var request in _execs.Values.Where(e => e.ContainerId == exec.ContainerId))
                    request.Running = false;
                break;
            default:
                throw new NotSupportedException($"The stand-in for Docker does not run '{exec.Command[0]}'.");
        }
    }

    private static string Argument(Exec exec, string name) => exec.Command[exec.Command.IndexOf(name) + 1];

    /// <summary>The file on this machine behind a path in the container, by the container's own folder settings.</summary>
    private string HostPath(Exec exec, string containerPath)
    {
        foreach (var bind in Find(exec.ContainerId).Settings.HostConfig.Binds)
        {
            // The last colon, because a Windows path holds one too.
            var colon = bind.LastIndexOf(':');
            var folder = bind[(colon + 1)..] + "/";
            if (containerPath.StartsWith(folder, StringComparison.Ordinal))
                return Path.Combine(bind[..colon], containerPath[folder.Length..]);
        }

        throw new FileNotFoundException("The container cannot reach this file.", containerPath);
    }

    private Container Find(string id) => _containers.TryGetValue(id, out var container)
        ? container
        : throw new DockerContainerNotFoundException(HttpStatusCode.NotFound, id);

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static byte[] CreateWav()
    {
        const int sampleRate = 8000;
        const int dataSize = sampleRate * 2;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);
        writer.Write(new byte[dataSize]);
        return stream.ToArray();
    }
}
