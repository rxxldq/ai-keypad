using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiKeypad;

internal enum UpdateStage { None, Checking, Latest, Available, Failed }
// Newer is the version found on the release page; it is kept while a later check runs or fails.
internal sealed record UpdateState(UpdateStage Stage, Version? Newer = null);

// Asks GitHub for the number of the latest release: when the user clicks, or once a day after the user has turned that on.
// It never downloads or installs anything. Created and called on the UI thread.
internal sealed class UpdateCheck(Version current, Func<CancellationToken, Task<Version?>> latest, TimeSpan? interval = null) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromHours(24);
    private CancellationTokenSource? _automatic, _request;
    private Task? _running;
    private bool _asked;
    internal UpdateState State { get; private set; } = new(UpdateStage.None);
    internal event Action? Changed;

    // Repeated clicks, and a click during a daily check, share one request.
    internal Task CheckAsync(bool asked = true)
    {
        _asked |= asked;
        if (_running is { IsCompleted: false } running) { if (asked) Set(State with { Stage = UpdateStage.Checking }); return running; }
        _request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        return _running = RunAsync(_request.Token);
    }
    private async Task RunAsync(CancellationToken token)
    {
        if (_asked) Set(State with { Stage = UpdateStage.Checking });
        Version? found = null;
        try { found = await latest(token); }
        catch (Exception e) { System.Diagnostics.Trace.TraceWarning("AiKeypad update check failed: " + e.GetType().Name); }
        if (token.IsCancellationRequested) return;
        var asked = _asked; _asked = false;
        if (found is not null) Set(found > current ? new(UpdateStage.Available, found) : new(UpdateStage.Latest));
        else if (State.Newer is not null) Set(State with { Stage = UpdateStage.Available });
        else if (asked) Set(new(UpdateStage.Failed)); // A failed daily check stays silent.
    }
    internal void SetAutomatic(bool on, TimeSpan delay = default)
    {
        if (on == _automatic is not null || _lifetime.IsCancellationRequested) return;
        if (!on)
        {
            _automatic!.Cancel(); _automatic = null;
            // A daily request under way is dropped too, unless the user is waiting for its answer.
            if (!_asked && _running is { IsCompleted: false }) { _running = null; _request!.Cancel(); }
            return;
        }
        var cancel = _automatic = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Safe.Fire(async () =>
        {
            await Task.Delay(delay, cancel.Token);
            while (true) { await CheckAsync(false); await Task.Delay(_interval, cancel.Token); }
        });
    }
    private void Set(UpdateState state) { if (State == state) return; State = state; Changed?.Invoke(); }
    public void Dispose() { _automatic = null; _lifetime.Cancel(); }

    // ---- the request ----
    internal const string Address = "https://api.github.com/repos/rxxldq/ai-keypad/releases/latest";
    internal static Version Current { get; } = Three(typeof(UpdateCheck).Assembly.GetName().Version ?? new(1, 0, 0));
    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
    internal static HttpRequestMessage Request()
    {
        // GitHub refuses requests without a program name; nothing about the user or the computer is added.
        var request = new HttpRequestMessage(HttpMethod.Get, Address);
        request.Headers.Add("User-Agent", "AiKeypad"); request.Headers.Add("Accept", "application/vnd.github+json");
        return request;
    }
    internal static async Task<Version?> AskGitHubAsync(CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
        using var request = Request();
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)) : null;
    }
    // Only a plain "v1.2.3" counts; a draft or a preview is never offered.
    internal static Version? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json); var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !IsFalse(root, "draft") || !IsFalse(root, "prerelease")) return null;
        var tag = WorkMonitorJson.S(root, "tag_name");
        return Regex.IsMatch(tag, @"\Av[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z") ? Version.Parse(tag.AsSpan(1)) : null;
    }
    private static bool IsFalse(JsonElement root, string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.False;
}
