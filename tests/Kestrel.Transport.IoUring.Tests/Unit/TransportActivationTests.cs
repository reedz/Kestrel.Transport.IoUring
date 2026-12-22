using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Kestrel.Transport.IoUring.Native;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

/// <summary>
/// The factory must report which transport actually served a bind, and must be able to refuse a
/// silent fall back to SocketTransport. Benchmarks and test lanes depend on this to avoid certifying
/// io_uring results that were really produced by sockets.
/// </summary>
[Collection(Integration.ProcessWideResourcesCollection.Name)] // compares the process-wide counts of rings and buffers
public class TransportActivationTests
{
    private static IoUringTransportFactory CreateFactory(
        IoUringTransportOptions options,
        Func<bool>? isSupported = null,
        Func<uint, uint, Ring>? createRing = null) =>
        new(
            Options.Create(TestTransport.Apply(options)),
            Options.Create(new SocketTransportOptions()),
            NullLoggerFactory.Instance,
            isSupported,
            createRing);

    private static IPEndPoint LoopbackAnyPort() => new(IPAddress.Loopback, 0);

    [Fact]
    public async Task Bind_WhenTheAddressIsInUse_ThrowsKestrelsAddressInUseException()
    {
        // The io_uring-required factory throws NotSupportedException when the CI fallback lane forces io_uring off.
        if (!Ring.IsSupported) return;

        var factory = CreateFactory(new IoUringTransportOptions { RequireIoUring = true });
        await using var first = await factory.BindAsync(LoopbackAnyPort());
        var taken = (IPEndPoint)first.EndPoint;

        Func<Task> bindAgain = async () => await factory.BindAsync(new IPEndPoint(IPAddress.Loopback, taken.Port));

        // Kestrel's AddressBinder keys off this type; a raw SocketException would escape its handling.
        await bindAgain.Should().ThrowAsync<Microsoft.AspNetCore.Connections.AddressInUseException>();
        factory.Bindings.Should().ContainSingle("the failed bind must not be reported as an active binding");
    }

    [Fact]
    public async Task Bind_WhenIoUringUnavailable_AndRequired_Throws()
    {
        var factory = CreateFactory(
            new IoUringTransportOptions { RequireIoUring = true },
            isSupported: () => false);

        Func<Task> bind = async () => await factory.BindAsync(LoopbackAnyPort());

        await bind.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*RequireIoUring*");
        factory.Bindings.Should().BeEmpty("a refused bind must not be reported as active");
    }

    [Fact]
    public async Task Bind_WhenIoUringUnavailable_NotRequired_FallsBackAndRecordsReason()
    {
        var factory = CreateFactory(new IoUringTransportOptions(), isSupported: () => false);

        await using var listener = await factory.BindAsync(LoopbackAnyPort());

        listener.Should().NotBeOfType<IoUringConnectionListener>();
        listener.Should().NotBeOfType<IoUringMultiListener>();
        var binding = factory.Bindings.Should().ContainSingle().Subject;
        binding.Mode.Should().Be(IoUringBindingMode.SocketFallback);
        binding.RingCount.Should().Be(0);
        binding.FallbackReason.Should().Contain("not supported");
    }

    [Fact]
    public async Task Bind_WhenRingSetupFails_AndRequired_Throws()
    {
        var factory = CreateFactory(
            new IoUringTransportOptions { RequireIoUring = true, ThreadCount = 1 },
            isSupported: () => true,
            createRing: (_, _) => throw new InvalidOperationException("io_uring_setup failed with errno 12"));

        Func<Task> bind = async () => await factory.BindAsync(LoopbackAnyPort());

        var thrown = await bind.Should().ThrowAsync<NotSupportedException>();
        thrown.Which.InnerException.Should().BeOfType<InvalidOperationException>();
        factory.Bindings.Should().BeEmpty();
    }

    [Fact]
    public async Task Bind_WhenRingSetupFails_NotRequired_FallsBackAndRecordsReason()
    {
        var factory = CreateFactory(
            new IoUringTransportOptions { ThreadCount = 1 },
            isSupported: () => true,
            createRing: (_, _) => throw new InvalidOperationException("io_uring_setup failed with errno 12"));

        await using var listener = await factory.BindAsync(LoopbackAnyPort());

        var binding = factory.Bindings.Should().ContainSingle().Subject;
        binding.Mode.Should().Be(IoUringBindingMode.SocketFallback);
        binding.FallbackReason.Should().Contain("errno 12");
    }

