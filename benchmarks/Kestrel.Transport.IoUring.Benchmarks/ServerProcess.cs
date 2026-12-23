using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>
/// A server process of these benchmarks, on this machine or, through ssh, on another one that has the same build in the same directory.
/// </summary>
internal sealed class ServerProcess : IDisposable
{
    /// <summary>What the process has used so far, and the whole machine: the kernel handles arriving packets on nobody's account.</summary>
    internal readonly record struct Usage(double CpuSeconds, double RssMb, double MachineCpuSeconds);

    private const double TicksPerSecond = 100; // USER_HZ
    private readonly Process _process;
    private readonly string? _host;
    private int _id;

    private ServerProcess(Process process, string? host)
    {
        _process = process;
        _host = host;
        _id = host == null ? process.Id : 0;
    }

    internal StreamReader Output => _process.StandardOutput;

    internal int ExitCode => _process.ExitCode;

    /// <param name="directory">With another build of the benchmarks; null: this one.</param>
    internal static ServerProcess Start(string? host, string? cpus, string? directory, string[] arguments)
    {
        string assembly = Path.GetFileName(typeof(ServerProcess).Assembly.Location);
        string[] command = directory == null && host == null
            ? [Environment.ProcessPath!, .. Compare.EntryPoint(), .. arguments]
            : ["dotnet", Path.Combine(directory ?? AppContext.BaseDirectory, assembly), .. arguments];
        if (cpus != null)
            command = ["taskset", "-c", cpus, .. command];
        if (host != null)
        {
            // Not a login shell, so it is told where .NET is. The arguments contain nothing that a shell would change.
            string root = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "/usr/lib/dotnet";
            command = ["ssh", host, $"ulimit -n 65536; DOTNET_ROOT={root} PATH={root}:$PATH exec {string.Join(' ', command)}"];
        }
        return new(Run(command), host);
    }

    /// <summary>Waits until the server listens. Returns the line that describes it.</summary>
    internal async Task<string> ReadyAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (await Output.ReadLineAsync(timeout.Token) is { } line)
        {
            if (!line.StartsWith(BenchServer.ReadyPrefix, StringComparison.Ordinal))
                continue;
            string info = line[BenchServer.ReadyPrefix.Length..];
            if (_host != null)
                _id = JsonSerializer.Deserialize<ServerInfo>(info)!.ProcessId;
            return info;
        }
        throw new InvalidOperationException("the server exited before it was ready");
    }

    internal async Task<Usage> UsageAsync()
    {
        string[] files = [$"/proc/{_id}/stat", $"/proc/{_id}/statm", "/proc/stat"];
        string text = _host == null
            ? string.Concat(files.Select(File.ReadAllText))
            : await ReadAsync(["ssh", _host, "cat " + string.Join(' ', files)]);
        string[] lines = text.Split('\n');
        // After the name, which may contain anything: state is field 3, user and system time are 14 and 15.
        string[] stat = lines[0][(lines[0].LastIndexOf(')') + 2)..].Split(' ');
        // cpu user nice system idle iowait irq softirq steal
        double[] machine = [.. lines[2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(Number)];
        return new(
            (Number(stat[11]) + Number(stat[12])) / TicksPerSecond,
            Number(lines[1].Split(' ')[1]) * Environment.SystemPageSize / 1048576,
            (machine[0] + machine[1] + machine[2] + machine[5] + machine[6]) / TicksPerSecond);

        static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);
    }

    internal async Task SignalAsync(string signal)
    {
        if (_id == 0)
            _process.Kill(); // never became ready; its connection is all there is to end
        else
            await ReadAsync(_host == null ? ["kill", $"-{signal}", $"{_id}"] : ["ssh", _host, $"kill -{signal} {_id}"]);
    }

    internal Task WaitForExitAsync() => _process.WaitForExitAsync();

    public void Dispose() => _process.Dispose();

    private static Process Run(string[] command) =>
        Process.Start(new ProcessStartInfo(command[0], command[1..]) { RedirectStandardOutput = true })!;

    private static async Task<string> ReadAsync(string[] command)
    {
        using Process process = Run(command);
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? output
            : throw new InvalidOperationException($"'{string.Join(' ', command)}' ended with exit code {process.ExitCode}");
    }
}
