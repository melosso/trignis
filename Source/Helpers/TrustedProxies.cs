using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

namespace Trignis.Helpers;

/// <summary>Forwarded-header options trusting loopback and configured proxies.</summary>
public static class TrustedProxies
{
    /// <summary>Reads a comma-separated value (environment variable), else the JSON array.</summary>
    public static string[]? Read(IConfiguration config)
    {
        var section = config.GetSection("WebHost:TrustedProxies");
        return section.Value is { Length: > 0 } list
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : section.Get<string[]>();
    }

    /// <summary>Accepts addresses and CIDR ranges; returns unparsable entries.</summary>
    public static ForwardedHeadersOptions CreateOptions(IEnumerable<string>? entries, out IReadOnlyList<string> invalid)
    {
        // Defaults already trust loopback.
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
        };

        var rejected = new List<string>();
        foreach (var raw in entries ?? [])
        {
            var entry = raw.Trim();
            if (IPAddress.TryParse(entry, out var address))
                options.KnownProxies.Add(address);
            else if (System.Net.IPNetwork.TryParse(entry, out var network))
                options.KnownIPNetworks.Add(network);
            else
                rejected.Add(raw);
        }

        invalid = rejected;
        return options;
    }
}
