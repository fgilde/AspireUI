using System.Globalization;
using AspireUI.Server.Models;
using AspireUI.Server.Services.ExternalApps;
using YamlDotNet.Serialization;

// The compose file is what holds an app of a stranger, so the test knows all of it.
public class ExternalAppComposeTests
{
    private static readonly string Revision = new('a', 64);

    internal static ExternalDeploy Deploy(Dictionary<string, string>? env = null, string[]? hosts = null, double? cpus = null, int? memoryMb = null) =>
        new(Revision, 8080, null, hosts ?? [], env ?? [], cpus, memoryMb, null);

    // With what the records give each app and environment.
    private static string Write(ExternalComposeInput input) =>
        ExternalAppCompose.Write(input with { User = "2000000007:2000000007", Inner = "198.18.0.8/29", Outer = "198.18.0.16/29" });

    private static Dictionary<object, object> Parse(string yaml) => new DeserializerBuilder().Build().Deserialize<Dictionary<object, object>>(yaml);
    private static Dictionary<object, object> Map(object node, params string[] path) =>
        path.Aggregate((Dictionary<object, object>)node, (n, key) => (Dictionary<object, object>)n[key]);
    private static List<string> Texts(object node) => [.. ((List<object>)node).Select(o => (string)o)];
    private static string[] Keys(Dictionary<object, object> node) => [.. node.Keys.Select(k => (string)k).Order(StringComparer.Ordinal)];

    // What compose makes of a text: "$$" is a "$", and any other "$" would be a variable.
    private static string Interpolated(object text)
    {
        var rest = ((string)text).Replace("$$", "\u0001");
        Assert.DoesNotContain("$", rest);
        return rest.Replace("\u0001", "$");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("runsc")]
    public void The_compose_file_holds_nothing_but_the_template(string? runtime)
    {
        var text = Write(new("ax1:" + Revision, Deploy(new() { ["API_KEY"] = "k" }, ["https://api.example.com", "https://b.example.com", "https://b.example.com"]),
            new(), 20001, "line one\nline two\n", runtime, AppId: "of-the-app"));
        var file = Parse(text);

        Assert.Equal(["configs", "networks", "services", "volumes"], Keys(file));
        Assert.Equal(["app", "gateway"], Keys(Map(file, "services")));

        var app = Map(file, "services", "app");
        string[] keys = ["cap_drop", "cpus", "environment", "image", "labels", "links", "logging", "mem_limit", "memswap_limit", "networks", "pids_limit",
            "pull_policy", "read_only", "restart", "security_opt", "tmpfs", "user", "volumes"];
        Assert.Equal(runtime is null ? keys : [.. keys.Append("runtime").Order(StringComparer.Ordinal)], Keys(app));
        if (runtime is not null) Assert.Equal("runsc", app["runtime"]);
        Assert.Equal(("ax1:" + Revision, "2000000007:2000000007", "true", "unless-stopped"), (app["image"], app["user"], app["read_only"], app["restart"]));
        Assert.Equal("never", app["pull_policy"]);
        Assert.Equal(["ALL"], Texts(app["cap_drop"]));
        Assert.Equal(["no-new-privileges:true"], Texts(app["security_opt"]));
        Assert.Equal(["/tmp:size=64m,mode=1777"], Texts(app["tmpfs"]));
        Assert.Equal(["inner"], Texts(app["networks"]));
        Assert.Equal(["gateway:api.example.com", "gateway:b.example.com"], Texts(app["links"]));
        Assert.Equal(["API_KEY", "DATA_DIR", "PORT"], Keys(Map(app, "environment")));
        Assert.Equal(("/data", "8080"), (Map(app, "environment")["DATA_DIR"], Map(app, "environment")["PORT"]));

        // One volume, a named one, that takes neither content nor owner from the image.
        var volume = (Dictionary<object, object>)Assert.Single((List<object>)app["volumes"]);
        Assert.Equal(["source", "target", "type", "volume"], Keys(volume));
        Assert.Equal(("volume", "data", "/data"), (volume["type"], volume["source"], volume["target"]));
        Assert.Equal("true", Assert.Single(Map(volume, "volume"), v => (string)v.Key == "nocopy").Value);

        var gateway = Map(file, "services", "gateway");
        Assert.Equal(["cap_drop", "configs", "cpus", "image", "labels", "logging", "mem_limit", "networks", "pids_limit", "ports", "restart", "security_opt"], Keys(gateway));
        Assert.Equal((ExternalAppCompose.GatewayImage, "0.25", "64m", "64"), (gateway["image"], gateway["cpus"], gateway["mem_limit"], gateway["pids_limit"]));
        Assert.Matches(@"\Ahaproxy:\d+\.\d+\.\d+-alpine@sha256:[0-9a-f]{64}\z", ExternalAppCompose.GatewayImage);
        Assert.Equal(["ALL"], Texts(gateway["cap_drop"]));
        Assert.Equal(["no-new-privileges:true"], Texts(gateway["security_opt"]));
        Assert.Equal(["inner", "outer"], Texts(gateway["networks"]));
        Assert.Equal(["20001:8080"], Texts(gateway["ports"]));
        var config = (Dictionary<object, object>)Assert.Single((List<object>)gateway["configs"]);
        Assert.Equal(("gateway", "/usr/local/etc/haproxy/haproxy.cfg", 2), (config["source"], config["target"], config.Count));

        foreach (var (service, size) in new[] { (app, "5m"), (gateway, "1m") })
        {
            Assert.Equal("json-file", Map(service, "logging")["driver"]);
            Assert.Equal((size, "2", 2), (Map(service, "logging", "options")["max-size"], Map(service, "logging", "options")["max-file"], Map(service, "logging", "options").Count));
        }

        Assert.Equal(["inner", "outer"], Keys(Map(file, "networks")));
        var inner = Map(file, "networks", "inner");
        Assert.Equal(["driver_opts", "enable_ipv6", "internal", "ipam", "labels"], Keys(inner));
        Assert.Equal(("true", "false"), (inner["internal"], inner["enable_ipv6"]));
        Assert.Equal("isolated", Assert.Single(Map(inner, "driver_opts"), o => (string)o.Key == "com.docker.network.bridge.gateway_mode_ipv4").Value);
        Assert.Equal(["ipam", "labels"], Keys(Map(file, "networks", "outer")));
        // Addresses of our own: docker has a few dozen networks to give away, for everybody on the host.
        foreach (var (network, subnet) in new[] { (inner, "198.18.0.8/29"), (Map(file, "networks", "outer"), "198.18.0.16/29") })
        {
            Assert.Equal(["config"], Keys(Map(network, "ipam")));
            Assert.Equal(("subnet", subnet), Assert.Single((Dictionary<object, object>)Assert.Single((List<object>)Map(network, "ipam")["config"])) is var one ? (one.Key, one.Value) : default);
        }
        foreach (var labelled in new[] { app, gateway, inner, Map(file, "networks", "outer") })
            Assert.Equal(("aspireui.external", "of-the-app"), Assert.Single(Map(labelled, "labels")) is var l ? (l.Key, l.Value) : default);
        Assert.Equal(["data"], Keys(Map(file, "volumes")));
        Assert.Empty(Map(file, "volumes", "data"));
        Assert.Equal("line one\nline two\n", Assert.Single(Map(file, "configs", "gateway"), c => (string)c.Key == "content").Value);

        foreach (var never in new[] { "privileged", "devices", "cap_add", "pid:", "ipc", "network_mode", "extra_hosts", "docker.sock" }) Assert.DoesNotContain(never, text);
    }

