# Benchmarks

Kestrel with this transport ("io_uring") against Kestrel with its own SocketTransport ("sockets"), on the same runtime, with the defaults
of both. The tool is in `benchmarks/`; how it works and how to run it is [below](#run).

**In short:** on one processor io_uring answered 1.6-1.8x as many small requests and was ahead in nearly every other workload; for 1 MB
responses with .NET 11 the result is unclear (0.96x [0.91, 1.01]). On four processors it was ahead in most workloads with 32 connections or more (small
requests 1.3x, uploads 1.9-2.0x, large responses without TLS 1.1x), but **behind with large responses over TLS** (0.90-0.96x) **and with
only 16 connections** (plaintext 0.79-0.87x; TLS 0.93-0.97x, within the noise).

Machine: Azure F16as_v6 (AMD EPYC 9V74, 16 cores without SMT), Ubuntu, Linux 7.0, server and load generator on separate cores of the same
L3 cache, loopback. A network card adds costs that are the same for both, so expect smaller ratios behind one.

Workloads: the number is the number of connections. (On one processor there are up to two fewer, 15, 30, 63 and 255, because `wrk` gives
each of its three threads the same number.) `large` is a response of 118 KB, `huge` 1 MB, `upload` a request of 64 KB, `churn` a
new connection for each request, `compute` a request that keeps the processor busy for about a millisecond.

Ratios are io_uring / sockets, the geometric mean of 5 pairs with one-sided 95% bounds; above 1 is better for requests, below 1 for CPU and
latency. Latency is the 99th percentile with both at the same rate, 70% of what the slower one reached, 3 pairs. Bounds that are far apart
mean that single runs had outliers, of either transport.

Measured with commit d5a9d50 or, where that made no difference to the code that runs, shortly before (5488130: .NET 11, all but
large-64 and huge-32, and on four processors tls-large-32; an uncommitted build between the two: .NET 10 on one processor, and the longest
waits with 1 MB responses).

## One processor

One core for the server, three for the load generator, one ring.

### .NET 11.0.1

| Workload | Sockets, req/s | io_uring, req/s | Ratio [95% bounds] | CPU per request | p99 at equal load |
|---|---:|---:|---:|---:|---:|
| plaintext-16 | 74,200 | 123,118 | 1.66x [1.65, 1.67] | 0.60x | 0.83x [0.82, 0.84] |
| plaintext-64 | 72,684 | 120,060 | 1.64x [1.62, 1.67] | 0.61x | 0.88x [0.87, 0.88] |
| plaintext-256 | 72,238 | 114,466 | 1.59x [1.55, 1.63] | 0.63x | 0.82x [0.69, 0.98] |
| json-64 | 70,900 | 114,944 | 1.63x [1.61, 1.66] | 0.61x | 0.85x [0.84, 0.86] |
| async-64 | 71,700 | 118,507 | 1.65x [1.64, 1.67] | 0.61x | 0.86x [0.84, 0.87] |
| churn-64 | 14,219 | 17,696 | 1.24x [1.19, 1.29] | 0.80x | 0.18x [0.01, 2.88] |
| upload-32 | 20,380 | 43,622 | 2.13x [2.08, 2.17] | 0.47x | 0.74x [0.70, 0.79] |
| large-64 | 18,020 | 20,467 | 1.17x [1.09, 1.26] | 0.86x | 0.99x [0.81, 1.22] |
| huge-32 | 2,348 | 2,324 | 0.96x [0.91, 1.01] | 1.04x | 0.92x [0.77, 1.10] |
| tls-16 | 59,263 | 87,357 | 1.46x [1.45, 1.48] | 0.68x | 0.85x [0.84, 0.86] |
| tls-64 | 56,240 | 83,371 | 1.48x [1.46, 1.49] | 0.68x | 0.88x [0.85, 0.92] |
| tls-large-32 | 9,112 | 11,365 | 1.24x [1.23, 1.25] | 0.80x | 0.96x [0.89, 1.04] |
| compute-32 | 826 | 830 | 1.00x [1.00, 1.01] | 1.00x | 0.93x [0.90, 0.96] |
| **Geometric mean** | | | **1.42x** | | |

### .NET 10.0.16

| Workload | Sockets, req/s | io_uring, req/s | Ratio [95% bounds] | CPU per request | p99 at equal load |
|---|---:|---:|---:|---:|---:|
| plaintext-16 | 79,185 | 125,236 | 1.59x [1.57, 1.60] | 0.63x | 0.91x [0.90, 0.92] |
| plaintext-64 | 76,166 | 136,668 | 1.80x [1.75, 1.85] | 0.56x | 0.85x [0.81, 0.90] |
| plaintext-256 | 75,211 | 130,149 | 1.72x [1.71, 1.74] | 0.58x | 0.76x [0.73, 0.80] |
| json-64 | 74,374 | 130,717 | 1.75x [1.72, 1.77] | 0.57x | 0.89x [0.87, 0.91] |
| async-64 | 74,689 | 133,428 | 1.78x [1.75, 1.82] | 0.56x | 0.87x [0.87, 0.88] |
| churn-64 | 18,289 | 31,300 | 1.73x [1.68, 1.78] | 0.58x | 0.68x [0.62, 0.73] |
| upload-32 | 20,387 | 50,444 | 2.48x [2.45, 2.51] | 0.40x | 0.72x [0.71, 0.72] |
| large-64 | 19,962 | 24,713 | 1.23x [1.22, 1.24] | 0.81x | 0.93x [0.91, 0.96] |
| huge-32 | 2,148 | 2,363 | 1.11x [1.05, 1.17] | 0.90x | 0.94x [0.83, 1.06] |
| tls-16 | 59,501 | 85,256 | 1.43x [1.43, 1.44] | 0.70x | 0.90x [0.87, 0.93] |
| tls-64 | 57,442 | 86,948 | 1.52x [1.50, 1.53] | 0.66x | 0.87x [0.85, 0.90] |
| tls-large-32 | 8,548 | 10,344 | 1.21x [1.20, 1.22] | 0.83x | 0.93x [0.88, 0.98] |
| compute-32 | 827 | 830 | 1.00x [1.00, 1.01] | 1.00x | 0.97x [0.90, 1.05] |
| **Geometric mean** | | | **1.52x** | | |

## Four processors

Four cores for the server, four for the load generator, three rings (the default there).

### .NET 11.0.1

| Workload | Sockets, req/s | io_uring, req/s | Ratio [95% bounds] | CPU per request | p99 at equal load |
|---|---:|---:|---:|---:|---:|
| plaintext-16 | 311,876 | 273,985 | 0.87x [0.86, 0.88] | 1.21x | 0.83x [0.78, 0.88] |
| plaintext-64 | 339,564 | 443,656 | 1.29x [1.17, 1.42] | 0.73x | 0.79x [0.64, 0.97] |
| plaintext-256 | 350,079 | 448,022 | 1.29x [1.20, 1.37] | 0.72x | 0.91x [0.74, 1.12] |
| json-64 | 344,491 | 442,023 | 1.28x [1.27, 1.29] | 0.77x | 0.58x [0.41, 0.82] |
| async-64 | 333,827 | 427,290 | 1.30x [1.26, 1.33] | 0.75x | 0.59x [0.52, 0.66] |
| churn-64 | 65,968 | 76,329 | 1.16x [1.14, 1.18] | 0.94x | 0.88x [0.67, 1.16] |
| upload-32 | 78,446 | 155,497 | 1.98x [1.96, 2.00] | 0.49x | 0.62x [0.52, 0.73] |
| large-64 | 81,235 | 88,240 | 1.09x [1.06, 1.12] | 0.92x | 0.72x [0.59, 0.87] |
| huge-32 | 9,366 | 10,368 | 1.10x [1.06, 1.15] | 0.91x | 0.68x [0.42, 1.12] |
| tls-16 | 238,639 | 233,666 | 0.93x [0.82, 1.05] | 1.12x | 0.88x [0.81, 0.96] |
| tls-64 | 245,989 | 266,540 | 1.09x [1.06, 1.13] | 0.78x | 0.77x [0.70, 0.84] |
| tls-large-32 | 32,748 | 29,424 | 0.90x [0.88, 0.92] | 0.98x | 1.02x [0.96, 1.07] |
| compute-32 | 3,393 | 3,397 | 1.00x [1.00, 1.00] | 1.00x | 1.13x [1.09, 1.17] |
| **Geometric mean** | | | **1.15x** | | |

### .NET 10.0.16

| Workload | Sockets, req/s | io_uring, req/s | Ratio [95% bounds] | CPU per request | p99 at equal load |
|---|---:|---:|---:|---:|---:|
| plaintext-16 | 338,561 | 278,367 | 0.79x [0.74, 0.86] | 1.29x | 5.48x [3.61, 8.32] |
| plaintext-64 | 372,692 | 493,280 | 1.34x [1.29, 1.40] | 0.75x | 0.16x [0.03, 0.73] |
| json-64 | 360,550 | 481,433 | 1.33x [1.31, 1.35] | 0.76x | 0.41x [0.29, 0.58] |
| churn-64 | 61,087 | 67,786 | 1.11x [1.08, 1.13] | 0.93x | 1.15x [0.98, 1.36] |
| upload-32 | 82,933 | 159,781 | 1.93x [1.91, 1.96] | 0.52x | 0.70x [0.64, 0.76] |
| large-64 | 83,694 | 96,207 | 1.13x [1.08, 1.19] | 0.90x | 0.84x [0.01, 57.52] |
| huge-32 | 9,394 | 10,449 | 1.11x [1.06, 1.16] | 0.91x | 0.67x [0.42, 1.07] |
| tls-16 | 248,646 | 255,252 | 0.97x [0.84, 1.12] | 1.05x | 21.68x [9.45, 49.77] |
| tls-64 | 268,571 | 322,029 | 1.22x [1.15, 1.30] | 0.82x | 0.76x [0.53, 1.11] |
| tls-large-32 | 33,396 | 31,390 | 0.96x [0.93, 0.99] | 1.02x | 0.80x [0.52, 1.24] |
| **Geometric mean** | | | **1.16x** | | |

`plaintext-256`, `async-64` and `compute-32` were not measured with .NET 10 on four processors.

* **16 connections:** SocketTransport is faster without TLS; with TLS the difference is within the noise. With .NET 10 the latency under load is much worse as well: 16-27 ms instead of 3-4 ms for
  plaintext and 53-131 ms instead of 4-5 ms with TLS; with .NET 11 it is a little better than with sockets. The cause and what helps are in
  [KNOWN-ISSUES](docs/KNOWN-ISSUES.md#performance).
* **Load generator:** with small requests it was at 80-98% of its four cores, which may have held back the faster one. With `tls-large-32` it
  was at up to 95% with SocketTransport and 87-93% with io_uring, so SocketTransport may be further ahead there than the table says.
* **Memory:** the server's resident memory was higher with io_uring in every workload with four processors, by 2-15 MB in most and by 32 MB
  (105 instead of 72 MB) with plaintext-256 on .NET 11. With one processor the difference was between 6 MB less and 21 MB more.
* **Longest waits** at 70% load, 20 s per run, a new server for each: 1 MB responses with .NET 11 11-38 ms (12 runs), sockets 9-28 ms (14
  runs); 118 KB responses with .NET 10 10-66 ms (9 runs), sockets 17-165 ms (9 runs). One io_uring run of the table for .NET 10 had a 99th
  percentile of 272 ms with large-64, the others 4 ms; it did not happen again in 18 more, 9 each on two sets of cores.

## Prerequisites

Install `wrk`:

```bash
sudo apt-get install wrk
```

Build the pinned `wrk2` revision:

```bash
git clone https://github.com/giltene/wrk2.git
cd wrk2
git checkout 44a94c17d8e6a0bac8559b53da76848e430cb7a7
git apply /path/to/this/repository/benchmarks/wrk2-many-connections.patch
make -j
sudo install -m 0755 wrk /usr/local/bin/wrk2
```

## Run

```bash
dotnet run -c Release -f net11.0 --project benchmarks/Kestrel.Transport.IoUring.Benchmarks -- \
  compare --arms sockets,iouring --pairs 12 --server-cpus 0-3 --client-cpus 8-15 --client-threads 8
```

* With `--server-host user@host --address 10.0.0.4` the server runs on another machine, which is reached with `ssh` and has the same build
  in the same directory. `--rates 1000,10000` compares latency, CPU time and memory at these numbers of requests per second. The workloads
  for that (`json-2000`, `tls-2000`, `page-2000`, `wait-2000`, `upload-2000`, `chat-2000`, `chat-64`, `api-2000`, `json-10000`, `tls-10000`) have to be named. `wrk2` needs
  `benchmarks/wrk2-many-connections.patch`: without it, thousands of connections send their few requests in bursts.
  `storm` measures thousands of TLS clients that connect at the same moment.
* An arm is `sockets` or `iouring`, optionally with variants: `iouring+inline+plain+rings4`. The baseline comes first. `iouring@directory`
  runs the server from another build of the benchmarks, to compare two versions of the library.
* One pair is both arms back to back in random order. Every sample gets a fresh server process, pinned before it starts, that
  reports which transport, how many rings and which kernel flags it really uses; a mismatch fails the sample.
* A cell reports the geometric mean of its paired ratios with one-sided 95% bounds: `faster` (lower bound at least 1), `not
  slower` (at least 0.98), `SLOWER` (upper bound below 0.98) or `inconclusive`. `--latency-load 0.7` adds the p99 of both arms at 70% of
  what the slower one reached, with `wrk2`.
* PASS needs every cell to be at least `not slower`, the lower bound of the geometric mean of all cells to be above 1 and, if measured, the
  upper bound of each latency ratio to be at most 1.10. By that measure four processors fail, and one processor passes with .NET 10. Any
  failed sample or request
  error fails its cell; in a latency run of the baseline it makes the cell inconclusive. Exit codes: 0 pass, 2 fail, 3 inconclusive. Every sample, failed ones included, is appended to `--output`,
  which comparisons that run at the same time cannot share.
* Warm-up matters: pinned to one CPU, a server needs 20-30 s under load to reach its steady speed, with TLS 30-45 s, because compiling
  competes with serving. Ratios taken before that were misleading. `--warmup` defaults to 30 s, and TLS gets half as much again.
* `client` is the load generator's CPU use. Near 100% it is the bottleneck, and the ratio says little about the server.
* Comparing `sockets` with itself (`--arms sockets,sockets+again`) shows the noise of a machine and how many pairs it needs.
