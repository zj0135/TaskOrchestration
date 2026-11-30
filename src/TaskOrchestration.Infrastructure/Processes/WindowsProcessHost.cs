using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TaskOrchestration.Core.Abstractions;

namespace TaskOrchestration.Infrastructure.Processes;

/// <summary>Windows first-release host. Assigns a suspended process to a kill-on-close job before any code runs.</summary>
public sealed class WindowsProcessHost : IProcessHost
{
    private static readonly object SpawnGate = new();
    public IManagedProcess Start(ProcessSpec spec)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("M0 process containment is implemented for Windows only.");
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.Executable);
        if (!Path.IsPathFullyQualified(spec.WorkingDirectory) || !Directory.Exists(spec.WorkingDirectory))
            throw new ArgumentException("WorkingDirectory must be an existing absolute directory.", nameof(spec));
        if (spec.Arguments.Any(x => x is null || x.Contains('\0')) || spec.Executable.Contains('\0'))
            throw new ArgumentException("Process arguments cannot contain null characters.", nameof(spec));
        if (spec.Environment?.Any(x => x.Key.Length == 0 || x.Key.Contains('=') || x.Key.Contains('\0') || x.Value.Contains('\0')) == true)
            throw new ArgumentException("Invalid environment entry.", nameof(spec));
        // Keep inheritable pipe handles private to one spawn until child-side handles have closed.
        lock (SpawnGate) return NativeProcess.Start(spec);
    }

    public async Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        await using var process = Start(spec);
        process.Input.Close();
        var stdout = new BoundedText(1024 * 1024);
        var stderr = new BoundedText(1024 * 1024);
        var drains = Task.WhenAll(stdout.DrainAsync(process.Output), stderr.DrainAsync(process.Error));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var completion = ProcessCompletion.Exited;
        try { await process.Exit.WaitAsync(deadline.Token); }
        catch (OperationCanceledException) { completion = cancellationToken.IsCancellationRequested ? ProcessCompletion.Cancelled : ProcessCompletion.TimedOut; }
        // A root that exits can leave descendants holding the pipe handles; stop the whole job before draining.
        await process.StopAsync();
        await drains.WaitAsync(TimeSpan.FromSeconds(10));
        return new(process.Identity, completion, await process.Exit, stdout.ToString(), stderr.ToString(), stdout.Truncated, stderr.Truncated, true);
    }

    internal static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    public static bool CanResolveExecutable(string executable, string? cwd = null)
    {
        if (string.IsNullOrWhiteSpace(executable)) return false;
        try { _ = NativeProcess.ResolveExecutable(executable, cwd ?? Environment.CurrentDirectory, Environment.GetEnvironmentVariable("PATH") ?? ""); return true; }
        catch { return false; }
    }

    public static bool IsProcessAlive(ProcessIdentity? identity)
    {
        if (identity is null || identity.ProcessId <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(identity.ProcessId);
            if (p.HasExited) return false;
            return (p.StartTime.ToUniversalTime() - identity.StartedAtUtc).Duration() <= TimeSpan.FromSeconds(5);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5) { return false; }
        catch { return false; }
    }

    public static async Task<bool> TryTerminateProcessTreeAsync(ProcessIdentity? identity, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!IsProcessAlive(identity)) return true;
        try
        {
            using var p = Process.GetProcessById(identity!.ProcessId);
            if (p.HasExited || (p.StartTime.ToUniversalTime() - identity.StartedAtUtc).Duration() > TimeSpan.FromSeconds(5))
                return true;
            p.Kill(entireProcessTree: true);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            await p.WaitForExitAsync(deadline.Token);
            return true;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5) { return true; }
        catch { return !IsProcessAlive(identity); }
    }

    private sealed class NativeProcess : IManagedProcess
    {
        private readonly Process process;
        private readonly SafeFileHandle job;
        private readonly SemaphoreSlim stopGate = new(1);
        private bool stopped;
        public ProcessIdentity Identity { get; }
        public StreamReader Output { get; }
        public StreamReader Error { get; }
        public StreamWriter Input { get; }
        public Task<int> Exit { get; }

        private NativeProcess(Process process, ProcessIdentity identity, SafeFileHandle job, SafeFileHandle output, SafeFileHandle error, SafeFileHandle input)
        {
            this.process = process;
            this.job = job;
            Identity = identity;
            Output = new(new FileStream(output, FileAccess.Read), new UTF8Encoding(false));
            Error = new(new FileStream(error, FileAccess.Read), new UTF8Encoding(false));
            Input = new(new FileStream(input, FileAccess.Write), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            Exit = WaitForExitAsync();
        }

        private async Task<int> WaitForExitAsync() { await process.WaitForExitAsync(); return process.ExitCode; }

        public static NativeProcess Start(ProcessSpec spec)
        {
            var env = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(x => (string)x.Key, x => (string)x.Value!, StringComparer.OrdinalIgnoreCase);
            if (spec.Environment is not null) foreach (var (key, value) in spec.Environment) env[key] = value;
            var executable = ResolveExecutable(spec.Executable, spec.WorkingDirectory, env.GetValueOrDefault("PATH", ""));
            var job = Native.CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            SafeFileHandle? stdinRead = null, stdinWrite = null, stdoutRead = null, stdoutWrite = null, stderrRead = null, stderrWrite = null;
            var info = new Native.ProcessInformation();
            var environment = IntPtr.Zero;
            try
            {
                var limits = new Native.JobExtendedLimitInformation();
                limits.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!Native.SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Native.JobExtendedLimitInformation>()))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                Pipe(out stdinRead, out stdinWrite, false);
                Pipe(out stdoutRead, out stdoutWrite, true);
                Pipe(out stderrRead, out stderrWrite, true);
                var startup = new Native.StartupInfo
                {
                    Size = Marshal.SizeOf<Native.StartupInfo>(),
                    Flags = 0x100,
                    StandardInput = stdinRead.DangerousGetHandle(),
                    StandardOutput = stdoutWrite.DangerousGetHandle(),
                    StandardError = stderrWrite.DangerousGetHandle()
                };
                var command = new StringBuilder(string.Join(" ", new[] { executable }.Concat(spec.Arguments).Select(Quote)));
                environment = Marshal.StringToHGlobalUni(string.Join('\0', env.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => $"{x.Key}={x.Value}")) + "\0\0");
                if (!Native.CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, true,
                        0x08000000 | 0x00000004 | 0x00000400, environment, spec.WorkingDirectory, ref startup, out info))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot start executable '{spec.Executable}'.");
                if (!Native.AssignProcessToJobObject(job, info.Process))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot contain process in Windows job.");
                var process = Process.GetProcessById(info.ProcessId);
                _ = process.Handle; // Keep a real handle even when a short-lived child exits immediately after resume.
                var identity = new ProcessIdentity(process.Id, new DateTimeOffset(process.StartTime.ToUniversalTime()));
                if (Native.ResumeThread(info.Thread) == uint.MaxValue) { process.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                var managed = new NativeProcess(process, identity, job, stdoutRead, stderrRead, stdinWrite);
                stdoutRead = stderrRead = stdinWrite = null; // ownership transferred
                return managed;
            }
            catch
            {
                if (info.Process != IntPtr.Zero) Native.TerminateProcess(info.Process, 1);
                job.Dispose();
                throw;
            }
            finally
            {
                stdinRead?.Dispose(); stdinWrite?.Dispose(); stdoutRead?.Dispose(); stdoutWrite?.Dispose(); stderrRead?.Dispose(); stderrWrite?.Dispose();
                if (info.Process != IntPtr.Zero) Native.CloseHandle(info.Process);
                if (info.Thread != IntPtr.Zero) Native.CloseHandle(info.Thread);
                if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
            }
        }

        internal static string ResolveExecutable(string executable, string cwd, string path)
        {
            if (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Batch scripts require an explicitly configured shell. For npm tools prefer node plus the JavaScript entry point.");
            var names = Path.HasExtension(executable) ? new[] { executable } : new[] { executable + ".exe", executable };
            var directories = Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar)
                ? new[] { cwd } : path.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim('"'));
            foreach (var directory in directories)
                foreach (var name in names)
                {
                    var candidate = Path.GetFullPath(Path.Combine(directory, name), cwd);
                    if (File.Exists(candidate)) return candidate;
                }
            throw new FileNotFoundException($"Executable '{executable}' was not found.", executable);
        }

        private static void Pipe(out SafeFileHandle read, out SafeFileHandle write, bool parentReads)
        {
            var security = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), InheritHandle = true };
            if (!Native.CreatePipe(out read, out write, ref security, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!Native.SetHandleInformation(parentReads ? read : write, 1, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await stopGate.WaitAsync(cancellationToken);
            try
            {
                if (stopped) return;
                if (!Native.TerminateJobObject(job, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var deadline = Stopwatch.StartNew();
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Native.QueryInformationJobObject(job, 1, out var accounting, Marshal.SizeOf<Native.JobBasicAccountingInformation>(), IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (accounting.ActiveProcesses == 0) break;
                    if (deadline.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Process job exit could not be confirmed.");
                    await Task.Delay(20, cancellationToken);
                }
                await Exit.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                stopped = true;
            }
            finally { stopGate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopAsync(); }
            finally { Input.Dispose(); Output.Dispose(); Error.Dispose(); process.Dispose(); job.Dispose(); }
        }
    }
}