    [Fact]
    public void The_gateway_has_one_thread_and_a_bound_on_connections() =>
        Assert.StartsWith("global\n  maxconn 512\n  nbthread 1\n", ExternalAppCompose.ClosedGateway);

    [Theory]
    [InlineData("a\n  privileged: true")]
    [InlineData("a\r\n    privileged: true\r\n")]
    [InlineData("${HOME}")]
    [InlineData("$HOME $$ $${X:-y} $")]
    [InlineData("\"")]
    [InlineData("'")]
    [InlineData("\\\" # \\n \\")]
    [InlineData("- &a [*a, {b: !!int 1}]")]
    [InlineData("%YAML 1.2\n---\n...")]
    [InlineData("\u0085\u2028\u2029\ufeff\t\u0007 end ")]
    [InlineData("Grüße 漢字 😀")]
    [InlineData("null")]
    [InlineData("")]
    public void Values_cannot_leave_their_place(string value)
    {
        var plain = Parse(Write(new("i:1", Deploy(new() { ["V"] = "v" }), new(), 20001)));
        var text = Write(new("i:1", Deploy(new() { ["V"] = value }), new(), 20001, value));
        var file = Parse(text);

        Assert.Equal(value, Interpolated(Map(file, "services", "app", "environment")["V"]));
        Assert.Equal(value, Interpolated(Map(file, "configs", "gateway")["content"]));
        Assert.All(text, c => Assert.True(c is '\n' or >= ' ' and <= '~'));
        // Nothing else is there, on any level that a value could reach.
        Assert.Equal(Keys(plain), Keys(file));
        Assert.Equal(Keys(Map(plain, "services", "app")), Keys(Map(file, "services", "app")));
        Assert.Equal(["DATA_DIR", "PORT", "V"], Keys(Map(file, "services", "app", "environment")));
        Assert.Equal(["content"], Keys(Map(file, "configs", "gateway")));
    }

