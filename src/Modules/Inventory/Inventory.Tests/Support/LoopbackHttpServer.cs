using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Inventory.Tests.Support;

/// <summary>
///     A throw-away HTTP/1.1 server on the loopback interface that answers every request with one canned response and counts
///     the connections it accepted. It exists to prove what a real socket does (which address was connected to, whether a
///     redirect was followed), which a fake message handler cannot show.
/// </summary>
internal sealed class LoopbackHttpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private int _connections;

    public LoopbackHttpServer(string statusLine = "200 OK", string? location = null)
    {
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(BuildResponse(statusLine, location)), CancellationToken.None);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Connections accepted so far, whether or not a request followed.</summary>
    public int Connections => Volatile.Read(ref _connections);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            _acceptLoop.Wait(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        catch (AggregateException)
        {
            // The loop ends with the listener; what it threw while stopping is of no interest.
        }

        _listener.Dispose();
        _stop.Dispose();
    }

    private static string BuildResponse(string statusLine, string? location)
    {
        var builder = new StringBuilder($"HTTP/1.1 {statusLine}\r\nContent-Length: 0\r\nConnection: close\r\n");
        if (location is not null)
        {
            builder.Append("Location: ").Append(location).Append("\r\n");
        }

        return builder.Append("\r\n").ToString();
    }

    private async Task AcceptLoopAsync(string response)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                await using var stream = client.GetStream();
                await ReadRequestAsync(stream, _stop.Token);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    ///     Reads the head and, when the request has one, the whole body, so the client is never reset mid-write. A body sent
    ///     without a length (<c>JsonContent</c> is chunked) is read up to its last chunk: closing the socket with that chunk
    ///     still unread makes the operating system reset the connection, and the client then never sees the canned answer.
    /// </summary>
    private static async Task ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var received = new StringBuilder();
        var buffer = new byte[1024];
        var headEnd = -1;
        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return;
            }

            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            headEnd = received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal);
        }

        var head = received.ToString(0, headEnd);
        if (head.Split("\r\n").Any(line => line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
                                           && line.Contains("chunked", StringComparison.OrdinalIgnoreCase)))
        {
            await ReadChunkedBodyAsync(stream, received.ToString(headEnd + 4, received.Length - (headEnd + 4)), cancellationToken);
            return;
        }

        var lengthLine = head.Split("\r\n").FirstOrDefault(
            line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (lengthLine is null || !int.TryParse(lengthLine["Content-Length:".Length..].Trim(), out var length))
        {
            return;
        }

        var missing = length - (received.Length - (headEnd + 4));
        while (missing > 0)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return;
            }

            missing -= read;
        }
    }

    /// <summary>
    ///     Reads chunked framing until the zero-size last chunk and the blank line after it. The stub's callers send no
    ///     trailers, so the body is complete once what was read ends in <c>0\r\n\r\n</c> at the start of a line.
    /// </summary>
    private static async Task ReadChunkedBodyAsync(Stream stream, string alreadyReceived, CancellationToken cancellationToken)
    {
        var body = new StringBuilder(alreadyReceived);
        var buffer = new byte[1024];
        while (!EndsWithLastChunk(body.ToString()))
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return;
            }

            body.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
    }

    private static bool EndsWithLastChunk(string body)
    {
        return body.StartsWith("0\r\n\r\n", StringComparison.Ordinal) || body.EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal);
    }
}
