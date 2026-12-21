using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using GrainWallet.Api.Db;
using Testcontainers.PostgreSql;

namespace GrainWallet.Tests.Component.Db;

/// <summary>
/// Starts a real Orleans silo on databases prepared by <see cref="SchemaBootstrap"/>. A missing clustering script only shows up when the silo reads its membership queries at startup, so checking the tables is not enough.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SchemaBootstrapTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orleans")
        .Build();

    public Task InitializeAsync() => _postgres.StartAsync();

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    [Fact]
    public async Task Silo_Joins_Its_Cluster_On_An_Empty_Database()
    {
        await BootstrapAsync();
        await BootstrapAsync();

        await AssertSiloBecomesActiveAsync();
    }

    [Fact]
    public async Task Silo_Joins_Its_Cluster_On_A_Database_Made_Before_The_Clustering_Script()
    {
        await RunScriptAsync("PostgreSQL-Main.sql");
        await RunScriptAsync("PostgreSQL-Persistence.sql");

        await BootstrapAsync();

        await AssertSiloBecomesActiveAsync();
    }

    private Task BootstrapAsync() =>
        SchemaBootstrap.EnsureOrleansSchemaAsync(_postgres.GetConnectionString(), NullLogger.Instance);

    private async Task AssertSiloBecomesActiveAsync()
    {
        DbProviderFactories.RegisterFactory("Npgsql", NpgsqlFactory.Instance);
        var (siloPort, gatewayPort) = FreePorts();

        using var host = new HostBuilder()
            .UseOrleans(silo => silo
                .UseAdoNetClustering(options =>
                {
                    options.Invariant = "Npgsql";
                    options.ConnectionString = _postgres.GetConnectionString();
                })
                .ConfigureEndpoints(IPAddress.Loopback, siloPort, gatewayPort))
            .Build();

        await host.StartAsync();
        try
        {
            var active = await ScalarAsync<long>(
                $"SELECT COUNT(*) FROM orleansmembershiptable WHERE port = {siloPort} AND status = {(int)SiloStatus.Active}");
            Assert.Equal(1, active);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private async Task RunScriptAsync(string fileName)
    {
        var assembly = typeof(SchemaBootstrap).Assembly;
        await using var stream = assembly.GetManifestResourceStream($"GrainWallet.Api.Db.Schema.{fileName}")
            ?? throw new InvalidOperationException($"Embedded resource '{fileName}' not found.");
        using var reader = new StreamReader(stream);
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(await reader.ReadToEndAsync(), connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static (int Silo, int Gateway) FreePorts()
    {
        using var silo = new TcpListener(IPAddress.Loopback, 0);
        using var gateway = new TcpListener(IPAddress.Loopback, 0);
        silo.Start();
        gateway.Start();
        return (((IPEndPoint)silo.LocalEndpoint).Port, ((IPEndPoint)gateway.LocalEndpoint).Port);
    }
}
