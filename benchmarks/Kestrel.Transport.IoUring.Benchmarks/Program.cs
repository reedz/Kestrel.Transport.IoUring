using System.Net;
using Kestrel.Transport.IoUring.Benchmarks;

switch (args)
{
    case ["compare", ..]:
        return await Compare.RunAsync(args[1..]);
    case ["server", var arm, var port, var tls]:
        await BenchServer.RunAsync(arm, int.Parse(port), bool.Parse(tls), IPAddress.Loopback);
        return 0;
    case ["server", var arm, var port, var tls, var address]:
        await BenchServer.RunAsync(arm, int.Parse(port), bool.Parse(tls), IPAddress.Parse(address));
        return 0;
    case ["storm", ..]:
        return await Storm.RunAsync(args[1..]);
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
                    [--rates 1000,10000] [--server-host user@host --address 10.0.0.4]
            storm   [--arms sockets,iouring] [--pairs 5] [--connections 2000] [--waves 5] [--server-cpus 0-3] [--server-host user@host --address 10.0.0.4]
            soak    [--arm iouring] [--minutes 60] [--round 60] [--clients 24] [--host 127.0.0.1] [--port 19000] [--server-cpus 0-1]
                    [--server-host user@host]
            server <arm> <port> <tls> [address]
            micro
            """);
        return 1;
}
