namespace TaskOrchestration.Core.Abstractions;

public sealed record ProcessSpec(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory,
    IReadOnlyDictionary<string, string>? Environment = null);
public sealed record ProcessIdentity(int ProcessId, DateTimeOffset StartedAtUtc);
public enum ProcessCompletion { Exited, TimedOut, Cancelled }
public sealed record ProcessResult(ProcessIdentity Identity, ProcessCompletion Completion, int ExitCode,
    string StandardOutput, string StandardError, bool OutputTruncated, bool ErrorTruncated, bool ProcessTreeExitConfirmed);

public interface IManagedProcess : IAsyncDisposable
{
    ProcessIdentity Identity { get; }
    StreamReader Output { get; }
    StreamReader Error { get; }
    StreamWriter Input { get; }
    Task<int> Exit { get; }
    Task StopAsync(CancellationToken cancellationToken = default);
}

public interface IProcessHost
{
    IManagedProcess Start(ProcessSpec spec);
    Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default);
}
