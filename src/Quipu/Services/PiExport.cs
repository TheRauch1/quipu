using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Quipu.Config;

namespace Quipu.Services;

/// <summary>
/// Builds models.json for the pi coding agent (~/.pi/agent/models.json): one "quipu" provider at Quipu's own /v1
/// endpoint (see <see cref="ModelRouter"/>) listing every model, so pi switches models by name and Quipu starts them.
/// Context and output limits come from each model's command line; vision and reasoning support from the server's
/// /props (live when the model runs, else what it reported the last time it ran).
/// </summary>
public sealed class PiExportService(ConfigStore config, InstanceManager instances, CapabilityStore capabilities, ModelRouter router)
{
    public const string ProviderId = "quipu";
    private static readonly string[] PiThinkingLevels = ["minimal", "low", "medium", "high", "xhigh", "max"];

    /// <param name="name">One model, or null for every downloaded model.</param>
    public async Task<PiExport> ExportAsync(string? name, string? host, string? requestHost, CancellationToken ct)
    {
        var cfg = config.Current;
        List<(string Name, ModelProfile Profile)> models;
        if (name is null)
        {
            models = router.Available().ToList();
            if (models.Count == 0) throw new InvalidOperationException("No downloaded models yet, so there is nothing to export.");
        }
        else
        {
            var key = cfg.Models.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? throw new KeyNotFoundException($"Model '{name}' is not configured");
            models = [(key, cfg.Models[key])];
        }
        var notes = new List<string>();

        // pi talks to Quipu, not to the model servers: the address is Quipu's listen address
        var listen = new Uri(cfg.Server.Listen);
        var hosts = new List<string>();
        var bindsAll = listen.Host is "0.0.0.0" or "[::]" or "::" or "+" or "*";
        if (bindsAll || listen.IsLoopback || listen.Host == "localhost") hosts.Add("127.0.0.1");
        if (bindsAll) hosts.AddRange(LanAddresses(cfg.Server.AllowedNetworks));
        else if (!hosts.Contains(listen.Host)) hosts.Add(listen.Host);
        if (hosts is ["127.0.0.1"])
            notes.Add($"Quipu only listens on this PC ({cfg.Server.Listen}), so pi must run here too. To use pi from another machine, " +
                      "set server.listen to http://0.0.0.0:" + listen.Port + " and server.allowedNetworks (or server.apiKey).");
        else if ((cfg.Server.AllowedNetworks ?? []).Count == 0 && string.IsNullOrEmpty(cfg.Server.ApiKey))
            notes.Add("Other machines are refused until server.allowedNetworks or server.apiKey is set.");

        var chosen = host is { Length: > 0 } && hosts.Contains(host) ? host
            : requestHost is { Length: > 0 } && hosts.Contains(requestHost) ? requestHost
            : hosts[0];
        var baseUrl = $"http://{(chosen.Contains(':') ? $"[{chosen}]" : chosen)}:{listen.Port}/v1";

        var entries = new JsonArray();
        var unchecked_ = new List<string>();
        foreach (var (n, m) in models)
        {
            var (entry, known) = await ModelEntryAsync(cfg, n, m, ct);
            entries.Add(entry);
            if (!known) unchecked_.Add(n);
        }
        if (unchecked_.Count > 0)
            notes.Add($"Reasoning and vision support of {string.Join(", ", unchecked_)} are guessed: Quipu hasn't seen " +
                      (unchecked_.Count == 1 ? "it" : "them") + " running yet. Start each once (or send it a request) and export again.");

        var provider = new JsonObject
        {
            ["name"] = "Quipu",
            ["baseUrl"] = baseUrl,
            ["api"] = "openai-completions",
            // pi only lists providers with a key; Quipu checks it only when server.apiKey is set
            ["apiKey"] = string.IsNullOrEmpty(cfg.Server.ApiKey) ? "quipu" : cfg.Server.ApiKey,
            ["compat"] = BaseCompat(),
            ["models"] = entries,
        };
        var doc = new JsonObject
        {
            ["$schema"] = "https://pi.dev/schemas/models.schema.json",
            ["providers"] = new JsonObject { [ProviderId] = provider },
        };

        return new PiExport(doc, ProviderId, baseUrl, chosen, hosts, unchecked_, notes,
            @"%USERPROFILE%\.pi\agent\models.json  (Linux/macOS: ~/.pi/agent/models.json)");
    }

