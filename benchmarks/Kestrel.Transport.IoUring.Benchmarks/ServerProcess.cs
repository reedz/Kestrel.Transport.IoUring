using System.Diagnostics;
using System.Globalization;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>
/// A server process of these benchmarks, on this machine or, through ssh, on another one that has the same build in the same directory.
/// </summary>
internal sealed class ServerProcess : IDisposable
{
    /// <summary>
    /// What the process has used so far, and the whole machine: the kernel handles arriving packets on nobody's account. All by the clock
    /// and in the units of the server's machine.
    /// </summary>
    internal readonly record struct Usage(
        double Clock, double CpuSeconds, double MachineCpuSeconds, double StolenSeconds, double RssMb, int Connections, double TcpMb);

    private const double TicksPerSecond = 100; // USER_HZ
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly string? _host;
    private int _id;

    private ServerProcess(Process process, string? host)
    {
        _process = process;
        _host = host;
        _id = process.Id;
    }

    internal StreamReader Output => _process.StandardOutput;

    internal int ExitCode => _process.ExitCode;

    /// <param name="directory">With another build of the benchmarks; null: this one.</param>
    /// <param name="lifetime">A server on another machine ends after this long, even if it can no longer be reached.</param>
    internal static async Task<ServerProcess> StartAsync(string? host, string? cpus, string? directory, TimeSpan lifetime, string[] arguments)
    {
        string assembly = Path.GetFileName(typeof(ServerProcess).Assembly.Location);
        string[] command = directory == null && host == null
            ? [Environment.ProcessPath!, .. Compare.EntryPoint(), .. arguments]
            : ["dotnet", Path.Combine(directory ?? AppContext.BaseDirectory, assembly), .. arguments];
        if (!string.IsNullOrEmpty(cpus))
            command = ["taskset", "-c", cpus, .. command];
        if (host == null)
            return new(Run(command), host);

        // Not a login shell, so it is told where .NET is. The arguments contain nothing that a shell would change. The number of the
        // process comes first, because a server that never becomes ready has to be ended as well.
        string root = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? throw new InvalidOperationException("DOTNET_ROOT is not set.");
        string script = $"ulimit -n 65536 || exit 9; echo $$; " +
            $"(sleep {lifetime.TotalSeconds:F0}; grep -q {assembly} /proc/$$/cmdline && kill -KILL $$) < /dev/null > /dev/null 2>&1 & " +
            $"export DOTNET_ROOT={root} PATH={root}:$PATH; exec {string.Join(' ', command)}";
        var server = new ServerProcess(Run([.. Ssh(host), script]), host);
        string? id = await server.Output.ReadLineAsync().WaitAsync(s_patience);
        server._id = int.Parse(id ?? throw new InvalidOperationException($"no server can be started on {host}"), CultureInfo.InvariantCulture);
        return server;
    }

    /// <summary>Waits until the server listens. Returns the line that describes it.</summary>
    internal async Task<string> ReadyAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (await Output.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.StartsWith(BenchServer.ReadyPrefix, StringComparison.Ordinal))
                return line[BenchServer.ReadyPrefix.Length..];
        }
        throw new InvalidOperationException("the server exited before it was ready");
    }

    internal async Task<Usage> UsageAsync()
    {
        string[] files = ["/proc/uptime", $"/proc/{_id}/stat", "/proc/stat", $"/proc/{_id}/status", "/proc/net/sockstat"];
        string text = _host == null
            ? string.Concat(files.Select(File.ReadAllText))
            : await ReadAsync([.. Ssh(_host), "cat " + string.Join(' ', files)]);
        string[] lines = text.Split('\n');
        // After the name, which may contain anything: state is field 3, user and system time are 14 and 15.
        string[] stat = lines[1][(lines[1].LastIndexOf(')') + 2)..].Split(' ');
        // cpu user nice system idle iowait irq softirq steal
        double[] machine = [.. Fields("cpu ").Skip(1).Select(Number)];
        string[] tcp = Fields("TCP:"); // inuse n orphan n tw n alloc n mem pages
        return new(
            Number(lines[0].Split(' ')[0]),
            (Number(stat[11]) + Number(stat[12])) / TicksPerSecond,
            (machine[0] + machine[1] + machine[2] + machine[5] + machine[6]) / TicksPerSecond,
            machine[7] / TicksPerSecond,
            Number(Fields("VmRSS:")[1]) / 1024,
            (int)Number(tcp[2]),
            Number(tcp[10]) * 4096 / 1048576);

        string[] Fields(string start) =>
            lines.First(line => line.StartsWith(start, StringComparison.Ordinal)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);
    }

    /// <summary>Does nothing if the server has ended already.</summary>
    internal async Task SignalAsync(string signal)
    {
        string command = $"kill -{signal} {_id} 2> /dev/null || true";
        await ReadAsync(_host == null ? ["sh", "-c", command] : [.. Ssh(_host), command]);
    }

    internal Task WaitForExitAsync() => _process.WaitForExitAsync();

    /// <summary>Ends the server at once.</summary>
    internal async Task EndAsync()
    {
        await SignalAsync("KILL");
        await WaitForExitAsync().WaitAsync(s_patience);
    }

    public void Dispose() => _process.Dispose();

    private static string[] Ssh(string host) => ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=10", host];

    private static Process Run(string[] command) =>
        Process.Start(new ProcessStartInfo(command[0], command[1..]) { RedirectStandardOutput = true })!;

    private static async Task<string> ReadAsync(string[] command)
    {
        using Process process = Run(command);
        string output;
        try
        {
            output = await process.StandardOutput.ReadToEndAsync().WaitAsync(s_patience);
            await process.WaitForExitAsync().WaitAsync(s_patience);
        }
        catch (TimeoutException)
        {
            process.Kill();
            throw;
        }
        return process.ExitCode == 0 ? output
            : throw new InvalidOperationException($"'{string.Join(' ', command)}' ended with exit code {process.ExitCode}");
    }
}
