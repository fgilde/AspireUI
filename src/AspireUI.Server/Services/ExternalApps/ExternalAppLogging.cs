namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// Keeps the addresses of requests out of the log: the queries of an app's visitors hold access tokens and sign-in codes.
/// </summary>
public static class ExternalAppLogging
{
    // Both write the address of every request at Information.
    private static readonly (string Category, string Writer)[] Quiet =
    [
        ("Yarp", "Yarp.ReverseProxy.Forwarder.HttpForwarder"),
        ("Microsoft.AspNetCore", "Microsoft.AspNetCore.Hosting.Diagnostics"),
    ];

    /// <summary>
    /// Only a setting that names one of the categories, or a part of it, lets it write below Warning. A level for everything
    /// does not, also not one for a single provider, which would win over every setting for all of them.
    /// </summary>
    // After the configuration and not as a filter: only then are the rules known, and the options are made again, with
    // this, each time the configuration is reloaded.
    public static ILoggingBuilder QuietAddresses(this ILoggingBuilder logging)
    {
        logging.Services.PostConfigure<LoggerFilterOptions>(options =>
        {
            foreach (var provider in options.Rules.Select(r => r.ProviderName).Append(null).Distinct().ToList())
                foreach (var (category, writer) in Quiet)
                {
                    var own = options.Rules.Where(r => r.ProviderName == provider).ToList();
                    if (own.Any(r => category.Equals(r.CategoryName, StringComparison.OrdinalIgnoreCase))) continue;
                    // What would count now, by the order of the logger factory: the longest category, then the last rule.
                    var now = own.Where(r => Covers(r.CategoryName, writer) && r.CategoryName?.StartsWith(category, StringComparison.OrdinalIgnoreCase) != true)
                        .OrderBy(r => r.CategoryName?.Length ?? 0).LastOrDefault();
                    // A provider without such a rule follows the ones for all.
                    if (now is null && provider is not null) continue;
                    var level = now is null ? options.MinLevel : now.LogLevel ?? LogLevel.Trace;
                    options.Rules.Add(new(provider, category, level > LogLevel.Warning ? level : LogLevel.Warning, now?.Filter));
                }
        });
        return logging;
    }

    // As the logger factory compares: the beginning of a name, or what stands around one "*".
    private static bool Covers(string? rule, string writer)
    {
        if (rule is null) return true;
        var parts = rule.Split('*', 2);
        return writer.StartsWith(parts[0], StringComparison.OrdinalIgnoreCase)
            && (parts.Length == 1 || writer.EndsWith(parts[1], StringComparison.OrdinalIgnoreCase));
    }
}
