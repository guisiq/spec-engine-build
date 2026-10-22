using System.Globalization;

namespace SpecEngine;

public sealed record GpuSample(int Index, string Name, long TotalBytes, long FreeBytes);
public sealed record GpuPolicy(long PreferredMinimumBytes = 2_000_000_000, long TargetBytes = 3_000_000_000,
    long MaximumBytes = 3_700_000_000, long ReserveBytes = 536_870_912)
{
    public long Allowance(GpuSample sample)
    {
        if (PreferredMinimumBytes < 0 || TargetBytes < PreferredMinimumBytes || MaximumBytes < TargetBytes || ReserveBytes < 0)
            throw new InvalidDataException("Perfil de VRAM inválido.");
        return Math.Max(0, Math.Min(MaximumBytes, sample.FreeBytes - ReserveBytes));
    }
    public bool CanLoad(GpuSample sample, long estimatedPeakBytes) => estimatedPeakBytes > 0 && estimatedPeakBytes <= Allowance(sample);
}
public static class NvidiaProbe
{
    public static async Task<GpuSample[]> ReadAsync(CancellationToken ct)
    {
        var result = await Processes.RunAsync(new("gpu-probe", "nvidia-smi", ["--query-gpu=index,name,memory.total,memory.free", "--format=csv,noheader,nounits"], 10), Environment.CurrentDirectory, ct);
        if (result.ExitCode != 0) throw new InvalidOperationException("Telemetria NVIDIA indisponível: " + result.Output);
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var p = line.Trim().Split(',', StringSplitOptions.TrimEntries);
            return new GpuSample(int.Parse(p[0], CultureInfo.InvariantCulture), p[1], long.Parse(p[2], CultureInfo.InvariantCulture) * 1048576,
                long.Parse(p[3], CultureInfo.InvariantCulture) * 1048576);
        }).ToArray();
    }
}
