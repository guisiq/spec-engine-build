using System.Diagnostics;
using System.Text;

namespace SpecEngine;

public static class Processes
{
    public static async Task<CommandResult> RunAsync(CommandSpec command, string directory, CancellationToken ct, IReadOnlyDictionary<string, string>? environment = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
        var start = new ProcessStartInfo(command.FileName) { WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
        foreach (var (key, value) in environment ?? new Dictionary<string, string>()) start.Environment[key] = value;
        using var process = new Process { StartInfo = start };
        var watch = Stopwatch.StartNew(); var output = new StringBuilder(); var sync = new object();
        process.Start();
        var stdout = Drain(process.StandardOutput); var stderr = Drain(process.StandardError);
        var timedOut = false;
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        { timedOut = !ct.IsCancellationRequested; if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(CancellationToken.None); }
        await Task.WhenAll(stdout, stderr); ct.ThrowIfCancellationRequested();
        return new(command.Id, timedOut ? -1 : process.ExitCode, timedOut, output.ToString(), watch.ElapsedMilliseconds);
        async Task Drain(StreamReader reader)
        {
            var buffer = new char[4096]; int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
                lock (sync) { var remaining = 128000 - output.Length; if (remaining > 0) output.Append(buffer, 0, Math.Min(remaining, count)); }
        }
    }
}
public sealed class ProcessVerifier : IVerifier
{
    public async Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct)
    {
        var results = new List<CommandResult>();
        foreach (var command in manifest.Verification) results.Add(await Processes.RunAsync(command, manifest.Workspace, ct));
        return results.ToArray();
    }
}
