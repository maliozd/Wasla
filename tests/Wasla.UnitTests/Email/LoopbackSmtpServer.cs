using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MimeKit;

namespace Wasla.UnitTests.Email;

/// <summary>
/// A minimal SMTP server on the loopback interface for tests. It speaks plain text (no TLS), takes AUTH PLAIN and AUTH
/// LOGIN without checking the password, and records each message with the login it was sent under. It is not a
/// conforming SMTP server and proves nothing about Google's: what Gmail does with a From address is checked by hand.
/// </summary>
internal sealed class LoopbackSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<ReceivedEmail> _received = new();
    private readonly ConcurrentBag<Task> _sessions = [];
    private readonly Task _acceptLoop;

    public LoopbackSmtpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptAsync();
    }

    public int Port { get; }

    /// <summary>What the server answers once it has a whole message; null closes the connection without an answer.</summary>
    public string? MessageAnswer { get; set; } = "250 2.0.0 Queued";

    public IReadOnlyList<ReceivedEmail> Received => _received.ToArray();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop;
            await Task.WhenAll(_sessions);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _sessions.Add(ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var connection = client;
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };

        string? login = null;
        string? password = null;
        string? mailFrom = null;
        var recipients = new List<string>();

        await writer.WriteLineAsync("220 localhost test SMTP");
        while (await reader.ReadLineAsync(_stop.Token) is { } line)
        {
            var command = line.ToUpperInvariant();
            if (command.StartsWith("EHLO", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("250-localhost");
                await writer.WriteLineAsync("250-AUTH PLAIN LOGIN");
                await writer.WriteLineAsync("250 8BITMIME");
            }
            else if (command.StartsWith("HELO", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("250 localhost");
            }
            else if (command.StartsWith("AUTH PLAIN", StringComparison.Ordinal))
            {
                var initial = line.Length > "AUTH PLAIN".Length ? line["AUTH PLAIN".Length..].Trim() : string.Empty;
                if (initial.Length == 0)
                {
                    await writer.WriteLineAsync("334 ");
                    initial = await reader.ReadLineAsync(_stop.Token) ?? string.Empty;
                }

                var parts = Encoding.UTF8.GetString(Convert.FromBase64String(initial)).Split('\0');
                login = parts[1];
                password = parts[2];
                await writer.WriteLineAsync("235 2.7.0 Accepted");
            }
            else if (command.StartsWith("AUTH LOGIN", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("334 VXNlcm5hbWU6");
                login = Decode(await reader.ReadLineAsync(_stop.Token));
                await writer.WriteLineAsync("334 UGFzc3dvcmQ6");
                password = Decode(await reader.ReadLineAsync(_stop.Token));
                await writer.WriteLineAsync("235 2.7.0 Accepted");
            }
            else if (command.StartsWith("MAIL FROM:", StringComparison.Ordinal))
            {
                mailFrom = Path(line);
                recipients.Clear();
                await writer.WriteLineAsync("250 2.1.0 OK");
            }
            else if (command.StartsWith("RCPT TO:", StringComparison.Ordinal))
            {
                recipients.Add(Path(line));
                await writer.WriteLineAsync("250 2.1.5 OK");
            }
            else if (command == "DATA")
            {
                await writer.WriteLineAsync("354 Go ahead");
                var data = new StringBuilder();
                while (await reader.ReadLineAsync(_stop.Token) is { } dataLine && dataLine != ".")
                    data.Append(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine).Append("\r\n");

                using var content = new MemoryStream(Encoding.UTF8.GetBytes(data.ToString()));
                var message = await MimeMessage.LoadAsync(content);
                _received.Enqueue(new ReceivedEmail(login, password, mailFrom, recipients.ToArray(), message));
                if (MessageAnswer is null)
                    return;
                await writer.WriteLineAsync(MessageAnswer);
            }
            else if (command is "RSET" or "NOOP")
            {
                await writer.WriteLineAsync("250 OK");
            }
            else if (command == "QUIT")
            {
                await writer.WriteLineAsync("221 Bye");
                return;
            }
            else
            {
                await writer.WriteLineAsync("502 5.5.1 Not implemented");
            }
        }
    }

    private static string Decode(string? base64) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(base64 ?? string.Empty));

    private static string Path(string line)
    {
        var start = line.IndexOf('<', StringComparison.Ordinal);
        var end = line.IndexOf('>', StringComparison.Ordinal);
        return start >= 0 && end > start ? line[(start + 1)..end] : string.Empty;
    }
}

/// <summary>One message the loopback server took: the SMTP login, the envelope and the message as sent.</summary>
internal sealed record ReceivedEmail(
    string? Login,
    string? Password,
    string? MailFrom,
    IReadOnlyList<string> Recipients,
    MimeMessage Message);
