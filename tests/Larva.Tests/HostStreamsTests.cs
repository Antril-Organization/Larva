using Larva.IR;

namespace Larva.Tests;

/// <summary>The interpreter's handles.</summary>
public sealed class HostStreamsTests
{
    [Fact]
    public void What_was_shut_down_is_forgotten_when_the_handles_start_again()
    {
        var host = new HostStreams(() => TextReader.Null, () => TextWriter.Null, () => TextWriter.Null);
        try
        {
            var (first, _) = Pair(host);
            byte[] bytes = new byte[1];
            Assert.Equal(-2, host.Try(first, 0, bytes));
            host.Option(first, 3, 2);
            Assert.NotEqual(-2, host.Try(first, 0, bytes));
            host.CloseAll();

            var (second, _) = Pair(host);
            Assert.Equal(first, second);
            Assert.Equal(-2, host.Try(second, 0, bytes)); // nothing to read yet, and no wait for it
        }
        finally
        {
            host.CloseAll();
        }
    }

    /// <summary>A connection's two ends.</summary>
    private static (long Client, long Server) Pair(HostStreams host)
    {
        long listener = host.ListenAt("127.0.0.1", 0);
        long client = host.Connect("127.0.0.1", host.Port(listener));
        return (client, host.Accept(listener));
    }
}
