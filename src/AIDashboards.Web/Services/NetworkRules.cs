using System.Net;

namespace AIDashboards.Web.Services;

/// <summary>Passwords and business numbers must not cross a network unencrypted, so such an address stops the app.</summary>
public static class NetworkRules
{
    /// <summary>The computer's own settings, kept with the data so that an upgrade does not replace them.</summary>
    public const string SettingsFile = "settings.json";
    public const string ErrorFile = "startup-error.txt";

    /// <summary>Every address the server could be told to listen on, whichever setting wins.</summary>
    private static IEnumerable<string> Addresses(IConfiguration settings)
    {
        static string[] Split(string? list) =>
            (list ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var urls = Split(settings["urls"]);
        // Ports without a host mean every network card. They only count when there are no addresses.
        return (urls.Length > 0 ? urls : Split(settings["http_ports"]).Select(p => $"http://*:{p}"))
            .Concat(settings.GetSection("Kestrel:Endpoints").GetChildren().Select(e => e["Url"] ?? "").Where(u => u.Length > 0));
    }

    private static bool OnlyThisComputer(BindingAddress address) => address.IsUnixPipe || address.IsNamedPipe ||
        address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(address.Host, out var ip) && IPAddress.IsLoopback(ip);

    /// <summary>Why the app may not start, or null.</summary>
    public static string? Problem(IConfiguration settings)
    {
        foreach (var text in Addresses(settings))
        {
            BindingAddress address;
            try
            {
                address = BindingAddress.Parse(text);
            }
            catch (FormatException)
            {
                return $"The address \"{text}\" cannot be read. Use one like https://0.0.0.0:5443.";
            }
            if (!address.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && !OnlyThisComputer(address))
                return $"The address {text} would let other computers open the app without encryption. " +
                       "Use https with a certificate, or localhost to allow only this computer.";
        }
        return null;
    }
}