    private async Task<(JsonObject Entry, bool Known)> ModelEntryAsync(QuipuConfig cfg, string name, ModelProfile m, CancellationToken ct)
    {
        var (_, args) = instances.PreviewCommand(name);
        string? Arg(params string[] names)
        {
            string? value = null; // last one wins, like llama-server
            for (var i = 0; i < args.Count - 1; i++)
                if (names.Contains(args[i])) value = args[i + 1];
            return value;
        }
        int? IntArg(params string[] names) =>
            int.TryParse(Arg(names), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

        var key = CapabilityStore.KeyFor(cfg, m);
        var caps = instances.Get(name) is { State: InstanceState.Ready } inst
            ? await capabilities.ProbeAsync(inst.Url, name, key, ct) ?? capabilities.Get(name, key)
            : capabilities.Get(name, key);

        var parallel = Math.Max(1, IntArg("-np", "--parallel") ?? 1);
        var ctx = IntArg("-c", "--ctx-size") is > 0 and var c ? c : caps?.ContextSize ?? 0;
        ctx = ctx > 0 ? ctx / parallel : 128000; // each slot gets its share of the context
        var maxTokens = Math.Min(IntArg("-n", "--n-predict", "--predict") is > 0 and var n ? n : 16384, ctx);

        var vision = caps?.Vision ?? (m.Mmproj is not null || m.Hf?.Mmproj is not null);
        var reasoning = caps?.Reasoning ?? false;
        var levels = caps?.EffortLevels ?? [];

        var entry = new JsonObject
        {
            ["id"] = ModelRouter.PublicId(name, m),
            ["name"] = name,
            ["reasoning"] = reasoning,
            ["input"] = vision ? new JsonArray("text", "image") : new JsonArray("text"),
            ["contextWindow"] = ctx,
            ["maxTokens"] = maxTokens,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 },
        };
        if (reasoning && levels.Count > 0)
        {
            var map = new JsonObject();
            foreach (var level in PiThinkingLevels)
                map[level] = levels.Contains(level) ? level : null; // null hides a level the chat template rejects
            entry["thinkingLevelMap"] = map;
        }
        if (caps is not null)
        {
            // full set, so it is right whether pi merges or replaces the provider's compat
            var compat = BaseCompat();
            compat["supportsReasoningEffort"] = reasoning && levels.Count > 0;
            entry["compat"] = compat;
        }
        return (entry, caps is not null);
    }

    private static JsonObject BaseCompat() => new()
    {
        ["supportsDeveloperRole"] = false,
        ["supportsStore"] = false,
        ["maxTokensField"] = "max_tokens",
    };

    /// <summary>This PC's IPv4 addresses on up network interfaces, limited to the allowed networks when set.
    /// Interfaces with a default gateway (the real LAN) come before virtual ones (VMware, WSL, Hyper-V).</summary>
    public static IEnumerable<string> LanAddresses(IReadOnlyList<string>? allowed)
    {
        var nets = (allowed ?? []).Select(n => IPNetwork.TryParse(n, out var net) ? net : (IPNetwork?)null).OfType<IPNetwork>().ToList();
        IEnumerable<IPAddress> addrs;
        try
        {
            addrs = NetworkInterface.GetAllNetworkInterfaces()
                .Where(i => i.OperationalStatus == OperationalStatus.Up && i.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(i => (Props: i.GetIPProperties(), Iface: i))
                .OrderBy(x => x.Props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)) ? 0 : 1)
                .SelectMany(x => x.Props.UnicastAddresses.Select(a => a.Address))
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .ToList();
        }
        catch { yield break; }
        foreach (var a in addrs.Distinct())
            if (nets.Count == 0 || nets.Any(n => n.Contains(a))) yield return a.ToString();
    }
}

/// <param name="Unchecked">Models whose reasoning / vision support is guessed because Quipu hasn't seen them run.</param>
public sealed record PiExport(
    JsonObject Config, string Provider, string BaseUrl, string Host, IReadOnlyList<string> Hosts,
    IReadOnlyList<string> Unchecked, IReadOnlyList<string> Notes, string Path);
