using System.Diagnostics;
using System.Text;
using System.Text.Json;
using static AiKeypad.WorkMonitorJson;

namespace AiKeypad;

internal static class ClaudeStatusline
{
    internal const string Argument = "--claude-statusline";
    internal const string QuotaFile = "claude-statusline-quota.json";
    internal const int MaxInputBytes = 256 * 1024;

    internal static int Run(string[] args)
    {
        var settings = ClaudeStatuslineSettings.Default;
        var invocation = args.Length == 2 && Guid.TryParseExact(args[1], "N", out var id) ? settings.Invocation(id) : null;
        if (args.Length != 1 && invocation is null) return 2;
        return RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.OpenStandardError(),
            Path.Combine(AppPaths.Root, QuotaFile), invocation?.Child(), capture: invocation?.Active ?? true)
            .GetAwaiter().GetResult();
    }

    internal static async Task<int> RunAsync(Stream stdin, Stream stdout, Stream stderr, string quotaPath,
        ProcessStartInfo? original = null, TimeSpan? timeout = null, bool capture = true)
    {
        var buffer = new byte[MaxInputBytes + 1];
        var size = 0;
        using var inputTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (size < buffer.Length)
            {
                var count = await stdin.ReadAsync(buffer.AsMemory(size), inputTimeout.Token).ConfigureAwait(false);
                if (count == 0) break;
                size += count;
            }
        }
        catch (Exception e) when (Failure(e) || e is OperationCanceledException) { return 1; }
        if (capture && size <= MaxInputBytes) Save(quotaPath, buffer.AsMemory(0, size));
        if (original is null) return 0;
        original.UseShellExecute = false;
        original.CreateNoWindow = true;
        original.RedirectStandardInput = original.RedirectStandardOutput = original.RedirectStandardError = true;
        using var child = new Process { StartInfo = original };
        try { if (!child.Start()) return 1; }
        catch (Exception e) when (Failure(e) || e is System.ComponentModel.Win32Exception) { return 1; }
        using var limit = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        var token = limit.Token;
        var feed = ForwardInput(child.StandardInput.BaseStream, buffer.AsMemory(0, size), stdin, size > MaxInputBytes, token);
        var output = child.StandardOutput.BaseStream.CopyToAsync(stdout, token);
        var errors = child.StandardError.BaseStream.CopyToAsync(stderr, token);
        try
        {
            await Task.WhenAll(feed, output, errors, child.WaitForExitAsync(token)).WaitAsync(token).ConfigureAwait(false);
            return child.ExitCode;
        }
        catch (Exception e) when (Failure(e) || e is OperationCanceledException)
        {
            limit.Cancel();
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (Exception kill) when (Failure(kill) || kill is System.ComponentModel.Win32Exception) { }
            return token.IsCancellationRequested && e is OperationCanceledException ? 124 : 1;
        }
    }

    private static async Task ForwardInput(Stream to, ReadOnlyMemory<byte> prefix, Stream rest, bool overflow, CancellationToken token)
    {
        await using (to.ConfigureAwait(false))
        {
            try
            {
                await to.WriteAsync(prefix, token).ConfigureAwait(false);
                if (overflow) await rest.CopyToAsync(to, token).ConfigureAwait(false);
            }
            catch (IOException) { } // The original status line may exit without reading stdin.
        }
    }

    private static void Save(string path, ReadOnlyMemory<byte> input)
    {
        try
        {
            if (input.Span.StartsWith("\uFEFF"u8)) input = input[3..];
            using var doc = JsonDocument.Parse(input);
            var root = doc.RootElement;
            var limits = P(root, "rate_limits");
            var duration = P(P(root, "cost"), "total_api_duration_ms");
            // A first status line can lack limits. A completed API response with neither subscription window supersedes an older sample.
            var ineligible = QuotaService.IsApiAccount(root) || P(limits, "spend_limit").ValueKind == JsonValueKind.Object ||
                (P(limits, "five_hour").ValueKind == JsonValueKind.Undefined && P(limits, "seven_day").ValueKind == JsonValueKind.Undefined &&
                 duration.ValueKind == JsonValueKind.Number && duration.TryGetDouble(out var elapsed) && elapsed > 0);
            var five = ineligible ? default : QuotaService.ReadWindow(P(limits, "five_hour"), "used_percentage");
            var week = ineligible ? default : QuotaService.ReadWindow(P(limits, "seven_day"), "used_percentage");
            if (!ineligible && five.Used is null && week.Used is null) return;
            static double? Seconds(DateTimeOffset? time) => time?.ToUnixTimeMilliseconds() / 1000.0;
            var data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                claude = new { five_hour = five.Used, seven_day = week.Used, updated_at = Seconds(DateTimeOffset.UtcNow),
                    resets = new { five_hour = Seconds(five.Reset), seven_day = Seconds(week.Reset) } }
            });
            ClaudeStatuslineSettings.AtomicWrite(path, data);
        }
        catch (Exception e) when (Failure(e)) { }
    }
}

internal sealed record ClaudeStatuslineInvocation(string InstalledCommand, string? OriginalCommand, string? Bash,
    bool Active = true, string? OriginalToken = null, string? Inserted = null, string? Executable = null)
{
    internal ProcessStartInfo? Child()
    {
        if (OriginalCommand is null) return null;
        if (Bash is { } bash)
        {
            var child = new ProcessStartInfo(bash);
            child.ArgumentList.Add("-c");
            child.ArgumentList.Add(OriginalCommand);
            return child;
        }
        var powerShell = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(OriginalCommand)) }) powerShell.ArgumentList.Add(argument);
        return powerShell;
    }
}
