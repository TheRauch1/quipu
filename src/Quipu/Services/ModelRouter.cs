using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Quipu.Config;

namespace Quipu.Services;

/// <summary>
/// One OpenAI-compatible endpoint (/v1 on Quipu's own address) for every model: a request goes to the llama-server of
/// the model named in its "model" field. A model that isn't running is started first (stopping others as
/// server.maxActiveModels requires), so a client such as pi needs one provider with all models instead of one URL per model.
/// </summary>
public sealed class ModelRouter(ConfigStore config, InstanceManager instances, IHttpClientFactory httpFactory, ILogger<ModelRouter> log)
{
    public const string HttpClientName = "router";
    private const long MaxBodyBytes = 512L * 1024 * 1024; // requests with images / long contexts get large
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(30);

    private static readonly HashSet<string> SkipRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Authorization", "X-Api-Key", "Cookie", "Origin", "Referer",
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "TE", "Trailer", "Upgrade",
    };
    private static readonly HashSet<string> SkipResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Trailer", "Upgrade",
    };

    private readonly ConcurrentDictionary<string, int> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _switchLock = new(1, 1);

    /// <summary>The name clients use for a model: its alias, else the profile name.</summary>
    public static string PublicId(string name, ModelProfile m) => string.IsNullOrWhiteSpace(m.Alias) ? name : m.Alias;

    /// <summary>Profile name for a requested model id (alias or profile name). Without one, the only running model.</summary>
    public string? Resolve(string? model)
    {
        var cfg = config.Current;
        if (string.IsNullOrWhiteSpace(model))
        {
            var running = instances.All.Where(i => i.State is InstanceState.Starting or InstanceState.Ready)
                .Select(i => i.Name).Where(n => cfg.Models.Keys.Any(k => k.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
            return running.Count == 1 ? running[0] : null;
        }
        foreach (var (name, m) in cfg.Models)
            if (PublicId(name, m).Equals(model, StringComparison.OrdinalIgnoreCase)) return name;
        return cfg.Models.Keys.FirstOrDefault(k => k.Equals(model, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Profiles whose files are on disk, i.e. the models a request can use.</summary>
    public IEnumerable<(string Name, ModelProfile Profile)> Available()
    {
        var cfg = config.Current;
        foreach (var (name, m) in cfg.Models.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            if (ModelPaths.ResolveModel(cfg, m) is { } path && ModelPaths.AllParts(path).All(File.Exists))
                yield return (name, m);
    }

    public object ListModels() => new { @object = "list", data = Available().Select(x => ModelObject(x.Name, x.Profile)).ToList() };

    public object? GetModel(string id) =>
        Resolve(id) is { } name && Available().FirstOrDefault(a => a.Name == name) is { Profile: not null } found
            ? ModelObject(found.Name, found.Profile) : null;

    private object ModelObject(string name, ModelProfile m)
    {
        var inst = instances.Get(name);
        long created = 0;
        try { created = new DateTimeOffset(File.GetLastWriteTimeUtc(ModelPaths.ResolveModel(config.Current, m)!)).ToUnixTimeSeconds(); } catch { }
        return new
        {
            id = PublicId(name, m),
            @object = "model",
            created,
            owned_by = "quipu",
            // not part of the OpenAI schema; clients ignore it
            status = inst is { State: InstanceState.Ready } ? (inst.Asleep ? "sleeping" : "loaded")
                : inst is { State: InstanceState.Starting } ? "loading" : "stopped",
        };
    }

    /// <summary>Forwards one request to the model it names, starting that model first if needed. Streams the answer back.</summary>
    public async Task ProxyAsync(HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxBodyBytes;
        ArraySegment<byte> body;
        try
        {
            var ms = new MemoryStream((int)Math.Min(ctx.Request.ContentLength ?? 0, MaxBodyBytes));
            await ctx.Request.Body.CopyToAsync(ms, ct);
            ms.TryGetBuffer(out body); // no second copy of a large body
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        var requested = RequestModel.Read(body);
        var name = Resolve(requested);
        if (name is null)
        {
            var ids = string.Join(", ", Available().Select(x => PublicId(x.Name, x.Profile)));
            await ErrorAsync(ctx, requested is null ? 400 : 404, requested is null
                ? $"The request names no model. Set \"model\" to one of: {ids}"
                : $"Model '{requested}' is not configured in Quipu. Available: {ids}", "model_not_found");
            return;
        }

        var counted = false;
        try
        {
            ModelInstance inst;
            try
            {
                await StartCountedAsync(name, ct);
                counted = true;
                inst = await WaitReadyAsync(name, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning("Router: {Name} is not available: {Message}", name, ex.Message);
                await ErrorAsync(ctx, 503, $"Model '{requested ?? name}' could not be started: {ex.Message}", "model_unavailable");
                return;
            }
            await ForwardAsync(ctx, inst, body, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // client gave up (while the model was loading or answering)
        }
        finally
        {
            if (counted) Release(name);
        }
    }

    /// <summary>Makes sure the model's server is started and counts the request as in flight. Both happen under the
    /// switch lock, so a switch to another model waits for this request (loading included) instead of stopping its model.</summary>
    private async Task StartCountedAsync(string name, CancellationToken ct)
    {
        await _switchLock.WaitAsync(ct);
        try
        {
            if (instances.IsRunning(name))
            {
                _inFlight.AddOrUpdate(name, 1, (_, n) => n + 1);
                return;
            }
            var max = config.Current.Server.MaxActiveModels;
            var others = instances.All
                .Where(i => i.State is InstanceState.Starting or InstanceState.Ready && !i.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(i => i.Name).ToList();
            if (max > 0 && others.Count >= max && others.Any(o => InFlight(o) > 0))
            {
                // starting this model stops another; let answers in progress finish first
                log.LogInformation("Router: waiting for requests to {Others} to finish before starting {Name}", string.Join(", ", others), name);
                var deadline = DateTime.UtcNow + DrainTimeout;
                while (others.Any(o => InFlight(o) > 0) && DateTime.UtcNow < deadline) await Task.Delay(250, ct);
            }
            log.LogInformation("Router: starting {Name} for an API request", name);
            await instances.StartAsync(name, ct);
            _inFlight.AddOrUpdate(name, 1, (_, n) => n + 1);
        }
        finally
        {
            _switchLock.Release();
        }
    }

    private async Task<ModelInstance> WaitReadyAsync(string name, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + LoadTimeout;
        while (true)
        {
            var inst = instances.Get(name);
            switch (inst?.State)
            {
                case InstanceState.Ready:
                    return inst;
                case InstanceState.Starting:
                    break;
                case InstanceState.Failed:
                    throw new InvalidOperationException((inst.Error ?? "llama-server failed to start.") + " See the model's log in Quipu.");
                default:
                    throw new InvalidOperationException("The model was stopped while loading.");
            }
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"The model did not finish loading within {LoadTimeout.TotalMinutes:F0} minutes.");
            await Task.Delay(250, ct);
        }
    }

    private int InFlight(string name) => _inFlight.TryGetValue(name, out var n) ? n : 0;

    private void Release(string name) => _inFlight.AddOrUpdate(name, 0, (_, n) => Math.Max(0, n - 1));

    private async Task ForwardAsync(HttpContext ctx, ModelInstance inst, ArraySegment<byte> body, CancellationToken ct)
    {
        var target = $"{inst.Url}{ctx.Request.Path}{ctx.Request.QueryString}";
        using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
        if (body.Count > 0)
        {
            req.Content = new ByteArrayContent(body.Array!, body.Offset, body.Count);
            foreach (var (k, v) in ctx.Request.Headers)
                if (k.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) && !k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    req.Content.Headers.TryAddWithoutValidation(k, v.ToArray());
        }
        foreach (var (k, v) in ctx.Request.Headers)
            if (!SkipRequestHeaders.Contains(k) && !k.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                req.Headers.TryAddWithoutValidation(k, v.ToArray());
        // the client authenticated against Quipu; the model's server only wants its own key, if it has one
        if (ModelApiKey(inst.Name) is { } key) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        HttpResponseMessage resp;
        try
        {
            resp = await httpFactory.CreateClient(HttpClientName).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            await ErrorAsync(ctx, 502, $"Could not reach the llama-server of '{inst.Name}': {ex.Message}", "upstream_unreachable");
            return;
        }

        using (resp)
        {
            ctx.Response.StatusCode = (int)resp.StatusCode;
            foreach (var h in resp.Headers.Concat(resp.Content.Headers))
                if (!SkipResponseHeaders.Contains(h.Key)) ctx.Response.Headers[h.Key] = h.Value.ToArray();
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            await using var upstream = await resp.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[16 * 1024];
            try
            {
                int n;
                while ((n = await upstream.ReadAsync(buffer, ct)) > 0)
                {
                    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), ct);
                    await ctx.Response.Body.FlushAsync(ct); // stream tokens (SSE) as they come
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                // the model's server went away mid-answer (stopped or crashed); headers are sent, so cut the connection
                log.LogWarning("Router: answer from {Name} was cut off: {Message}", inst.Name, ex.Message);
                ctx.Abort();
            }
            // on a client disconnect the cancellation propagates; disposing the upstream response makes llama-server stop generating
        }
    }

    /// <summary>--api-key from the model's own arguments, if its server requires one.</summary>
    private string? ModelApiKey(string name)
    {
        var cfg = config.Current;
        var m = cfg.Models.FirstOrDefault(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        if (m is null) return null;
        var args = CommandBuilder.Effective(cfg, m).Args ?? [];
        string? key = null;
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == "--api-key") key = args[i + 1];
        return key;
    }

    private static Task ErrorAsync(HttpContext ctx, int status, string message, string code)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error = new { message, type = status >= 500 ? "server_error" : "invalid_request_error", code } });
    }
}
