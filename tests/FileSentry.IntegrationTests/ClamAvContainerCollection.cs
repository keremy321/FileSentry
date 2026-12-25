using System.Net;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace FileSentry.IntegrationTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ClamAvContainerCollection : ICollectionFixture<ClamAvContainerFixture>
{
    public const string Name = "Real ClamAV";
}

public sealed class ClamAvContainerFixture : IAsyncLifetime
{
    private const int ClamAvPort = 3310;

    private readonly IContainer _container = new ContainerBuilder(TestContainerImages.ClamAv)
        .WithImagePullPolicy(TestContainerImages.PullPolicy)
        .WithEnvironment("CLAMD_STARTUP_TIMEOUT", "180")
        .WithPortBinding(ClamAvPort, assignRandomHostPort: true)
        .WithCreateParameterModifier(BindPortsToLoopback)
        .WithWaitStrategy(Wait.ForUnixContainer()
            .UntilInternalTcpPortIsAvailable(ClamAvPort))
        .Build();

    public string ContainerId => _container.Id;

    public string Host => IPAddress.Loopback.ToString();

    public int Port => _container.GetMappedPublicPort(ClamAvPort);

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    // clamd has no authentication, and Testcontainers publishes ports on all interfaces.
    private static void BindPortsToLoopback(CreateContainerParameters parameters)
    {
        foreach (PortBinding binding in parameters.HostConfig!.PortBindings!.Values.SelectMany(bindings => bindings))
        {
            binding.HostIP = IPAddress.Loopback.ToString();
        }
    }
}
