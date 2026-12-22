using Kestrel.Transport.IoUring.Benchmarks;

switch (args)
{
    case ["compare", ..]:
        return await Compare.RunAsync(args[1..]);
    case ["server", var arm, var port, var tls]:
        await BenchServer.RunAsync(arm, int.Parse(port), bool.Parse(tls));
        return 0;
    case ["micro", ..]:
        BenchmarkDotNet.Running.BenchmarkRunner.Run<HttpBenchmark>();
        return 0;
    default:
        Console.Error.WriteLine("""
            compare [--arms sockets,iouring] [--pairs 12] [--duration 8] [--warmup 30] [--latency-load 0.7] [--workloads a,b]
                    [--server-cpus 0-3] [--client-cpus 4-7] [--client-threads 4] [--output results.jsonl] [--seed n] [--first-port 20000]
            server <arm> <port> <tls>
            micro
            """);
        return 1;
}
