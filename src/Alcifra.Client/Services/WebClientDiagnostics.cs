using Alcifra.ApiClient;
using Alcifra.ApiClient.ClientDiagnostics;
using Alcifra.Presentation;
using Microsoft.JSInterop;

namespace Alcifra.Client.Services;

/// <summary>
/// The web workbench's client diagnostics (#2684, ADR 1146, ADR 1147's shared reporter): the browser's own log lines
/// (script errors, unhandled rejections, console errors — fed by <c>clientDiagnostics.js</c>) and the shared reporter,
/// run on a BROWSER's rhythm, because a tab has no background loop: one round at start, one on each return to the
/// tab, and one every fifteen minutes while it is visible. The buffer is in memory — a tab's history since it
/// loaded, which is what a page can honestly promise.
/// </summary>
public sealed class WebClientDiagnostics : IAsyncDisposable
{
    /// <summary>The authenticated named client every API call rides (Program.cs registers it with the token handler).</summary>
    public const string ApiClientName = "Alcifra.Api";

    private readonly IHttpClientFactory _factory;
    private readonly IJSRuntime _js;
    private readonly Microsoft.Extensions.Logging.ILoggerFactory _logs;
    private DotNetObjectReference<WebClientDiagnostics>? _reference;
    private CancellationTokenSource? _loop;
    private bool _visible;
    private string _operatingSystem = string.Empty;

    public WebClientDiagnostics(IHttpClientFactory factory, IJSRuntime js, Microsoft.Extensions.Logging.ILoggerFactory logs) =>
        (_factory, _js, _logs) = (factory, js, logs);

    /// <summary>The rolling buffer the browser feeds; null until <see cref="StartAsync"/>.</summary>
    public ClientDiagnosticsBuffer? Buffer { get; private set; }

    /// <summary>The session's reporter, or null before start.</summary>
    public ClientDiagnosticsReporter? Reporter { get; private set; }

    /// <summary>The notice redraws: the policy or the silence switch changed.</summary>
    public event Action? Changed;

    /// <summary>Starts once for the signed-in workbench; a later call is a no-op.</summary>
    public async Task StartAsync()
    {
        if (Reporter is not null)
        {
            return;
        }

        Buffer = new ClientDiagnosticsBuffer();
        _operatingSystem = await SafeAsync(async () => await _js.InvokeAsync<string>("alcifraDiagnostics.userAgent"), fallback: "unknown");
        var reporter = Reporter = new ClientDiagnosticsReporter(
            ApiCore.Over(_factory.CreateClient(ApiClientName)), Buffer, new WebPreferences(_js), "web",
            () => typeof(WebClientDiagnostics).Assembly.GetName().Version?.ToString() ?? "unknown",
            () => _operatingSystem,
            _logs.CreateLogger<ClientDiagnosticsReporter>());
        reporter.Changed += OnReporterChanged;

        _reference = DotNetObjectReference.Create(this);
        _visible = await SafeAsync(async () =>
        {
            await _js.InvokeVoidAsync("alcifraDiagnostics.attach", _reference);
            return await _js.InvokeAsync<bool>("alcifraDiagnostics.isVisible");
        }, fallback: true);

        var cancellation = _loop = new CancellationTokenSource();
        _ = RunAsync(reporter, cancellation.Token);
    }

    // The page hands its buffered browser lines over, before and after start.
    [JSInvokable]
    public Task OnBrowserEntry(int level, string category, string message, string? exception)
    {
        Buffer?.Add(new ClientDiagnosticEntry(DateTimeOffset.UtcNow, (ClientDiagnosticLevel)level, category, message, exception));
        return Task.CompletedTask;
    }

    // Coming back to the tab is this client's "now": read the policy and send what it asks for, at once.
    [JSInvokable]
    public async Task OnVisibilityChanged(bool visible)
    {
        _visible = visible;
        if (visible && Reporter is { } reporter)
        {
            await reporter.RefreshAndUploadAsync();
        }
    }

    private async Task RunAsync(ClientDiagnosticsReporter reporter, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        try
        {
            await reporter.RefreshAndUploadAsync(cancellationToken); // the first round, on load
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (_visible)
                {
                    await reporter.RefreshAndUploadAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the tab went away
        }
        catch (Exception e)
        {
            Buffer?.Add(new ClientDiagnosticEntry(DateTimeOffset.UtcNow, ClientDiagnosticLevel.Warning,
                nameof(WebClientDiagnostics), "Client diagnostics stopped after an unexpected error", $"{e.GetType().Name}: {e.Message}"));
        }
    }

    private void OnReporterChanged() => Changed?.Invoke();

    private static async Task<T> SafeAsync<T>(Func<Task<T>> action, T fallback)
    {
        try
        {
            return await action();
        }
        catch (Exception)
        {
            return fallback; // interop unavailable (prerender, a stripped runtime): the default stands
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Reporter is { } reporter)
        {
            reporter.Changed -= OnReporterChanged;
        }

        _loop?.Cancel();
        _loop?.Dispose();
        _reference?.Dispose();
        await ValueTask.CompletedTask;
    }
}

/// <summary>
/// The web's diagnostics preferences (#2684): one installation id and the silence switch in localStorage — synchronous
/// interop, which a WASM app has — so both survive a reload. Without synchronous interop (prerender, tests) the values
/// live in memory for the session.
/// </summary>
internal sealed class WebPreferences(IJSRuntime js) : IClientDiagnosticsPreferences
{
    private const string InstanceKey = "alcifra-diagnostics.instance";
    private const string OptedOutKey = "alcifra-diagnostics.opted-out";
    private Guid? _instance;
    private bool? _optedOut;

    public Guid InstanceId => _instance ??= ReadInstance();

    public bool OptedOut
    {
        get => _optedOut ??= ReadBool();
        set
        {
            _optedOut = value;
            Write(OptedOutKey, value ? "1" : "0");
        }
    }

    private Guid ReadInstance()
    {
        if ((js as IJSInProcessRuntime)?.Invoke<string?>("localStorage.getItem", InstanceKey) is { } stored
            && Guid.TryParse(stored, out var id))
        {
            return id;
        }

        var fresh = Guid.NewGuid();
        Write(InstanceKey, fresh.ToString());
        return fresh;
    }

    private bool ReadBool() =>
        (js as IJSInProcessRuntime)?.Invoke<string?>("localStorage.getItem", OptedOutKey) == "1";

    private void Write(string key, string value)
    {
        try
        {
            (js as IJSInProcessRuntime)?.InvokeVoid("localStorage.setItem", key, value);
        }
        catch (Exception)
        {
            // storage blocked (a private window): the memory copy stands for this session
        }
    }
}
