using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Quipu.Api;
using Quipu.Config;
using Quipu.Mcp;
using Quipu.Services;
using Quipu.Tray;
using Microsoft.Extensions.FileProviders;
using Scalar.AspNetCore;

namespace Quipu;

public static class Program
{
    public static string AppVersion => typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "dev";

    [STAThread]
    public static int Main(string[] args)
    {
        var headless = args.Contains("--headless");
        if (headless || args.Contains("--help") || args.Contains("--version")) AttachConsole(-1);

        if (args.Contains("--version")) { Console.WriteLine($"Quipu {AppVersion}"); return 0; }
        if (args.Contains("--help"))
        {
            Console.WriteLine("""
                Quipu — llama.cpp manager for Windows

                  Quipu.exe                 run with a tray icon and open the dashboard
                  Quipu.exe --headless      run without UI (for services / scheduled tasks)
                  Quipu.exe --config PATH   use a specific quipu.yaml
                  Quipu.exe --no-browser    don't open the dashboard on start

                Config lookup: --config, %QUIPU_CONFIG%, quipu.yaml next to the exe, %USERPROFILE%\Quipu\quipu.yaml
                """);
            return 0;
        }

        var configPath = ConfigStore.Locate(args);
        using var mutex = new Mutex(false, @"Local\Quipu.SingleInstance");
        if (!TryAcquire(mutex, 0))
        {
            string listenUrl;
            try { listenUrl = new ConfigStore(configPath, NullLogger()).Current.Server.Listen; }
            catch { listenUrl = "http://127.0.0.1:5250"; }

            // already running and healthy: just bring up the dashboard
            if (InstanceResponds(listenUrl))
            {
                OpenBrowser(listenUrl);
                return 0;
            }

            // running but its web server is gone (e.g. a shutdown that hung halfway): it holds the single-instance
            // lock, so without this every launch would only open a dead dashboard URL and exit
            var stale = OtherQuipuProcesses();
            var pids = string.Join(", ", stale.Select(p => p.Id));
            var message = $"Quipu is already running (PID {pids}), but it does not respond at {LocalUrl(listenUrl)}.";
            if (headless)
            {
                Console.Error.WriteLine(message + " End that process and try again.");
                return 1;
            }
            // topmost owner, so the question can't open hidden behind other windows
            using var owner = new System.Windows.Forms.Form { TopMost = true, ShowInTaskbar = false };
            var answer = System.Windows.Forms.MessageBox.Show(owner,
                message + "\n\nEnd it and start Quipu again? Models it started are stopped too.",
                "Quipu", System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Warning);
            if (answer != System.Windows.Forms.DialogResult.Yes) return 1;
            foreach (var p in stale)
            {
                try { p.Kill(entireProcessTree: true); p.WaitForExit(10_000); } catch { }
            }
            if (!TryAcquire(mutex, 10_000))
            {
                Fatal($"Quipu could not take over from the unresponsive instance (PID {pids}). End it in Task Manager and try again.", headless);
                return 1;
            }
        }

        WebApplication app;
        try
        {
            app = BuildApp(args, configPath);
        }
        catch (Exception ex)
        {
            Fatal($"Quipu could not start:\n\n{ex.Message}\n\nConfig: {configPath}", headless);
            return 1;
        }

        var listen = app.Services.GetRequiredService<ConfigStore>().Current.Server;
        if (headless)
        {
            Console.WriteLine($"Quipu {AppVersion} listening on {listen.Listen}  (config: {configPath})");
            app.Run();
            return 0;
        }

        try
        {
            app.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Fatal($"Quipu could not listen on {listen.Listen}:\n\n{ex.Message}", headless);
            return 1;
        }
        if (listen.OpenBrowserOnStart && !args.Contains("--no-browser")) OpenBrowser(listen.Listen);

        // a loose exe never shows up in Start menu search on its own, so keep a shortcut there;
        // pass --config only if the default lookup (env var, next to the exe, %USERPROFILE%\Quipu) would miss this config.
        // A run with another config (e.g. a one-off --config test) creates the shortcut only if there is none yet,
        // so it can't repoint the user's existing shortcut at that config.
        var configArg = string.Equals(Path.GetFullPath(ConfigStore.Locate([])), Path.GetFullPath(configPath), StringComparison.OrdinalIgnoreCase)
            ? null : Path.GetFullPath(configPath);
        if (configArg is null || !File.Exists(StartMenu.ShortcutPath))
            StartMenu.Ensure(configArg, app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Quipu.StartMenu"));

        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.Run(new TrayContext(app.Services, () => StopHost(app), configArg));
        // a stop that can't finish must not leave a process behind that holds the single-instance lock
        if (!StopHost(app)) Environment.Exit(0);
        return 0;
    }

    /// <summary>
    /// Stops the web host off the UI thread (an await inside the shutdown must not try to resume on the
    /// blocked WinForms thread, which would deadlock) and gives up after 20 s. Returns false on timeout.
    /// </summary>
    private static bool StopHost(WebApplication app)
    {
        try { return Task.Run(() => app.StopAsync()).Wait(TimeSpan.FromSeconds(20)); }
        catch { return true; } // already stopped or disposed
    }

    private static bool TryAcquire(Mutex mutex, int timeoutMs)
    {
        try { return mutex.WaitOne(timeoutMs); }
        catch (AbandonedMutexException) { return true; } // the previous owner died without releasing it
    }

    /// <summary>True if something answers HTTP at Quipu's address (any status, e.g. 401 with an API key, counts).</summary>
    private static bool InstanceResponds(string listen)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var url = LocalUrl(listen).TrimEnd('/') + "/api/status";
        for (var attempt = 0; attempt < 3; attempt++) // the other instance may still be starting
        {
            try
            {
                using var _ = http.GetAsync(url).GetAwaiter().GetResult();
                return true;
            }
            catch
            {
                Thread.Sleep(1000);
            }
        }
        return false;
    }

