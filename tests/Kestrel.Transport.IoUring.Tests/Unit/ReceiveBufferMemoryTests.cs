using System.Diagnostics.Metrics;
using FluentAssertions;
using Kestrel.Transport.IoUring.Diagnostics;
using Kestrel.Transport.IoUring.Transport;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

public class ReceiveBufferMemoryTests
{
    [Fact]
    public void Rings_AddBuffersOnlyWithinTheSharedLimit_AndGiveThemBack()
    {
        if (!Ring.IsSupported || !TestTransport.HasSharedReceiveBuffers) return;

        const int Size = 16 * 1024;
        var memory = new ReceiveBufferMemory(48 * Size);
        using var firstRing = new Ring(8);
        using var secondRing = new Ring(8);
        var first = new ProvidedBufferRing(firstRing.Fd, 0, 64, Size, initialBuffers: 8, memory);
        using (var second = new ProvidedBufferRing(secondRing.Fd, 0, 64, Size, initialBuffers: 8, memory))
        {
            first.Grow().Should().BeTrue();
            first.Grow().Should().BeTrue();
            first.Count.Should().Be(32);
            first.Grow().Should().BeTrue();
            first.Count.Should().Be(40, "64 would be too many");
            second.Grow().Should().BeFalse();
            memory.Used.Should().Be(48 * Size);
        }

        memory.Used.Should().Be(40 * Size);
        first.Dispose();
        memory.Used.Should().Be(0);
    }

    [Theory]
    [InlineData(40, 32)] // as many as fit
    [InlineData(4, 8)] // the least a ring works well with
    public void NewRing_StartsWithFewerBuffers_IfMemoryIsShort(int free, int expected)
    {
        if (!Ring.IsSupported || !TestTransport.HasSharedReceiveBuffers) return;

        const int Size = 16 * 1024;
        var memory = new ReceiveBufferMemory(free * Size);
        using var ring = new Ring(8);
        using (var buffers = new ProvidedBufferRing(ring.Fd, 0, 1024, Size, initialBuffers: 64, memory, minimumBuffers: 8))
        {
            buffers.Count.Should().Be(expected);
            memory.Used.Should().Be(expected * Size);
        }
        memory.Used.Should().Be(0);
    }

    [Fact]
    public void Meter_HasTheInstruments()
    {
        TransportMetrics.Initialize();
        var names = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, self) =>
            {
                if (instrument.Meter.Name == TransportMetrics.MeterName)
                    self.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            value.Should().BeGreaterThanOrEqualTo(0);
            names.Add(instrument.Name);
        });
        listener.Start();

        listener.RecordObservableInstruments();

        names.Should().Contain(["iouring.connections", "iouring.connections.rejected", "iouring.receive.waiting", "iouring.rings.quarantined"]);
    }
}
