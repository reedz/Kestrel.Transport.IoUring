using System.Runtime.InteropServices;
using FluentAssertions;
using FluentAssertions.Execution;
using Kestrel.Transport.IoUring.Transport;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

public class ConnectionSocketCloseTests
{
    [Fact]
    public void Run_WhenWarningLoggersThrow_StillCompletesCleanupAndAggregatesFailures()
    {
        List<string> trace = [];
        int socketClosed = 0;

        var closeAdapter = new RecordingCloseAdapter(
            trace,
            unregisterResult: false,
            closeResult: -1,
            closeErrno: 9,
            unregisterLogException: new InvalidOperationException("simulated unregister logger failure"),
            closeLogException: new InvalidOperationException("simulated close logger failure"));

        AggregateException failure = Assert.Throws<AggregateException>(() =>
            ConnectionSocketClose.Run(fileIndex: 21, socketFd: 122, ref socketClosed, ref closeAdapter));

        using var assertions = new AssertionScope();

        failure.InnerExceptions.Should().HaveCount(2);
        failure.InnerExceptions[0].Message.Should().Be("simulated unregister logger failure");
        failure.InnerExceptions[1].Message.Should().Be("simulated close logger failure");

        trace.Should().Equal(
            [
                "unregister:21",
                "log-unregister:21",
                "shutdown:122",
                "close:122",
                "log-close:122:9",
            ],
            because: "logger failures must not skip the mandatory close cleanup path");
    }

    [Fact]
    public void Run_UnregistersFixedFileAndClosesSocketOnce()
    {
        List<string> trace = [];
        int socketClosed = 0;

        var closeAdapter = new RecordingCloseAdapter(trace);

        ConnectionSocketClose.Run(fileIndex: 9, socketFd: 52, ref socketClosed, ref closeAdapter);

        trace.Should().Equal(
            [
                "unregister:9",
                "close:52",
            ]);
    }

    [Fact]
    public void Run_WhenCalledRepeatedlyAfterSuccessfulCleanup_RemainsIdempotent()
    {
        List<string> trace = [];
        int socketClosed = 0;

        var closeAdapter = new RecordingCloseAdapter(trace);

        ConnectionSocketClose.Run(fileIndex: 11, socketFd: 62, ref socketClosed, ref closeAdapter);
        ConnectionSocketClose.Run(fileIndex: 11, socketFd: 62, ref socketClosed, ref closeAdapter);

        trace.Should().Equal(
            [
                "unregister:11",
                "close:62",
            ],
            because: "the socket-close guard should prevent duplicate unregister or close work after the first successful cleanup pass");
    }

    [Fact]
    public void Run_WhenFileIndexIsNegative_SkipsUnregisterAndClosesSocket()
    {
        List<string> trace = [];
        int socketClosed = 0;

        var closeAdapter = new RecordingCloseAdapter(trace);

        ConnectionSocketClose.Run(fileIndex: -1, socketFd: 72, ref socketClosed, ref closeAdapter);

        trace.Should().Equal(
            [
                "close:72",
            ]);
    }

    [Fact]
    public void Run_WhenUnregisterFixedFileFails_LogsShutsTheSocketDownAndStillClosesIt()
    {
        List<string> trace = [];
        int socketClosed = 0;

        var closeAdapter = new RecordingCloseAdapter(trace, unregisterResult: false);

        ConnectionSocketClose.Run(fileIndex: 13, socketFd: 82, ref socketClosed, ref closeAdapter);

        trace.Should().Equal(
            [
                "unregister:13",
                "log-unregister:13",
                "shutdown:82",
                "close:82",
            ],
            because: "the fixed-file table still references the socket, so only a shutdown ends the connection for the peer");
    }

    [Fact]
    public void Run_WhenCloseSocketFdFails_LogsWarning()
    {
        List<string> trace = [];
        int socketClosed = 0;

        var closeAdapter = new RecordingCloseAdapter(trace, closeResult: -1, closeErrno: 9);

        ConnectionSocketClose.Run(fileIndex: 15, socketFd: 92, ref socketClosed, ref closeAdapter);

        trace.Should().Equal(
            [
                "unregister:15",
                "close:92",
                "log-close:92:9",
            ]);
    }

    private struct RecordingCloseAdapter(
        List<string> trace,
        bool unregisterResult = true,
        int closeResult = 0,
        int closeErrno = 0,
        Exception? unregisterLogException = null,
        Exception? closeLogException = null)
        : ConnectionSocketClose.ICloseAdapter<RecordingCloseAdapter>
    {
        private readonly List<string> _trace = trace;
        private readonly bool _unregisterResult = unregisterResult;
        private readonly int _closeResult = closeResult;
        private readonly int _closeErrno = closeErrno;
        private readonly Exception? _unregisterLogException = unregisterLogException;
        private readonly Exception? _closeLogException = closeLogException;

        public static bool UnregisterFixedFile(ref RecordingCloseAdapter self, int fileIndex)
        {
            self._trace.Add($"unregister:{fileIndex}");
            return self._unregisterResult;
        }

        public static void ShutdownSocket(ref RecordingCloseAdapter self, int socketFd) =>
            self._trace.Add($"shutdown:{socketFd}");

        public static int CloseSocketFd(ref RecordingCloseAdapter self, int socketFd)
        {
            self._trace.Add($"close:{socketFd}");
            if (self._closeResult < 0)
                Marshal.SetLastPInvokeError(self._closeErrno);

            return self._closeResult;
        }

        public static void LogFixedFileUnregisterFailure(ref RecordingCloseAdapter self, int fileIndex)
        {
            self._trace.Add($"log-unregister:{fileIndex}");
            if (self._unregisterLogException is not null)
                throw self._unregisterLogException;
        }

        public static void LogSocketCloseFailure(ref RecordingCloseAdapter self, int socketFd, int errno)
        {
            self._trace.Add($"log-close:{socketFd}:{errno}");
            if (self._closeLogException is not null)
                throw self._closeLogException;
        }
    }
}
