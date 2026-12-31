using System.Net;

namespace AspireUI.Server.Services.ExternalApps;

public static class ExternalAppNetworks
{
    public static readonly IPNetwork Default = IPNetwork.Parse("198.18.0.0/15");
    public static IPNetwork? Range(string? setting) => Default;
    public static IReadOnlyList<string>? Refused(string? setting) => [];
}