    private static Process[] OtherQuipuProcesses()
    {
        var self = Environment.ProcessId;
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "Quipu");
        return Process.GetProcessesByName(name).Where(p => p.Id != self).ToArray();
    }

    private static WebApplication BuildApp(string[] args, string configPath)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });

        // config first: it decides where we listen and where logs go
        var store = new ConfigStore(configPath, NullLogger());
        var logs = new AppLogProvider(string.IsNullOrWhiteSpace(store.Current.Paths.Logs)
            ? Path.Combine(Path.GetDirectoryName(store.FilePath)!, "logs")
            : store.Current.Paths.Logs);
        store.UseLogger(logs.CreateLogger(typeof(ConfigStore).FullName!));

        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        if (args.Contains("--headless")) builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

        var listenUri = new Uri(store.Current.Server.Listen);
        builder.WebHost.UseUrls(store.Current.Server.Listen);
        builder.Configuration["AllowedHosts"] = listenUri.IsLoopback || listenUri.Host == "localhost"
            ? "localhost;127.0.0.1;[::1]"
            : "*";

        builder.Services.AddSingleton(logs);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<SecretStore>();
        builder.Services.AddSingleton<JobService>();
        builder.Services.AddSingleton<GpuService>();
        builder.Services.AddSingleton<BuildManager>();
        builder.Services.AddSingleton<HuggingFaceService>();
        builder.Services.AddSingleton<CapabilityStore>();
        builder.Services.AddSingleton<InstanceManager>();
        builder.Services.AddSingleton<ModelRouter>();
        builder.Services.AddSingleton<ModelService>();
        builder.Services.AddSingleton<ReconcileService>();
        builder.Services.AddSingleton<PiExportService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReconcileService>());

        var ua = new ProductInfoHeaderValue("Quipu", AppVersion);
        builder.Services.AddHttpClient(BuildManager.GitHubClient, c =>
        {
            c.DefaultRequestHeaders.UserAgent.Add(ua);
            c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            c.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            if (Environment.GetEnvironmentVariable("GITHUB_TOKEN") is { Length: > 0 } gh)
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", gh);
            c.Timeout = TimeSpan.FromSeconds(30);
        });
        builder.Services.AddHttpClient(BuildManager.DownloadClient, c =>
        {
            c.DefaultRequestHeaders.UserAgent.Add(ua);
            c.Timeout = Timeout.InfiniteTimeSpan;
        });
        builder.Services.AddHttpClient(HuggingFaceService.HttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.Add(ua);
            c.Timeout = TimeSpan.FromSeconds(30);
        });
        builder.Services.AddHttpClient("local", c => c.Timeout = TimeSpan.FromSeconds(3));
        // answers from a model can take many minutes (long reasoning); the client's disconnect cancels instead
        builder.Services.AddHttpClient(ModelRouter.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);

        // surface binding errors (e.g. malformed JSON) through ErrorMiddleware with a message instead of an empty 400
        builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            o.SerializerOptions.Converters.Add(new LenientStringConverter());
        });
        builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info.Title = "Quipu API";
            doc.Info.Version = AppVersion;
            doc.Info.Description = "Manage llama.cpp builds, GGUF models, model start parameters, running llama-server instances and Hugging Face tokens.";
            return Task.CompletedTask;
        }));
        builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "quipu", Version = AppVersion })
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<QuipuTools>();

        var app = builder.Build();

        app.UseMiddleware<SecurityMiddleware>();
        app.UseMiddleware<ErrorMiddleware>();

        var ui = new ManifestEmbeddedFileProvider(typeof(Program).Assembly, "wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = ui });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = ui });

        app.MapOpenApi("/openapi/{documentName}.json");
        app.MapScalarApiReference("/docs", o => o.WithTitle("Quipu API"));
        app.MapQuipuApi();
        app.MapOpenAiRouter();
        app.MapMcp("/mcp");

        return app;
    }

    public static void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(LocalUrl(url)) { UseShellExecute = true }); } catch { }
    }

    /// <summary>The listen address as a URL this PC can open (wildcard hosts become 127.0.0.1).</summary>
    private static string LocalUrl(string url) =>
        url.Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1").Replace("+", "127.0.0.1").Replace("*", "127.0.0.1");

    private static void Fatal(string message, bool headless)
    {
        if (headless) Console.Error.WriteLine(message);
        else System.Windows.Forms.MessageBox.Show(message, "Quipu", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
    }

    private static ILogger<ConfigStore> NullLogger() => Microsoft.Extensions.Logging.Abstractions.NullLogger<ConfigStore>.Instance;

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
