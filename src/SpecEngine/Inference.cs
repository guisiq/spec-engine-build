using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SpecEngine;

public sealed record InferenceProbeResult(int ExitCode, bool TimedOut, bool BudgetExceeded, long BudgetBytes, long PeakCommittedBytes,
    string Scope, long ElapsedMs, string Output, string? Limitation);

/// <summary>
/// Long-lived local decision server (plan §16) started under the same committed-memory budget as <see cref="InferenceSupervisor"/>.
/// It is never an agent role: it only backs <c>decision.*</c> broker tools. Exceeding the budget or exiting terminates the server,
/// after which every decision degrades to abstention through <see cref="LocalHttpDecisionEngine"/>.
/// </summary>
public sealed class SupervisedDecisionServer : IAsyncDisposable
{
    private readonly Process process;
    private readonly InferenceSupervisor.JobObject? job;
    private readonly CancellationTokenSource stop = new();
    private readonly Task monitor;
    public long BudgetBytes { get; }
    public long PeakCommittedBytes { get; private set; }
    public bool BudgetExceeded { get; private set; }
    private bool disposed;
    public bool HasExited => disposed || process.HasExited;
    public string Scope => job is null ? "root-process-private" : "job-committed";

    private SupervisedDecisionServer(Process process, InferenceSupervisor.JobObject? job, long budget)
    {
        this.process = process; this.job = job; BudgetBytes = budget;
        monitor = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested && !process.HasExited)
                {
                    PeakCommittedBytes = Math.Max(PeakCommittedBytes, Sample());
                    if (PeakCommittedBytes >= BudgetBytes) { BudgetExceeded = true; Kill(); break; }
                    await Task.Delay(100, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    public static async Task<SupervisedDecisionServer> StartAsync(string fileName, string[] arguments, string workingDirectory, Uri endpoint,
        long budgetBytes, int startupSeconds, CancellationToken ct)
    {
        if (budgetBytes is < 16 * 1024 * 1024 or > InferenceSupervisor.DefaultBudgetBytes || startupSeconds is < 1 or > 600)
            throw new InvalidDataException("Orçamento ou tempo de inicialização inválido para o servidor de decisão.");
        if (!endpoint.IsLoopback || endpoint.Scheme != "http") throw new ArgumentException("Endpoint precisa ser HTTP loopback.");
        var start = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = workingDirectory };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        var process = new Process { StartInfo = start };
        var job = OperatingSystem.IsWindows() ? InferenceSupervisor.JobObject.Create(budgetBytes) : null;
        process.Start();
        try { job?.Assign(process); }
        catch { job?.Dispose(); process.Dispose(); throw; }
        process.OutputDataReceived += (_, _) => { }; process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
        var server = new SupervisedDecisionServer(process, job, budgetBytes);
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            if (process.HasExited || server.BudgetExceeded)
            { await server.DisposeAsync(); throw new InvalidOperationException("Servidor de decisão encerrou antes de ficar disponível."); }
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(endpoint.Host, endpoint.Port, ct);
                return server;
            }
            catch (System.Net.Sockets.SocketException) when (deadline.Elapsed.TotalSeconds < startupSeconds) { await Task.Delay(250, ct); }
            catch (System.Net.Sockets.SocketException ex)
            { await server.DisposeAsync(); throw new InvalidOperationException($"Servidor de decisão não ficou disponível em {startupSeconds} s.", ex); }
            catch (Exception) { await server.DisposeAsync(); throw; }
        }
    }

    private long Sample()
    {
        if (job is not null) return job.PeakCommitted();
        try { process.Refresh(); return process.HasExited ? 0 : process.PrivateMemorySize64; } catch (InvalidOperationException) { return 0; }
    }
    private void Kill()
    {
        job?.Terminate();
        try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        PeakCommittedBytes = Math.Max(PeakCommittedBytes, Sample());
        await stop.CancelAsync();
        Kill();
        await monitor;
        await process.WaitForExitAsync(CancellationToken.None);
        job?.Dispose(); process.Dispose(); stop.Dispose();
    }
}

/// <summary>
/// Runs a local inference process under a committed-memory budget (plan §9: &lt; 2,000,000,000 bytes for the inference process set).
/// On Windows the process is placed in a Job Object: the job memory limit is enforced, peak committed memory of the whole job
/// (including descendants) is measured, and closing the job kills the tree. Descendants spawned before assignment can escape;
/// that window is reported as a limitation. Elsewhere only the root process is sampled.
/// </summary>
public static class InferenceSupervisor
{
    public const long DefaultBudgetBytes = 2_000_000_000;

