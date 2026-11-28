using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Safety;
using WinVelo.Core.Utilities;

namespace WinVelo.Modules.Network;

public sealed partial class DnsProviderDefinition : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string PrimaryDns { get; init; }
    public string SecondaryDns { get; init; } = string.Empty;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPing))]
    private int _pingMs = -1;

    public bool HasPing => PingMs >= 0;
}

public interface IDnsService
{
    IReadOnlyList<DnsProviderDefinition> GetProviders();
    Task<int> PingDnsAsync(string ip, CancellationToken cancellationToken = default);
    Task<bool> ApplyDnsAsync(DnsProviderDefinition provider, CancellationToken cancellationToken = default);
}

public sealed class DnsService : IDnsService
{
    private readonly IShellService _shell;

    public DnsService(IShellService shell)
    {
        _shell = shell;
    }

    public IReadOnlyList<DnsProviderDefinition> GetProviders()
    {
        return new List<DnsProviderDefinition>
        {
            new()
            {
                Id = "dns.cloudflare.standard",
                Name = "Cloudflare DNS",
                Description = "Fast, privacy-focused DNS resolver that never sells browsing data.",
                PrimaryDns = "1.1.1.1",
                SecondaryDns = "1.0.0.1"
            },
            new()
            {
                Id = "dns.cloudflare.security",
                Name = "Cloudflare Malware Blocking",
                Description = "Automatically blocks known malware, malicious domains, and phishing.",
                PrimaryDns = "1.1.1.2",
                SecondaryDns = "1.0.0.2"
            },
            new()
            {
                Id = "dns.google.public",
                Name = "Google Public DNS",
                Description = "High-performance global anycast network DNS resolver.",
                PrimaryDns = "8.8.8.8",
                SecondaryDns = "8.8.4.4"
            },
            new()
            {
                Id = "dns.quad9.secure",
                Name = "Quad9 DNS",
                Description = "Swiss-based privacy DNS that blocks malicious domains using threat intelligence.",
                PrimaryDns = "9.9.9.9",
                SecondaryDns = "149.112.112.112"
            },
            new()
            {
                Id = "dns.adguard.standard",
                Name = "AdGuard DNS",
                Description = "Blocks advertising servers, tracking domains, and analytical telemetry.",
                PrimaryDns = "94.140.14.14",
                SecondaryDns = "94.140.15.15"
            },
            new()
            {
                Id = "dns.dhcp.default",
                Name = "Automatic (DHCP)",
                Description = "Revert to your local router or Internet Service Provider default DNS.",
                PrimaryDns = "DHCP",
                SecondaryDns = "DHCP"
            }
        };
    }

    public async Task<int> PingDnsAsync(string ip, CancellationToken cancellationToken = default)
    {
        if (ip.Equals("DHCP", StringComparison.OrdinalIgnoreCase)) return 0;

        if (TestModeManager.IsTestMode)
        {
            return ip switch
            {
                "1.1.1.1" => 12,
                "1.1.1.2" => 14,
                "8.8.8.8" => 18,
                "9.9.9.9" => 24,
                "94.140.14.14" => 32,
                _ => 20
            };
        }

        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ip, 1200);
            if (reply.Status == IPStatus.Success)
            {
                return (int)reply.RoundtripTime;
            }
            return -1;
        }
        catch
        {
            return -1;
        }
    }

    public async Task<bool> ApplyDnsAsync(DnsProviderDefinition provider, CancellationToken cancellationToken = default)
    {
        string script;
        try
        {
            script = SafeCommands.SetDnsServers(provider.PrimaryDns, provider.SecondaryDns);
        }
        catch (ArgumentException)
        {
            return false;
        }

        var res = await _shell.ExecutePowerShellAsync(script, 30);
        return res.Success;
    }
}
