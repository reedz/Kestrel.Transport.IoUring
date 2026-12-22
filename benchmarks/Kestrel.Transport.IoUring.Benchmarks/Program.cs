using Kestrel.Transport.IoUring.Benchmarks;

switch (args)
{
    case ["compare", ..]:
        return await Compare.RunAsync(args[1..]);
    case ["server", var arm, var port, var tls]:
        await BenchServer.RunAsync(arm, int.Parse(port), bool.Parse(tls));
        return 0;
    case ["soak", ..]:
        return await Soak.RunAsync(args[1..]);
    case ["soak-server", var arm, var port]:
        await BenchServer.RunSoakAsync(arm, int.Parse(port));
        return 0;
    case ["micro", ..]:
        BenchmarkDotNet.Running.BenchmarkRunner.Run<HttpBenchmark>();
        return 0;
    default:
        Console.Error.WriteLine("""
            compare [--arms sockets,iouring] [--pairs 12] [--duration 8] [--warmup 30] [--latency-load 0.7] [--workloads a,b]
                    [--server-cpus 0-3] [--client-cpus 4-7] [--client-threads 4] [--output results.jsonl] [--seed n] [--first-port 20000]
            soak    [--arm iouring] [--minutes 60] [--round 60] [--clients 24] [--host 127.0.0.1] [--port 19000] [--server-cpus 0-1]
            server <arm> <port> <tls>
            micro
            """);
        return 1;
}
