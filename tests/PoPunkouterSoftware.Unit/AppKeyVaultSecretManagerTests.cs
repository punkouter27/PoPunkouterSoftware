using Azure.Security.KeyVault.Secrets;
using PoPunkouterSoftware.Infrastructure;
using Xunit;

namespace PoPunkouterSoftware.Unit;

public sealed class AppKeyVaultSecretManagerTests
{
    private readonly AppKeyVaultSecretManager _manager = new();

    [Fact]
    public void Load_AllowsEnabledAppPrefixedSecret_AndStripsPrefix()
    {
        var props = new SecretProperties("PoPunkouterSoftware--AzureTableStorage--Endpoint") { Enabled = true };
        Assert.True(_manager.Load(props));

        var secret = SecretModelFactory.KeyVaultSecret(props, "https://example.table.core.windows.net");
        Assert.Equal("AzureTableStorage:Endpoint", _manager.GetKey(secret));
    }

    [Theory]
    [InlineData("AzureAI--ApiKey")]
    [InlineData("PoWatch--AzureStorage--ServiceUri")]
    [InlineData("ApplicationInsights--ConnectionString")]
    public void Load_RejectsForeignSecrets(string name)
    {
        var props = new SecretProperties(name) { Enabled = true };
        Assert.False(_manager.Load(props));
    }

    [Fact]
    public void Load_RejectsDisabledAppPrefixedSecret()
    {
        var props = new SecretProperties("PoPunkouterSoftware--GitHub--PersonalAccessToken") { Enabled = false };
        Assert.False(_manager.Load(props));
    }
}
