# Does .NET 11 ship io_uring? (No.)

**Short answer:** .NET 11 (checked at the 11.0.1 release) does **not** include or enable io_uring anywhere: not in
`System.Net.Sockets`, not in Kestrel, not behind an opt-in switch. Kestrel's default `SocketTransport` on .NET 11 is
epoll-based, so comparing `Kestrel.Transport.IoUring` with stock .NET 11 compares io_uring with epoll.

Verified on 2026-12-22 against the release tags and with a local runtime test.

## Upstream status

| Item | Status | Source |
|---|---|---|
| io_uring in dotnet/runtime | **0 matches** for `io_uring`, `iouring`, `IORING_` (case-insensitive) in `src/` at tag `v11.0.1` (ee35810) | [`pal_networking.c`](https://github.com/dotnet/runtime/blob/v11.0.1/src/native/libs/System.Native/pal_networking.c) uses epoll |
| io_uring in dotnet/aspnetcore | **0 matches** for the same terms in `src/` at tag `v11.0.1` (eaa350d) | [`Transport.Sockets`](https://github.com/dotnet/aspnetcore/tree/v11.0.1/src/Servers/Kestrel/Transport.Sockets) uses `Socket` |
| "Use io_uring for sockets on Linux" | **Closed, not merged** (2026-04-24) | [dotnet/runtime#124374](https://github.com/dotnet/runtime/pull/124374) |
| "Use io_uring instead of epoll when supported" | Open, milestone **Future** | [dotnet/runtime#753](https://github.com/dotnet/runtime/issues/753) |

The unmerged PR proposed `DOTNET_SYSTEM_NET_SOCKETS_IO_URING=1` and `System.Net.Sockets.UseIoUring`. Those knobs do not
exist in any shipped build; articles that say ".NET 11 uses io_uring" describe that PR.

## Runtime check

.NET 11.0.1, Linux 7.0, the same server started with and without `UseIoUring()`, under a short HTTP load:

| Mode | io_uring fds | epoll fds | `io_uring_setup` | `io_uring_enter` | `epoll_create1` |
|---|---:|---:|---:|---:|---:|
| Stock SocketTransport | **0** | 1 | **0** | **0** | 1 |
| `UseIoUring()` | 1 | 1 | 2 (support probe and the ring) | 6,642 | 1 |

Reproduce:

```bash
ls -l /proc/<pid>/fd | grep -c io_uring
strace -f -qq -e trace=io_uring_setup,io_uring_enter,epoll_create1 -o st.txt dotnet app.dll
```

`IoUringTransportFactory.IsUsingIoUring` reports kernel *capability* only. To see which transport serves a listener, read
`IoUringTransportFactory.Bindings`.