    // YAML reads these as null or as a boolean when they stand without quotes, and compose refuses such a key. The
    // parser here reads every key as text, so it is the quotes that count.
    [Theory]
    [InlineData("null")]
    [InlineData("Null")]
    [InlineData("NULL")]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData("FALSE")]
    [InlineData("y")]
    [InlineData("n")]
    [InlineData("yes")]
    [InlineData("no")]
    [InlineData("on")]
    [InlineData("off")]
    [InlineData("API_KEY")]
    public void A_variables_name_is_written_as_a_text(string name)
    {
        var text = Write(new("i:1", Deploy(new() { [name] = "x" }), new(), 20001));

        Assert.Contains($"\n      \"{name}\": \"x\"\n", text);
        Assert.Equal("x", Map(Parse(text), "services", "app", "environment")[name]);
    }

    [Fact]
    public void Limits_are_always_there_and_never_above_those_of_the_token()
    {
        var limits = new ExternalAppLimits(Cpus: 0.5, MemoryMb: 512, Pids: 128);
        string[] Written(double? cpus, int? memory, ExternalAppLimits? of = null)
        {
            var app = Map(Parse(Write(new("i:1", Deploy(cpus: cpus, memoryMb: memory), of ?? limits, 20001))), "services", "app");
            return [(string)app["cpus"], (string)app["mem_limit"], (string)app["memswap_limit"], (string)app["pids_limit"]];
        }

        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("de-DE");   // where a half is "0,5"
            Assert.Equal(["0.5", "512m", "512m", "128"], Written(null, null));
            Assert.Equal(["0.25", "64m", "64m", "128"], Written(0.25, 64));
            Assert.Equal(["0.5", "512m", "512m", "128"], Written(64, 1_000_000));
            Assert.Equal("0.333", Written(1 / 3.0, null)[0]);
        }
        finally { CultureInfo.CurrentCulture = culture; }

        // Zero is "no limit" for docker: it is never written, whoever forgot to check it.
        foreach (var (cpus, memory) in new (double?, int?)[] { (0, null), (-1, null), (0.0004, null), (double.NaN, null), (null, 0), (null, -5) })
            Assert.Throws<ArgumentException>(() => Written(cpus, memory));
        foreach (var bad in new[] { limits with { Pids = 0 }, limits with { Cpus = 0.0001 }, limits with { MemoryMb = 1 } })
            Assert.Throws<ArgumentException>(() => Written(null, null, bad));
    }

    [Theory]
    [InlineData("PORT")]
    [InlineData("DATA_DIR")]
    [InlineData("")]
    [InlineData("1A")]
    [InlineData("A-B")]
    [InlineData("A\n")]
    [InlineData("A: x\n    privileged")]
    public void Names_of_variables_are_checked_where_they_are_written(string name) =>
        Assert.Throws<ArgumentException>(() => Write(new("i:1", Deploy(new() { [name] = "x" }), new(), 20001)));

    // Whoever forgot them: docker would take addresses of its own, and the app the user of its image.
    [Theory]
    [InlineData("", "198.18.0.8/29", "198.18.0.16/29")]
    [InlineData("0:0", "198.18.0.8/29", "198.18.0.16/29")]
    [InlineData("10001", "198.18.0.8/29", "198.18.0.16/29")]
    [InlineData("2000000007:2000000007\n    privileged: true", "198.18.0.8/29", "198.18.0.16/29")]
    [InlineData("100007:100007", "198.18.0.8/29", "198.18.0.16/29")]
    [InlineData("2000000007:0", "198.18.0.8/29", "198.18.0.16/29")]
    [InlineData("2000000007:2000000007", "", "198.18.0.16/29")]
    [InlineData("2000000007:2000000007", "198.18.0.8/29", "")]
    [InlineData("2000000007:2000000007", "198.18.0.8/29", "198.18.0.8/29")]
    [InlineData("2000000007:2000000007", "198.18.0.8/29", "0.0.0.0/0")]
    [InlineData("2000000007:2000000007", "198.18.0.8/29", "fd00::/64")]
    public void Without_a_user_and_networks_of_its_own_nothing_is_written(string user, string inner, string outer) =>
        Assert.Throws<ArgumentException>(() => ExternalAppCompose.Write(new("i:1", Deploy(), new(), 20001, User: user, Inner: inner, Outer: outer)));

    [Theory]
    [InlineData("https://api.example.com", "api.example.com")]
    [InlineData("https://a-b.xn--bcher-kva.example", "a-b.xn--bcher-kva.example")]
    [InlineData("api.example.com", null)]
    [InlineData("http://api.example.com", null)]
    [InlineData("https://api.example.com/", null)]
    [InlineData("https://api.example.com:444", null)]
    [InlineData("https://API.example.com", null)]
    [InlineData("https://user@example.com", null)]
    [InlineData("https://*.example.com", null)]
    [InlineData("https://localhost", null)]
    [InlineData("https://gateway", null)]
    [InlineData("https://10.0.0.1", null)]
    [InlineData("https://[::1]", null)]
    [InlineData("https://example.com\n", null)]
    [InlineData("https://-a.example.com", null)]
    [InlineData("https://a..example.com", null)]
    [InlineData(null, null)]
    public void A_host_is_a_name_and_nothing_else(string? origin, string? host)
    {
        Assert.Equal(host, ExternalAppCompose.HostOf(origin));
        if (host is null) Assert.Throws<ArgumentException>(() => Write(new("i:1", Deploy(hosts: [origin!]), new(), 20001)));
    }
}
