using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Infrastructure.Processes;

namespace TaskOrchestration.Infrastructure.Repositories;

public sealed record RepositoryOptions
{
    public string GitExecutable { get; init; } = "git";
    public string SvnExecutable { get; init; } = "svn";
    public int CommandTimeoutSeconds { get; init; } = 300;
}

public sealed class RepositoryException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

// One command runner per claimed work; the callback records every child process in the Runner manifest.
public sealed class RepositoryCommand(IProcessHost host, Func<ProcessIdentity, Task>? started = null)
{
    public bool ProcessExitConfirmed { get; private set; } = true;

    public async Task<ProcessResult> RunAsync(ProcessSpec spec, int timeoutSeconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var process = host.Start(spec);
        ProcessExitConfirmed = false;
        try
        {
            process.Input.Close();
            var stdout = new BoundedText(4 * 1024 * 1024);
            var stderr = new BoundedText(1024 * 1024);
            var drains = Task.WhenAll(stdout.DrainAsync(process.Output), stderr.DrainAsync(process.Error));
            if (started is not null) await started(process.Identity);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var completion = ProcessCompletion.Exited;
            try { await process.Exit.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) { completion = ct.IsCancellationRequested ? ProcessCompletion.Cancelled : ProcessCompletion.TimedOut; }
            await process.StopAsync();
            ProcessExitConfirmed = true;
            await drains.WaitAsync(TimeSpan.FromSeconds(10));
            return new(process.Identity, completion, await process.Exit, stdout.ToString(), stderr.ToString(), stdout.Truncated, stderr.Truncated, true);
        }
        finally
        {
            await process.StopAsync();
            ProcessExitConfirmed = true;
        }
    }

    public async Task<string> CheckedAsync(string executable, string[] arguments, string cwd, int timeout, CancellationToken ct)
    {
        var result = await RunAsync(new(executable, arguments, cwd, new Dictionary<string, string>
        { ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "Never" }), timeout, ct);
        if (result.Completion == ProcessCompletion.Cancelled) throw new OperationCanceledException(ct);
        if (result.Completion == ProcessCompletion.TimedOut) throw new RepositoryException("repository_timeout", $"{Path.GetFileName(executable)} command timed out.");
        if (result.ExitCode != 0) throw new RepositoryException("repository_command_failed", $"{Path.GetFileName(executable)} exited {result.ExitCode}: {result.StandardError}");
        if (result.OutputTruncated || result.ErrorTruncated) throw new RepositoryException("repository_output_limit", "Repository command output exceeds the supported limit.");
        return result.StandardOutput;
    }
}
