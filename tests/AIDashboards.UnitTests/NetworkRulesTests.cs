using AIDashboards.Web.Services;
using Microsoft.Extensions.Configuration;

namespace AIDashboards.UnitTests;

public sealed class NetworkRulesTests
{
    private static string? Problem(params (string Key, string Value)[] settings) => NetworkRules.Problem(
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build());

    [Theory]
    [InlineData("http://localhost:5140")]
    [InlineData("http://127.0.0.1:5140;http://[::1]:5140")]
    [InlineData("https://0.0.0.0:5443;http://localhost:5140")]
    [InlineData("https://dashboards.example.local")]
    [InlineData("")]
    public void Safe_addresses_are_allowed(string urls) => Assert.Null(Problem(("Urls", urls)));

    [Theory]
    [InlineData("http://0.0.0.0:5140")]
    [InlineData("http://*:80")]
    [InlineData("http://+:80")]
    [InlineData("http://[::]:80")]
    [InlineData("http://192.168.1.5:5140")]
    [InlineData("http://dashboards.example.local")]
    [InlineData("HTTP://localhost.example.com")]
    [InlineData("https://0.0.0.0:5443; http://0.0.0.0:5140")]
    [InlineData("not an address")]
    public void An_address_others_could_open_without_encryption_is_refused(string urls) => Assert.NotNull(Problem(("Urls", urls)));

    [Fact]
    public void Every_way_of_setting_an_address_is_checked()
    {
        const string local = "http://localhost:5140";
        Assert.NotNull(Problem(("Urls", local), ("Kestrel:Endpoints:Any:Url", "http://0.0.0.0:80")));
        Assert.Null(Problem(("Urls", local), ("Kestrel:Endpoints:Any:Url", "https://0.0.0.0:443")));
        Assert.NotNull(Problem(("HTTP_PORTS", "8080")));
        Assert.Null(Problem(("Urls", local), ("HTTP_PORTS", "8080")));
    }
}
