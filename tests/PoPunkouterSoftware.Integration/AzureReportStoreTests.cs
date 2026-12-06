using Microsoft.Extensions.Configuration;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Integration;

public class AzureReportStoreNoConnectionTests
{
    [Fact]
    public async Task LoadAsync_WhenConnectionStringIsEmpty_ReturnsFailureResult()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureTableStorage:ConnectionString"] = "",
                ["AzureTableStorage:Endpoint"] = "",
            })
            .Build();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureReportStore>.Instance;
        using var store = new AzureReportStore(logger, config);
        var result = await store.LoadAsync();
        result.Should().NotBeNull();
        result!.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("Table client not available");
    }

    [Theory]
    [InlineData("UseDevelopmentStorage=true", "")]
    [InlineData("", "http://127.0.0.1:10002/devstoreaccount1")]
    [InlineData("", "http://localhost:10002/devstoreaccount1")]
    public async Task LoadAsync_WhenConfiguredWithLocalEmulator_RefusesAndReturnsFailure(string connectionString, string endpoint)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureTableStorage:ConnectionString"] = connectionString,
                ["AzureTableStorage:Endpoint"] = endpoint,
            })
            .Build();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureReportStore>.Instance;
        using var store = new AzureReportStore(logger, config);
        var result = await store.LoadAsync();
        result.Should().NotBeNull();
        result!.IsSuccess.Should().BeFalse("local emulator / Azurite must always be refused in favor of cloud Azure Table Storage");
        result.Error.Should().Contain("Table client not available");
    }
}