    [Fact]
    public async Task Bind_WhenTheRingCannotBeEnabled_FallsBack()
    {
        if (!Ring.IsSupported || TestTransport.RingLane == "plain") return; // nothing to enable without the flags

        var factory = CreateFactory(
            new IoUringTransportOptions { ThreadCount = 1, EnableSingleIssuer = true },
            isSupported: () => true,
            createRing: (entries, flags) =>
            {
                var ring = new Ring(entries, flags);
                // Enabling works once, so the loop's own attempt fails.
                IoUringNative.IoUringRegister(ring.Fd, IoUringConstants.IORING_REGISTER_ENABLE_RINGS, 0, 0);
                return ring;
            });

        await using var listener = await factory.BindAsync(LoopbackAnyPort());

        var binding = factory.Bindings.Should().ContainSingle().Subject;
        binding.Mode.Should().Be(IoUringBindingMode.SocketFallback);
        binding.FallbackReason.Should().Contain("ENABLE_RINGS");
    }

    [Theory]
    [InlineData(IoUringConstants.EPERM)]
    [InlineData(IoUringConstants.EAGAIN)] // for ever
    public async Task Bind_WhenTheHostForbidsEnteringTheRing_FallsBack_AndKeepsNothing(int errno)
    {
        if (!Ring.IsSupported) return;

        var rings = new List<Ring>();
        var factory = CreateFactory(
            new IoUringTransportOptions { ThreadCount = 1 },
            isSupported: () => true,
            createRing: (entries, flags) =>
            {
                rings.Add(new Ring(entries, flags, (_, _, _, _) => Ring.EnterInvocationResult.Failure(errno)));
                return rings[^1];
            });
        long quarantined = IoUringQuarantine.QuarantinedRings, bufferMemory = ReceiveBufferMemory.Shared.Used;

        await using var listener = await factory.BindAsync(LoopbackAnyPort());

        var binding = factory.Bindings.Should().ContainSingle().Subject;
        binding.Mode.Should().Be(IoUringBindingMode.SocketFallback);
        binding.FallbackReason.Should().Contain("io_uring_enter");
        rings.Should().OnlyContain(static ring => ring.IsDisposed, "the kernel never had a request");
        IoUringQuarantine.QuarantinedRings.Should().Be(quarantined);
        ReceiveBufferMemory.Shared.Used.Should().Be(bufferMemory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bind_AsksTheApplicationForItsSocketOnce(bool ringsWork)
    {
        if (!Ring.IsSupported) return;

        int calls = 0;
        var socketOptions = new SocketTransportOptions
        {
            CreateBoundListenSocket = endPoint =>
            {
                calls++;
                return SocketTransportOptions.CreateDefaultBoundListenSocket(endPoint);
            },
        };
        var factory = new IoUringTransportFactory(
            Options.Create(TestTransport.Apply(new IoUringTransportOptions())),
            Options.Create(socketOptions),
            NullLoggerFactory.Instance,
            isSupported: () => true,
            createRing: ringsWork ? null : static (_, _) => throw new InvalidOperationException("injected"));

        await using (await factory.BindAsync(LoopbackAnyPort()))
            calls.Should().Be(1);

        factory.Bindings.Should().ContainSingle().Which.Mode.Should().Be(
            ringsWork ? IoUringBindingMode.IoUring : IoUringBindingMode.SocketFallback);
    }

    [Fact]
    public async Task Bind_WhenARingFailsAfterTheApplicationGaveItsSocket_Fails_BecauseThereMayBeNoOther()
    {
        if (!Ring.IsSupported) return;

        int calls = 0;
        Socket? socket = null;
        var socketOptions = new SocketTransportOptions
        {
            CreateBoundListenSocket = endPoint =>
            {
                calls++;
                return socket = SocketTransportOptions.CreateDefaultBoundListenSocket(endPoint);
            },
        };
        var factory = new IoUringTransportFactory(
            Options.Create(TestTransport.Apply(new IoUringTransportOptions())), Options.Create(socketOptions), NullLoggerFactory.Instance);
        IoUringMultiListener.WorkerCreatedForTests = static _ => throw new InvalidOperationException("injected");
        try
        {
            Func<Task> bind = async () => await factory.BindAsync(LoopbackAnyPort());
            (await bind.Should().ThrowAsync<InvalidOperationException>()).WithMessage("injected");
        }
        finally
        {
            IoUringMultiListener.WorkerCreatedForTests = null;
        }
        calls.Should().Be(1);
        socket!.SafeHandle.IsClosed.Should().BeTrue();
    }

    [Fact]
    public async Task ApplicationsSocket_IsClosed_WhenNoRingIsLeftToServeIt()
    {
        if (!Ring.IsSupported) return;

        var socketOptions = new SocketTransportOptions { CreateBoundListenSocket = static endPoint => SocketTransportOptions.CreateDefaultBoundListenSocket(endPoint) };
        var factory = new IoUringTransportFactory(
            Options.Create(TestTransport.Apply(new IoUringTransportOptions { ThreadCount = 1 })), Options.Create(socketOptions), NullLoggerFactory.Instance);
        await using var listener = (IoUringMultiListener)await factory.BindAsync(LoopbackAnyPort());
        var ring = (IoUringConnectionListener)listener.WorkersForTests[0];

        ring.IoLoopIterationHook = static () => throw new InvalidOperationException("injected");
        ring.WakeIoLoopForTests();

        (await listener.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull();
        await Conformance.TransportHarness.WaitUntilAsync(() =>
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try { client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.EndPoint).Port); return false; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { return true; }
        }, "new clients are refused");
    }

    [Fact]
    public async Task Bind_WhenTheApplicationsSocketCallbackFails_ReportsThat()
    {
        if (!Ring.IsSupported) return;

        int calls = 0;
        var socketOptions = new SocketTransportOptions
        {
            CreateBoundListenSocket = _ => { calls++; throw new InvalidOperationException("mine"); },
        };
        var factory = new IoUringTransportFactory(
            Options.Create(TestTransport.Apply(new IoUringTransportOptions())), Options.Create(socketOptions), NullLoggerFactory.Instance);

        Func<Task> bind = async () => await factory.BindAsync(LoopbackAnyPort());

        (await bind.Should().ThrowAsync<InvalidOperationException>()).WithMessage("mine");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task Bind_UnixDomainSocket_FallsBackEvenWhenRequired()
    {
        string path = Path.Combine(Path.GetTempPath(), $"iouring-activation-{Guid.NewGuid():N}.sock");
        var factory = CreateFactory(new IoUringTransportOptions { RequireIoUring = true });
        try
        {
            await using var listener = await factory.BindAsync(new UnixDomainSocketEndPoint(path));

            var binding = factory.Bindings.Should().ContainSingle().Subject;
            binding.Mode.Should().Be(IoUringBindingMode.SocketFallback);
            binding.FallbackReason.Should().Contain("endpoint");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Bind_RealRing_ReportsIoUringBinding()
    {
        if (!Ring.IsSupported) return;

        var factory = CreateFactory(new IoUringTransportOptions { RequireIoUring = true, RingSize = 64, BufferRingSize = 64 });

        await using var listener = await factory.BindAsync(LoopbackAnyPort());

        var binding = factory.Bindings.Should().ContainSingle().Subject;
        binding.Mode.Should().Be(IoUringBindingMode.IoUring);
        binding.RingCount.Should().Be(
            IoUringTransportOptions.GetAutomaticThreadCount(Environment.ProcessorCount, 16384), "the ring count is automatic by default");
        binding.FallbackReason.Should().BeNull();
        if (TestTransport.RingLane == null && IoUringKernelFeatures.CurrentKernel() >= new Version(6, 1))
            (binding.SetupFlags & IoUringConstants.IORING_SETUP_DEFER_TASKRUN).Should().NotBe(0, "it is on by default where the kernel has it");
        ((IPEndPoint)binding.EndPoint).Port.Should().BeGreaterThan(0, "the bound port must be reported, not the requested port 0");
    }

    [Fact]
    public async Task Bind_RealRings_MultiRing_ReportsRingCount()
    {
        if (!Ring.IsSupported) return;

        var factory = CreateFactory(new IoUringTransportOptions
        {
            RequireIoUring = true,
            ThreadCount = 2,
            RingSize = 64,
            BufferRingSize = 64,
        });

        await using var listener = await factory.BindAsync(LoopbackAnyPort());

        var binding = factory.Bindings.Should().ContainSingle().Subject;
        binding.Mode.Should().Be(IoUringBindingMode.IoUring);
        binding.RingCount.Should().Be(2);
    }

    [Fact]
    public void IsUsingIoUring_ReportsCapability_NotActivation()
    {
        // Documented contract: this is the host capability probe only. Activation is in Bindings.
        IoUringTransportFactory.IsUsingIoUring.Should().Be(Ring.IsSupported);
    }
}
