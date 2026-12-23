using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>
/// Compares transports under load, pair by pair. One pair is both arms back to back in random order, each against a fresh
/// server process that was pinned before it started. A sample that fails is recorded and fails its cell; nothing is dropped.
/// The verdict for a cell is a statement with 95% confidence, or "inconclusive".
/// </summary>
public static partial class Compare
{
    private sealed record Workload(string Name, string Path, int Connections, bool Tls = false, string? Script = null, bool Close = false);

    private sealed record Sample(
        int Pair, string Arm, string Workload, double Rps, double P50Ms, double P99Ms, double ServerCpuUs, double ServerCores,
        double ClientCores, double RssMb, long Errors, string Server, string? Failure, double P999Ms = 0, double MachineCores = 0,
        double StolenCores = 0, int Connections = 0, double TcpMb = 0);

    private static readonly Workload[] s_workloads =
    [
        new("plaintext-16", "/plaintext", 16),
        new("plaintext-64", "/plaintext", 64),
        new("plaintext-256", "/plaintext", 256),
        new("json-64", "/json", 64),
        new("async-64", "/async", 64),
        new("churn-64", "/plaintext", 64, Close: true),
        new("large-64", "/large", 64),
        new("huge-32", "/huge", 32),
        new("upload-32", "/upload", 32, Script: "wrk.method = 'POST'\nwrk.body = string.rep('x', 65536)\n"),
        new("tls-16", "/plaintext", 16, Tls: true),
        new("tls-64", "/plaintext", 64, Tls: true),
        new("tls-large-32", "/large", 32, Tls: true),
        new("compute-32", "/compute", 32),
    ];

    private const string OneOfFivePosts = """
        local body = '{"channel":"general","text":"' .. string.rep('Looks good to me. ', 40) .. '"}'
        local n = 0
        local post = {["Content-Type"] = "application/json"}
        request = function()
          n = n + 1
          if n % 5 == 0 then return wrk.format("POST", nil, post, body) end
          return wrk.format("GET")
        end
        """;

    // Many connections, for a server on another machine. Only by name.
    private static readonly Workload[] s_networkWorkloads =
    [
        new("json-2000", "/json", 2000),
        new("tls-2000", "/json", 2000, Tls: true),
        new("page-2000", "/page", 2000),
        new("wait-2000", "/wait", 2000),
        new("upload-2000", "/upload", 2000, Script: "wrk.method = 'POST'\nwrk.body = string.rep('x', 65536)\n"),
        new("chat-2000", "/chat", 2000, Tls: true, Script: OneOfFivePosts),
        new("chat-64", "/chat", 64, Tls: true, Script: OneOfFivePosts),
        new("api-2000", "/api", 2000, Tls: true, Script: OneOfFivePosts),
        new("json-10000", "/json", 10_000),
        new("tls-10000", "/json", 10_000, Tls: true),
    ];

    private const double NonInferior = 0.98;
    private const double MaxLatencyRatio = 1.10;

