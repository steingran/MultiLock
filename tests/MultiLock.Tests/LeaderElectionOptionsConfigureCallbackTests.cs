using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using MultiLock.Consul;
using MultiLock.PostgreSQL;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Checks that every leader-election option can be set through the
/// <c>AddXxxLeaderElection(options => ...)</c> configure callback (issue #145).
/// </summary>
public class LeaderElectionOptionsConfigureCallbackTests
{
    [Fact]
    public void AddConsulLeaderElection_ConfigureCallback_ShouldSetAllOptions()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddConsulLeaderElection(options =>
        {
            options.Address = "http://consul:8500";
            options.Datacenter = "dc2";
            options.Token = "token";
            options.KeyPrefix = "custom-prefix";
            options.SessionTtl = TimeSpan.FromSeconds(30);
            options.SessionLockDelay = TimeSpan.FromSeconds(5);
        });

        // Assert
        using ServiceProvider provider = services.BuildServiceProvider();
        ConsulLeaderElectionOptions options = provider.GetRequiredService<IOptions<ConsulLeaderElectionOptions>>().Value;
        options.Address.ShouldBe("http://consul:8500");
        options.Datacenter.ShouldBe("dc2");
        options.Token.ShouldBe("token");
        options.KeyPrefix.ShouldBe("custom-prefix");
        options.SessionTtl.ShouldBe(TimeSpan.FromSeconds(30));
        options.SessionLockDelay.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void AddPostgreSqlLeaderElection_ConfigureCallback_ShouldSetAllOptions()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddPostgreSqlLeaderElection(options =>
        {
            options.ConnectionString = "Host=localhost;Database=test";
            options.TableName = "custom_table";
            options.SchemaName = "custom_schema";
            options.AutoCreateTable = false;
            options.CommandTimeoutSeconds = 90;
        });

        // Assert
        using ServiceProvider provider = services.BuildServiceProvider();
        PostgreSqlLeaderElectionOptions options = provider.GetRequiredService<IOptions<PostgreSqlLeaderElectionOptions>>().Value;
        options.ConnectionString.ShouldBe("Host=localhost;Database=test");
        options.TableName.ShouldBe("custom_table");
        options.SchemaName.ShouldBe("custom_schema");
        options.AutoCreateTable.ShouldBeFalse();
        options.CommandTimeoutSeconds.ShouldBe(90);
    }

    [Fact]
    public void AddAzureBlobStorageLeaderElection_ConfigureCallback_ShouldSetAllOptions()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddAzureBlobStorageLeaderElection(options =>
        {
            options.ConnectionString = "UseDevelopmentStorage=true";
            options.ContainerName = "custom-container";
            options.AutoCreateContainer = false;
            options.LeaseDuration = TimeSpan.FromSeconds(30);
        });

        // Assert
        using ServiceProvider provider = services.BuildServiceProvider();
        AzureBlobStorageLeaderElectionOptions options = provider.GetRequiredService<IOptions<AzureBlobStorageLeaderElectionOptions>>().Value;
        options.ConnectionString.ShouldBe("UseDevelopmentStorage=true");
        options.ContainerName.ShouldBe("custom-container");
        options.AutoCreateContainer.ShouldBeFalse();
        options.LeaseDuration.ShouldBe(TimeSpan.FromSeconds(30));
    }
}
