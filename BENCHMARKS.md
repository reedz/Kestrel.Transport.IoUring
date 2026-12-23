# Benchmarks

Kestrel with this transport ("io_uring") against Kestrel with its own SocketTransport ("sockets"), on the same runtime, with the defaults
of both. The tool is in `benchmarks/`; how it works and how to run it is [below](#run).

**In short:** on one processor io_uring answered more requests in every workload measured, 1.6-1.7x with small ones. On four processors it
was ahead with 64 connections (1.2x with small requests), about equal with large responses, and **behind with only 16 connections**
(0.84x plaintext, 0.93x TLS).

> **These tables are older than the current code.** Each names its commit. Not measured yet: ThreadPool threads that help a ring with large
> responses (f09ef33 and later), with more than one ring; and .NET 10 on several processors.

Machine: Azure F16as_v6 (AMD EPYC, 16 cores without SMT), Ubuntu, Linux 7.0, server and load generator on separate cores of the same L3
cache, loopback. A network card adds costs that are the same for both, so expect smaller ratios behind one.

Workloads: the number is the number of connections. `large` is a response of 118 KB, `huge` 1 MB, `upload` a request of 64 KB, `churn` a
new connection for each request, `compute` a request that keeps the processor busy for about a millisecond.

Ratios are io_uring / sockets, the geometric mean of 5 pairs (3 for churn-64 on four processors and for commit 655284c) with one-sided 95% bounds; above 1 is better for requests, below 1 for CPU and latency.
Latency is the 99th percentile with both at the same rate, 70% of what the slower one reached.

## One processor

Commit 17954c6, one core for the server, three for the load generator, one ring.

### .NET 11.0.1

| Workload | Sockets, req/s | io_uring, req/s | Ratio [95% bounds] | CPU per request | p99 at equal load |
|---|---:|---:|---:|---:|---:|
| plaintext-16 | 71,886 | 116,568 | 1.63x [1.61, 1.64] | 0.62x | 0.84x [0.83, 0.85] |
| plaintext-64 | 69,936 | 116,573 | 1.68x [1.65, 1.71] | 0.59x | 0.83x [0.77, 0.91] |
| plaintext-256 | 67,890 | 110,241 | 1.62x [1.60, 1.64] | 0.62x | sockets did not sustain it |
| json-64 | 67,850 | 113,134 | 1.67x [1.64, 1.71] | 0.60x | 0.85x [0.78, 0.93] |
| async-64 | 69,003 | 117,541 | 1.70x [1.68, 1.72] | 0.59x | 0.87x [0.84, 0.91] |
| churn-64 | 13,280 | 16,299 | 1.22x [1.19, 1.26] | 0.82x | 0.14x [0.01, 2.55] |
| upload-32 | 19,655 | 21,272 | 1.08x [1.06, 1.09] | 0.93x | 0.96x [0.94, 0.98] |
| large-64 | 18,960 | 23,292 | 1.23x [1.22, 1.24] | 0.81x | 0.85x [0.76, 0.96] |
| tls-16 | 58,002 | 83,190 | 1.44x [1.42, 1.45] | 0.70x | 0.86x [0.85, 0.86] |
| tls-64 | 55,113 | 82,457 | 1.49x [1.47, 1.51] | 0.67x | iouring did not sustain it |
| tls-large-32 | 8,915 | 10,808 | 1.24x [1.21, 1.28] | 0.80x | 0.90x [0.85, 0.95] |
| compute-32 | 822 | 826 | 1.00x [1.00, 1.01] | 0.99x | 0.93x [0.92, 0.94] |
| **Geometric mean** | | | **1.39x** | | |

* Uploads and small requests were changed after this. With commit 0047da5 on .NET 11: plaintext-16 1.65x, plaintext-64 1.67x, plaintext-256
  1.61x, json-64 1.65x.
* "Did not sustain it": one of the two did not reach 98% of the rate in at least one run, so the latencies cannot be compared.

### .NET 10

| Workload | Sockets, req/s | io_uring, req/s | Ratio [95% bounds] | CPU per request | p99 at equal load |
|---|---:|---:|---:|---:|---:|
| plaintext-16 | 76,368 | 118,605 | 1.55x [1.53, 1.57] | 0.64x | 0.90x [0.90, 0.91] |
| plaintext-64 | 73,427 | 126,263 | 1.73x [1.70, 1.76] | 0.58x | 0.86x [0.83, 0.89] |
| plaintext-256 | 71,066 | 120,151 | 1.69x [1.67, 1.70] | 0.59x | 0.75x [0.72, 0.78] |
| json-64 | 71,564 | 122,862 | 1.72x [1.71, 1.74] | 0.58x | 0.88x [0.84, 0.92] |
| async-64 | 73,125 | 126,902 | 1.74x [1.72, 1.75] | 0.58x | 0.86x [0.80, 0.92] |
| churn-64 | 17,356 | 30,287 | 1.75x [1.68, 1.83] | 0.57x | 0.80x [0.78, 0.82] |
| upload-32 | 19,973 | 28,816 | 1.44x [1.43, 1.46] | 0.69x | 0.86x [0.82, 0.91] |
| large-64 | 19,485 | 23,957 | 1.23x [1.22, 1.24] | 0.81x | 0.96x [0.83, 1.10] |
| tls-16 | 57,025 | 81,889 | 1.43x [1.42, 1.45] | 0.70x | 0.91x [0.90, 0.92] |
| tls-64 | 55,040 | 83,757 | 1.52x [1.50, 1.54] | 0.66x | 0.94x [0.92, 0.95] |
| compute-32 | 823 | 828 | 1.01x [1.00, 1.01] | 0.99x | 0.98x [0.97, 0.99] |
| **Geometric mean** | | | **1.51x** | | |

* `tls-large-32` is missing for .NET 10.

## Four processors

.NET 11.0.1, four cores for the server, four for the load generator, three rings (the default there).

| Workload | Commit | Sockets, req/s | io_uring, req/s | Ratio [95% bounds] | CPU per request |
|---|---|---:|---:|---:|---:|
| plaintext-16 | 0047da5 | 326,527 | 273,726 | **0.84x** [0.82, 0.85] | 1.24x |
| tls-16 | 0047da5 | 251,443 | 229,974 | **0.93x** [0.90, 0.96] | 1.08x |
| json-64 | 0047da5 | 337,228 | 424,382 | 1.24x [1.21, 1.27] | 0.78x |
| churn-64 | 0047da5 | 65,137 | 75,679 | 1.16x [1.14, 1.18] | 0.93x |
| plaintext-64 | 655284c | 357,863 | 438,592 | 1.21x [1.15, 1.28] | 0.80x |
| large-64 | 655284c | 81,665 | 83,568 | 1.02x [1.01, 1.04] | 0.94x |
| huge-32 | 655284c | 9,281 | 9,205 | 0.99x [0.96, 1.03] | 1.01x |

* **Few connections:** see [KNOWN-ISSUES](docs/KNOWN-ISSUES.md#performance). With plaintext-16 the 99th percentile at the same rate was still
  16% lower with io_uring; with tls-16 it was 26% higher.
* **Large responses:** at 0047da5, large-64 reached 1.07x and huge-32 0.96x, but large-64 at 70% load stalled for 60-640 ms (sockets at
  most 15 ms). 655284c sent large responses with the kernel's worker threads, without stalls; that was replaced for other reasons by
  ThreadPool threads. The replacement is tested, but **its speed on several processors is not measured yet**.
* **Large responses with TLS** (tls-large-32): 0.91x [0.88, 0.95] with a load generator that was itself at its limit (95% of four cores).
  With eight cores for the load generator both were equal (1.00x), with 8% less CPU for io_uring.
* The load generator was at 80-94% of its four cores with small requests, so it may have held back the faster one.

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
make -j
sudo install -m 0755 wrk /usr/local/bin/wrk2
```

## Run

```bash
dotnet run -c Release -f net11.0 --project benchmarks/Kestrel.Transport.IoUring.Benchmarks -- \
  compare --arms sockets,iouring --pairs 12 --server-cpus 0-3 --client-cpus 8-15 --client-threads 8
```

* An arm is `sockets` or `iouring`, optionally with variants: `iouring+inline+plain+rings4`. The baseline comes first. `iouring@directory`
  runs the server from another build of the benchmarks, to compare two versions of the library.
* One pair is both arms back to back in random order. Every sample gets a fresh server process, pinned before it starts, that
  reports which transport, how many rings and which kernel flags it really uses; a mismatch fails the sample.
* A cell reports the geometric mean of its paired ratios with one-sided 95% bounds: `faster` (lower bound at least 1), `not
  slower` (at least 0.98), `SLOWER` (upper bound below 0.98) or `inconclusive`. `--latency-load 0.7` adds the p99 of both arms at 70% of
  what the slower one reached, with `wrk2`.
* PASS needs every cell to be at least `not slower` and the geometric mean of all cells to be above 1. Any failed sample or request
  error fails its cell. Exit codes: 0 pass, 2 fail, 3 inconclusive. Every sample, failed ones included, is appended to `--output`,
  which comparisons that run at the same time cannot share.
* Warm-up matters: pinned to one CPU, a server needs 20-30 s under load to reach its steady speed, with TLS 30-45 s, because compiling
  competes with serving. Ratios taken before that were misleading. `--warmup` defaults to 30 s, and TLS gets half as much again.
* `client` is the load generator's CPU use. Near 100% it is the bottleneck, and the ratio says little about the server.
* Comparing `sockets` with itself (`--arms sockets,sockets+again`) shows the noise of a machine and how many pairs it needs.
