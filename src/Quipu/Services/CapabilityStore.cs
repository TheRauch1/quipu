using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quipu.Config;

namespace Quipu.Services;

/// <summary>What a model's llama-server reported about itself in /props.</summary>
public sealed record ModelCapabilities(
    bool Vision, bool Reasoning, IReadOnlyList<string> EffortLevels, int? ContextSize, string Key, DateTimeOffset ProbedAt);

/// <summary>
/// Remembers each model's capabilities (vision, reasoning, effort levels) from the last time it ran, so a client
/// config (pi's models.json) can list every model correctly without starting them all. Kept in
/// %LOCALAPPDATA%\Quipu\capabilities.json; an entry only counts while the model and mmproj files are unchanged.
/// </summary>
public sealed class CapabilityStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<string, ModelCapabilities> _caps = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _saveGate = new();
    private readonly string _path;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<CapabilityStore> _log;

    public CapabilityStore(IHttpClientFactory httpFactory, ILogger<CapabilityStore> log)
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Quipu", "capabilities.json"), httpFactory, log) { }

    public CapabilityStore(string path, IHttpClientFactory httpFactory, ILogger<CapabilityStore> log)
    {
        _path = path;
        _httpFactory = httpFactory;
        _log = log;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, ModelCapabilities>>(File.ReadAllText(path), Json) is { } saved)
                foreach (var (k, v) in saved) _caps[k] = v;
        }
        catch (Exception ex) { log.LogWarning("Ignoring unreadable {Path}: {Message}", path, ex.Message); }
    }

    /// <summary>Identifies the files whose capabilities were seen: a different model or mmproj file needs a new probe.</summary>
    public static string KeyFor(QuipuConfig cfg, ModelProfile m) =>
        $"{ModelPaths.ResolveModel(cfg, m)}|{ModelPaths.ResolveMmproj(cfg, m)}";

    public ModelCapabilities? Get(string name, string key) =>
        _caps.TryGetValue(name, out var c) && string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase) ? c : null;

    /// <summary>Reads /props from a running server and remembers the result. null if the server can't be read.</summary>
    public async Task<ModelCapabilities?> ProbeAsync(string url, string name, string key, CancellationToken ct = default)
    {
        try
        {
            var http = _httpFactory.CreateClient("local");
            var props = JsonNode.Parse(await http.GetStringAsync($"{url}/props", ct));
            if (props is null) return null;
            var caps = Parse(props, key);
            _caps[name] = caps;
            Save();
            return caps;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogInformation("Could not read capabilities of {Name} from {Url}/props: {Message}", name, url, ex.Message);
            return null;
        }
    }

    public static ModelCapabilities Parse(JsonNode props, string key)
    {
        var caps = props["chat_template_caps"];
        var reasoning = Bool(caps?["supports_reasoning_effort"]) || Bool(caps?["supports_preserve_reasoning"]);
        var levels = caps?["reasoning_effort_levels"] is JsonArray a
            ? a.Select(x => x?.GetValueKind() == JsonValueKind.String ? x.GetValue<string>() : null).OfType<string>().ToArray()
            : [];
        var ctx = props["default_generation_settings"]?["n_ctx"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : (int?)null;
        return new ModelCapabilities(Bool(props["modalities"]?["vision"]), reasoning, levels, ctx, key, DateTimeOffset.Now);
    }

    private static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private void Save()
    {
        lock (_saveGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new SortedDictionary<string, ModelCapabilities>(_caps, StringComparer.OrdinalIgnoreCase), Json));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex) { _log.LogWarning("Could not save {Path}: {Message}", _path, ex.Message); }
        }
    }
}