    public static async Task<InferenceProbeResult> RunAsync(string fileName, string[] arguments, long budgetBytes, int timeoutSeconds, string? stdin, CancellationToken ct)
    {
        if (budgetBytes < 16 * 1024 * 1024 || timeoutSeconds is < 1 or > 3600) throw new InvalidDataException("Orçamento ou timeout inválido.");
        var start = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var process = new Process { StartInfo = start };
        using var job = OperatingSystem.IsWindows() ? JobObject.Create(budgetBytes) : null;
        var output = new StringBuilder(); var sync = new object(); var watch = Stopwatch.StartNew();
        process.Start();
        job?.Assign(process);
        var drains = Task.WhenAll(Drain(process.StandardOutput), Drain(process.StandardError));
        if (stdin is not null) try { await process.StandardInput.WriteAsync(stdin.AsMemory(), ct); } catch (IOException) { }
        try { process.StandardInput.Close(); } catch (IOException) { }
        long peak = 0; bool exceeded = false, timedOut = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var exit = process.WaitForExitAsync(CancellationToken.None);
        try
        {
            while (!exit.IsCompleted)
            {
                peak = Math.Max(peak, Sample());
                if (peak >= budgetBytes) { exceeded = true; break; }
                await Task.WhenAny(exit, Task.Delay(50, timeout.Token));
                timeout.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { timedOut = true; }
        finally
        {
            peak = Math.Max(peak, Sample());
            exceeded |= peak >= budgetBytes;
            if (!process.HasExited) { job?.Terminate(); try { process.Kill(true); } catch (InvalidOperationException) { } }
            await process.WaitForExitAsync(CancellationToken.None);
            await drains;
        }
        ct.ThrowIfCancellationRequested();
        return new(timedOut || exceeded ? -1 : process.ExitCode, timedOut, exceeded, budgetBytes, peak,
            job is null ? "root-process-private" : "job-committed", watch.ElapsedMilliseconds, output.ToString(),
            job is null ? "Fora do Windows apenas o processo raiz é amostrado; descendentes não são medidos nem limitados."
                        : "Descendentes criados antes da atribuição ao Job Object escapam da medição; GPU/VRAM não é coberta por esta medição.");

        long Sample()
        {
            if (job is not null) return job.PeakCommitted();
            try { process.Refresh(); return process.HasExited ? 0 : process.PrivateMemorySize64; } catch (InvalidOperationException) { return 0; }
        }
        async Task Drain(StreamReader reader)
        {
            var buffer = new char[4096]; int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
                lock (sync) { var r = 64000 - output.Length; if (r > 0) output.Append(buffer, 0, Math.Min(r, n)); }
        }
    }

    internal sealed class JobObject : IDisposable
    {
        private const int ExtendedLimitInformation = 9;
        private const uint KillOnJobClose = 0x2000, JobMemory = 0x200;
        private IntPtr handle;
        private JobObject(IntPtr h) => handle = h;
        public static JobObject Create(long budget)
        {
            var h = CreateJobObjectW(IntPtr.Zero, null);
            if (h == IntPtr.Zero) throw new InvalidOperationException("CreateJobObject falhou: " + Marshal.GetLastWin32Error());
            var job = new JobObject(h);
            // Hard stop slightly above the budget so crossing the budget is observable in the peak before allocations start failing.
            var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = KillOnJobClose | JobMemory }, JobMemoryLimit = (UIntPtr)(ulong)(budget + 64L * 1024 * 1024) };
            if (!SetInformationJobObject(h, ExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimit>()))
            { job.Dispose(); throw new InvalidOperationException("SetInformationJobObject falhou: " + Marshal.GetLastWin32Error()); }
            return job;
        }
        public void Assign(Process p)
        {
            if (!AssignProcessToJobObject(handle, p.Handle))
            { try { p.Kill(true); } catch (InvalidOperationException) { } throw new InvalidOperationException("AssignProcessToJobObject falhou: " + Marshal.GetLastWin32Error()); }
        }
        public long PeakCommitted() => QueryInformationJobObject(handle, ExtendedLimitInformation, out var info, Marshal.SizeOf<ExtendedLimit>(), IntPtr.Zero)
            ? (long)(ulong)info.PeakJobMemoryUsed : 0;
        public void Terminate() => TerminateJobObject(handle, 1);
        public void Dispose() { if (handle != IntPtr.Zero) { CloseHandle(handle); handle = IntPtr.Zero; } }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimit
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimit
        {
            public BasicLimit Basic; public IoCounters Io; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimit info, int length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out ExtendedLimit info, int length, IntPtr returnLength);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    }
}
