using SpecEngine;
namespace SpecEngine.Tests;
public sealed class OptimizationVerifier : IVerifier
{
    private readonly Func<string, Manifest, int> exitCode;
    public OptimizationVerifier(Func<string, Manifest, bool> answer) => exitCode = (id, manifest) => answer(id, manifest) ? 0 : 1;
    public OptimizationVerifier(Func<string, Manifest, int> exitCode) => this.exitCode = exitCode;
    public Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct) => Task.FromResult(manifest.Verification.Select(command => new CommandResult(command.Id, exitCode(command.Id, manifest), false, command.Id, 1)).ToArray());
}