    public static async Task<int> RunAsync(string[] args)
    {
        string Get(string name, string fallback)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        string[] arms = Get("--arms", "sockets,iouring").Split(',');
        int pairs = int.Parse(Get("--pairs", "12"));
        int seconds = int.Parse(Get("--duration", "8"));
        int warmup = int.Parse(Get("--warmup", "30"));
        // Matched-load latency: both arms at this share of what the slower one reached. 0 skips it.
        double load = double.Parse(Get("--latency-load", "0"), CultureInfo.InvariantCulture);
        string serverCpus = Get("--server-cpus", "0");
        string clientCpus = Get("--client-cpus", "1");
        int clientThreads = int.Parse(Get("--client-threads", "1"));
        // Comparisons that run at the same time on other CPUs need their own range of 1,000 ports.
        int firstPort = int.Parse(Get("--first-port", "20000"));
        // The server runs on another machine, which has the same build in the same directory and is reached with ssh.
        string? serverHost = Get("--server-host", "") is { Length: > 0 } name ? name : null;
        string address = Get("--address", "127.0.0.1");
        // Requests per second to compare the latency at, instead of how many requests are possible.
        int[] rates = [.. Get("--rates", "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(static rate => int.Parse(rate, CultureInfo.InvariantCulture))];
        string output = Get("--output", "benchmark-results.jsonl");
        string? only = Get("--workloads", "") is { Length: > 0 } list ? list : null;
        Workload[] workloads = only is null
            ? s_workloads
            : only.Split(',').Select(wanted => s_workloads.Concat(s_networkWorkloads).Single(w => w.Name == wanted)).ToArray();
        if (arms.Length != 2)
            throw new ArgumentException("--arms takes exactly two arms, the baseline first.");
        if (pairs < 2)
            throw new ArgumentException("--pairs must be at least 2: one pair says nothing about the noise.");

        int seed = int.Parse(Get("--seed", Random.Shared.Next().ToString(CultureInfo.InvariantCulture)));
        var random = new Random(seed);
        Console.WriteLine($"{arms[1]} vs {arms[0]}: {pairs} pairs of {seconds}s after {warmup}s warm-up, server CPUs {serverCpus}, " +
            $"client CPUs {clientCpus} ({clientThreads} threads), seed {seed}");
        // Not shared: comparisons that run at the same time would overwrite each other's samples.
        await using var log = new StreamWriter(new FileStream(output, FileMode.Append, FileAccess.Write, FileShare.None)) { AutoFlush = true };
        var context = new RunContext(serverCpus, clientCpus, clientThreads, warmup, seconds, firstPort, serverHost, address);
        if (rates.Length > 0)
            return await CompareAtRatesAsync(context, arms, workloads, rates, pairs, random, log);
        var ratios = new Dictionary<string, List<double>>();
        bool allPass = true, anyFail = false;
        Console.WriteLine($"{"workload",-14} {"rps " + arms[0],12} {"rps " + arms[1],12}  {"ratio",6} {"1-sided 95%",15}  {"CPU/request",11}  {"client",6}  verdict");
        foreach (Workload workload in workloads)
        {
            var samples = new List<Sample>();
            for (int pair = 0; pair < pairs; pair++)
            {
                foreach (string arm in random.Next(2) == 0 ? arms : [arms[1], arms[0]])
                {
                    Sample sample = await MeasureAsync(context, pair, arm, workload, rate: null);
                    samples.Add(sample);
                    await log.WriteLineAsync(JsonSerializer.Serialize(sample));
                }
            }

            string[] failures = samples.Where(s => s.Failure != null || s.Errors > 0).Select(s => $"{s.Arm}: {s.Failure ?? $"{s.Errors} errors"}").ToArray();
            if (failures.Length > 0)
            {
                Console.WriteLine($"{workload.Name,-14} FAIL: {failures.Length} of {samples.Count} samples failed, first {failures[0]}");
                anyFail = true;
                continue;
            }

            double[] PairRatios(Func<Sample, double> value) => samples.GroupBy(s => s.Pair)
                .Select(p => value(p.Single(s => s.Arm == arms[1])) / value(p.Single(s => s.Arm == arms[0]))).ToArray();
            double Median(string arm, Func<Sample, double> value) => MedianOf([.. samples.Where(s => s.Arm == arm).Select(value)]);
            double[] rps = PairRatios(static s => s.Rps);
            ratios[workload.Name] = [.. rps];
            RatioEstimate estimate = RatioEstimate.FromRatios(rps);
            RatioEstimate cpu = RatioEstimate.FromRatios(PairRatios(static s => s.ServerCpuUs));
            double Client(string arm) => samples.Where(s => s.Arm == arm).Max(s => s.ClientCores) / Math.Min(clientThreads, CountCpus(clientCpus));
            double client = Math.Max(Client(arms[0]), Client(arms[1]));
            // An arm whose client is the bottleneck is faster than it looks. For the second arm that does not matter if it wins anyway.
            // For the first arm it does not matter if the second one loses anyway.
            bool clientLimited = Client(arms[0]) > 0.95 && estimate.Upper >= NonInferior || Client(arms[1]) > 0.95 && estimate.Lower < 1;
            string verdict = clientLimited ? "inconclusive" : estimate.Upper < NonInferior ? "SLOWER"
                : estimate.Lower >= 1 ? "faster" : estimate.Lower >= NonInferior ? "not slower" : "inconclusive";
            allPass &= estimate.Lower >= NonInferior && !clientLimited;
            anyFail |= verdict == "SLOWER";
            string latency = "";
            if (load > 0)
            {
                (latency, bool? acceptable) = await CompareLatencyAsync(context, arms, workload, samples, load, pairs, random, log);
                allPass &= acceptable == true;
                anyFail |= acceptable == false;
            }
            Console.WriteLine($"{workload.Name,-14} {Median(arms[0], static s => s.Rps),12:N0} {Median(arms[1], static s => s.Rps),12:N0}  {estimate.Ratio,6:F3} " +
                $"[{estimate.Lower:F3}, {estimate.Upper:F3}]  {cpu.Ratio,11:F3}  {client,6:P0}  {verdict}{(client > 0.95 ? " (client saturated)" : "")}{latency}");
        }

        if (ratios.Count > 0)
        {
            RatioEstimate overall = RatioEstimate.Combine([.. ratios.Values]);
            Console.WriteLine($"{"geometric mean",-14} {"",12} {"",12}  {overall.Ratio,6:F3} [{overall.Lower:F3}, {overall.Upper:F3}]");
            allPass &= overall.Lower > 1;
        }
        Console.WriteLine((anyFail ? "RESULT: FAIL" : allPass ? "RESULT: PASS" : "RESULT: INCONCLUSIVE") + (load > 0 ? "" : " (throughput only)"));
        return anyFail ? 2 : allPass ? 0 : 3;
    }

    private sealed record RunContext(string ServerCpus, string ClientCpus, int ClientThreads, int Warmup, int Seconds, int FirstPort,
        string? ServerHost, string Address);

    private static double MedianOf(double[] values)
    {
        Array.Sort(values);
        int middle = values.Length / 2;
        return values.Length % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    /// <summary>The number of CPUs in a list such as <c>0-3,8</c>.</summary>
    private static int CountCpus(string list) => list.Split(',').Sum(static part =>
    {
        int[] ends = [.. part.Split('-').Select(static end => int.Parse(end, CultureInfo.InvariantCulture))];
        return ends[^1] - ends[0] + 1;
    });

    /// <summary>Acceptable: true, false, or null if the samples do not tell.</summary>
    private static async Task<(string Text, bool? Acceptable)> CompareLatencyAsync(
        RunContext context, string[] arms, Workload workload, List<Sample> samples, double load, int pairs, Random random, StreamWriter log)
    {
        int rate = (int)(load * arms.Min(arm => samples.Where(s => s.Arm == arm).Average(s => s.Rps)));
        var ratios = new List<double>();
        for (int pair = 0; pair < Math.Max(3, pairs / 2); pair++)
        {
            var p99 = new Dictionary<string, double>();
            foreach (string arm in random.Next(2) == 0 ? arms : [arms[1], arms[0]])
            {
                Sample sample = await MeasureAsync(context, pair, arm, workload, rate);
                await log.WriteLineAsync(JsonSerializer.Serialize(sample with { Workload = $"{workload.Name}@{rate}" }));
                if (sample.Failure != null || sample.Errors > 0 || !Sustained(sample, rate))
                    return ($"; p99 at {rate:N0}/s: {arm} did not sustain it", arm == arms[1] ? false : null);
                p99[arm] = sample.P99Ms;
            }
            ratios.Add(p99[arms[1]] / p99[arms[0]]);
        }

        RatioEstimate estimate = RatioEstimate.FromRatios(ratios);
        return ($"; p99 at {rate:N0}/s: {estimate.Ratio:F2} [{estimate.Lower:F2}, {estimate.Upper:F2}]",
            estimate.Upper <= MaxLatencyRatio ? true : estimate.Lower > MaxLatencyRatio ? false : null);
    }

    /// <summary>
    /// The latency, the CPU time and the memory of both arms at the same numbers of requests per second. Fails if the 99th percentile is
    /// certainly more than 10% worse, or if the second arm does not sustain a rate.
    /// </summary>
    private static async Task<int> CompareAtRatesAsync(
        RunContext context, string[] arms, Workload[] workloads, int[] rates, int pairs, Random random, StreamWriter log)
    {
        bool allPass = true, anyFail = false;
        Console.WriteLine($"medians of {arms[0]} -> {arms[1]}, ratios with 1-sided 95% bounds; cores: of the process / of the whole machine");
        foreach (Workload workload in workloads)
        {
            foreach (int rate in rates)
            {
                var samples = new List<Sample>();
                for (int pair = 0; pair < pairs; pair++)
                {
                    foreach (string arm in random.Next(2) == 0 ? arms : [arms[1], arms[0]])
                    {
                        Sample sample = await MeasureAsync(context, pair, arm, workload, rate);
                        sample = sample with { Workload = $"{workload.Name}@{rate}" };
                        samples.Add(sample);
                        await log.WriteLineAsync(JsonSerializer.Serialize(sample));
                    }
                }

                string title = $"{workload.Name}@{rate}";
                Sample[] bad = [.. samples.Where(s => s.Failure != null || s.Errors > 0 || !Sustained(s, rate))];
                if (bad.Length > 0)
                {
                    Console.WriteLine($"{title,-20} {bad.Length} of {samples.Count} samples failed: " + string.Join("; ", bad.GroupBy(static s => s.Arm).Select(static g =>
                        $"{g.Key} {g.Count()}x, first {g.First().Failure ?? $"{g.First().Errors} errors, {g.First().Rps:N0}/s"}")));
                    allPass = false;
                    anyFail |= bad.Any(s => s.Arm == arms[1]);
                    continue;
                }

                RatioEstimate Ratio(Func<Sample, double> value) => RatioEstimate.FromRatios([.. samples.GroupBy(static s => s.Pair)
                    .Select(p => value(p.Single(s => s.Arm == arms[1])) / value(p.Single(s => s.Arm == arms[0])))]);
                string Medians(Func<Sample, double> value, string format) => string.Join(" -> ", arms.Select(arm =>
                    MedianOf([.. samples.Where(s => s.Arm == arm).Select(value)]).ToString(format, CultureInfo.InvariantCulture)));
                RatioEstimate p99 = Ratio(static s => s.P99Ms), cpu = Ratio(static s => s.ServerCpuUs);
                string verdict = p99.Upper <= MaxLatencyRatio ? "ok" : p99.Lower > MaxLatencyRatio ? "WORSE" : "inconclusive";
                allPass &= verdict == "ok";
                anyFail |= verdict == "WORSE";
                Console.WriteLine($"{title,-20} p50 {Medians(static s => s.P50Ms, "F2")} ms; p99 {Medians(static s => s.P99Ms, "F2")} ms, {p99.Ratio:F2} [{p99.Lower:F2}, {p99.Upper:F2}]; " +
                    $"p99.9 {Medians(static s => s.P999Ms, "F2")} ms; CPU/request {cpu.Ratio:F2} [{cpu.Lower:F2}, {cpu.Upper:F2}]; " +
                    $"cores {Medians(static s => s.ServerCores, "F2")} / {Medians(static s => s.MachineCores, "F2")}; RSS {Medians(static s => s.RssMb, "F0")} MB, TCP {Medians(static s => s.TcpMb, "F0")} MB " +
                    $"with {Medians(static s => s.Connections, "F0")} sockets on the machine; stolen {samples.Max(static s => s.StolenCores):F2} cores at most  {verdict}");
            }
        }
        Console.WriteLine(anyFail ? "RESULT: FAIL" : allPass ? "RESULT: PASS" : "RESULT: INCONCLUSIVE");
        return anyFail ? 2 : allPass ? 0 : 3;
    }

    private static bool Sustained(Sample sample, int rate) => sample.Rps >= rate * 0.95 && sample.Rps <= rate * 1.05;

    private static int s_samples;

    private static async Task<Sample> MeasureAsync(RunContext context, int pair, string arm, Workload workload, int? rate)
    {
        string server = "";
        try
        {
            int port = context.FirstPort + s_samples++ % 1000;
            // "arm@directory" runs the server from another build of the benchmarks, to compare two versions of the library.
            string[] build = arm.Split('@');
            string[] arguments = ["server", build[0], $"{port}", $"{workload.Tls}"];
            if (context.ServerHost != null)
                arguments = [.. arguments, "0.0.0.0"];
            // At a fixed rate wrk2 spreads the first requests of all connections over the time between two requests of one, then calibrates
            // for ten seconds, and only then records. (That is with wrk2-many-connections.patch.)
            double opening = rate is { } r ? Math.Max(0.005 * workload.Connections / context.ClientThreads, (double)workload.Connections / r) : 0;
            int seconds = rate == null ? context.Seconds : (int)Math.Ceiling(opening) + 10 + Math.Max(context.Seconds, 10);
            int warmupSeconds = workload.Tls ? context.Warmup * 3 / 2 : context.Warmup; // more code to compile while the server is busy
            using ServerProcess process = await ServerProcess.StartAsync(context.ServerHost, context.ServerCpus, build.ElementAtOrDefault(1),
                TimeSpan.FromSeconds(warmupSeconds + seconds + 300), arguments);
            try
            {
                server = await process.ReadyAsync();
                ServerInfo info = JsonSerializer.Deserialize<ServerInfo>(server)!;
                VerifyConfiguration(build[0].Split('+'), info);

                // Before a fixed rate only the code gets warm: a server that has just been flooded keeps the memory.
                Workload warm = rate == null ? workload : workload with { Connections = Math.Min(workload.Connections, 64) };
                (string warmup, _) = await LoadAsync(context, warm, port, warmupSeconds, rate: null);
                if (CountErrors(warmup) is > 0 and var warmupErrors)
                    throw new InvalidOperationException($"{warmupErrors} errors while warming up");

                long started = Stopwatch.GetTimestamp();
                Task<(string Text, TimeSpan Cpu)> load = LoadAsync(context, workload, port, seconds, rate);
                async Task<ServerProcess.Usage> UsageAtAsync(double second)
                {
                    TimeSpan wait = TimeSpan.FromSeconds(second) - Stopwatch.GetElapsedTime(started);
                    if (wait > TimeSpan.Zero)
                        await Task.WhenAny(load, Task.Delay(wait));
                    if (load.IsCompleted)
                    {
                        await load;
                        throw new InvalidOperationException("the load generator ended early");
                    }
                    return await process.UsageAsync();
                }

                // While all are connected, and neither connect nor leave.
                ServerProcess.Usage before = await UsageAtAsync(rate == null ? 1 : opening + 10), after = await UsageAtAsync(seconds - 1);
                (string text, TimeSpan clientCpu) = await load;
                double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds, observed = after.Clock - before.Clock;
                Match recorded = RecordedRegex().Match(text);
                if (rate != null && !recorded.Success)
                    throw new InvalidOperationException("wrk2 lacks wrk2-many-connections.patch");
                double rps = rate == null ? double.Parse(RpsRegex().Match(text).Groups[1].Value, CultureInfo.InvariantCulture)
                    : double.Parse(recorded.Groups[1].Value, CultureInfo.InvariantCulture) / double.Parse(recorded.Groups[2].Value, CultureInfo.InvariantCulture);
                double serverCores = (after.CpuSeconds - before.CpuSeconds) / observed;
                return new(pair, arm, workload.Name, rps, Percentile(text, "50"), Percentile(text, "99"), serverCores / rps * 1e6, serverCores,
                    clientCpu.TotalSeconds / elapsed, after.RssMb, CountErrors(text), server, Failure: null, rate == null ? 0 : Percentile(text, "99.9"),
                    (after.MachineCpuSeconds - before.MachineCpuSeconds) / observed, (after.StolenSeconds - before.StolenSeconds) / observed,
                    after.Connections, after.TcpMb);
            }
            finally
            {
                await process.EndAsync();
            }
        }
        catch (Exception ex)
        {
            return new(pair, arm, workload.Name, 0, 0, 0, 0, 0, 0, 0, 0, server, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static long CountErrors(string text) =>
        ErrorsRegex().Matches(text).Sum(static m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));

    /// <summary>The kernel drops what it does not support; the sample would then carry the wrong name.</summary>
    private static void VerifyConfiguration(string[] arm, ServerInfo info)
    {
        const uint SqPoll = 1 << 1, DeferTaskRun = 1 << 13;
        bool matches = info.Transport == arm[0] && arm.Skip(1).All(variant => variant switch
        {
            "plain" => info.SetupFlags == 0,
            "defer" => (info.SetupFlags & DeferTaskRun) != 0,
            "sqpoll" => (info.SetupFlags & SqPoll) != 0,
            "files" => info.RegisteredFiles,
            _ when variant.StartsWith("rings", StringComparison.Ordinal) => info.Rings == int.Parse(variant[5..], CultureInfo.InvariantCulture),
            _ => true,
        });
        // Every arm is meant to have it.
        matches &= arm[0] != "iouring" || info.BufferRing || Environment.OSVersion.Version < new Version(6, 0);
        if (!matches)
            throw new InvalidOperationException($"the server is not what was asked for: {info}");
    }

    // When started through "dotnet x.dll" the entry point is that assembly; an apphost needs no argument.
    internal static string[] EntryPoint() =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? [typeof(Compare).Assembly.Location] : [];

    private static async Task<(string Output, TimeSpan Cpu)> LoadAsync(RunContext context, Workload workload, int port, int seconds, int? rate)
    {
        List<string> arguments =
        [
            "-c", context.ClientCpus, rate is null ? "wrk" : "wrk2", $"-t{context.ClientThreads}", $"-c{workload.Connections}", $"-d{seconds}s", "--latency",
        ];
        if (rate is { } r)
            arguments.Add($"-R{r}");
        // Thousands of handshakes take a cold server more than the usual 2 s, and a connection that waits for its turn is not one without an
        // answer.
        if (workload.Connections >= 1000)
            arguments.AddRange(["--timeout", $"{Math.Max(10, 3 * workload.Connections / (rate ?? int.MaxValue))}s"]);
        if (workload.Close)
            arguments.AddRange(["-H", "Connection: close"]);
        string? script = null;
        if (workload.Script != null)
        {
            script = Path.GetTempFileName();
            await File.WriteAllTextAsync(script, workload.Script);
            arguments.AddRange(["-s", script]);
        }
        arguments.Add($"{(workload.Tls ? "https" : "http")}://{context.Address}:{port}{workload.Path}");
        try
        {
            TimeSpan before = ReapedChildrenCpu();
            using Process process = Start("taskset", arguments);
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 60));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                process.Kill();
                throw new TimeoutException("the load generator did not end");
            }
            string text = await output;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"the load generator exited with code {process.ExitCode}: {await process.StandardError.ReadToEndAsync()}");
            return (text, ReapedChildrenCpu() - before);
        }
        finally
        {
            if (script != null)
                File.Delete(script);
        }
    }

    /// <summary>CPU time of the child processes that have ended. The load generator is the only one that does while it runs.</summary>
    private static unsafe TimeSpan ReapedChildrenCpu()
    {
        const int RusageChildren = -1;
        long* usage = stackalloc long[18]; // struct rusage: user and system time as (seconds, microseconds), then counters
        if (getrusage(RusageChildren, usage) != 0)
            throw new InvalidOperationException("getrusage failed");
        return TimeSpan.FromSeconds(usage[0] + usage[2]) + TimeSpan.FromMicroseconds(usage[1] + usage[3]);
    }

    [DllImport("libc")]
    private static extern unsafe int getrusage(int who, long* usage);

    private static Process Start(string file, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }

    private static double Percentile(string text, string percentile)
    {
        Match match = Regex.Match(text, $@"^\s*{Regex.Escape(percentile)}0*(?:\.000)?%\s+([\d.]+)(us|ms|s|m)\s*$", RegexOptions.Multiline);
        double value = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return match.Groups[2].Value switch { "us" => value / 1000, "ms" => value, "s" => value * 1000, _ => value * 60_000 };
    }

    [GeneratedRegex(@"Requests/sec:\s+([\d.]+)")]
    private static partial Regex RpsRegex();

    [GeneratedRegex(@"Recorded: (\d+) in ([\d.]+)s")]
    private static partial Regex RecordedRegex();

    [GeneratedRegex(@"(?:connect|read|write|timeout|Non-2xx or 3xx responses:) (\d+)")]
    private static partial Regex ErrorsRegex();
}
