using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

internal sealed class MailLoopbackServer : IAsyncDisposable
{
    internal const string Credential = "works-local-test-only";
    internal const string UserName = "local";
    private const string ImapCapabilities = "IMAP4rev1 AUTH=PLAIN SASL-IR SPECIAL-USE";
    private readonly TcpListener _incoming = new(IPAddress.Loopback, 0);
    private readonly TcpListener _outgoing = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentQueue<Submission> _submissions = new();
    private readonly ConcurrentQueue<SmtpResult> _replies = new();
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly Task _imap;
    private readonly Task _smtp;
    private Inbox _inbox = new(1, 1, []);
    private Submission? _sentReceipt;

    internal MailLoopbackServer()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternativeName = new SubjectAlternativeNameBuilder();
        alternativeName.AddDnsName("localhost");
        request.CertificateExtensions.Add(alternativeName.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var exported = generated.Export(X509ContentType.Pkcs12);
        try { _certificate = X509CertificateLoader.LoadPkcs12(exported, null); }
        finally { CryptographicOperations.ZeroMemory(exported); }
        _incoming.Start();
        _outgoing.Start();
        _imap = ListenAsync(_incoming, ImapAsync);
        _smtp = ListenAsync(_outgoing, SmtpAsync);
    }

    internal Submission[] Submissions => _submissions.ToArray();
    internal string[] Commands => _commands.ToArray();
    internal MailAccount NewAccount(string address = "local@example.test") => new(Guid.NewGuid(), "Loopback", address, UserName,
        new("localhost", ((IPEndPoint)_incoming.LocalEndpoint).Port), new("localhost", ((IPEndPoint)_outgoing.LocalEndpoint).Port));

    internal MailWorkspaceSession Open(string path) => new(path, new MailServerTransport((_, cert, _, _) =>
        cert is not null && cert.GetRawCertData().AsSpan().SequenceEqual(_certificate.RawData)));

    internal void LoadInbox(uint validity, uint nextUid, IEnumerable<InboxMessage> messages) =>
        Volatile.Write(ref _inbox, new Inbox(validity, nextUid, messages.OrderBy(message => message.Uid).ToImmutableArray()));

    internal void RespondToNextSubmission(SmtpResult result) => _replies.Enqueue(result);
    internal void PublishSentReceipt(Submission submission) => Volatile.Write(ref _sentReceipt, submission);

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        try { await Task.WhenAll(_imap, _smtp); }
        finally
        {
            _incoming.Stop();
            _outgoing.Stop();
            _certificate.Dispose();
            _lifetime.Dispose();
        }
    }

    private async Task ListenAsync(TcpListener listener, Func<Stream, CancellationToken, Task> handle)
    {
        var token = _lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                using var tls = new SslStream(client.GetStream());
                try
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, token);
                    await handle(tls, token);
                }
                catch (System.Security.Authentication.AuthenticationException error) { _commands.Enqueue("TLS " + error.GetType().Name); }
                catch (IOException) when (!token.IsCancellationRequested) { }
            }
        }
        catch (Exception error) when (token.IsCancellationRequested && error is OperationCanceledException or SocketException or IOException) { }
    }

    private async Task SmtpAsync(Stream stream, CancellationToken token)
    {
        using var reader = Reader(stream);
        await WriteAsync(stream, "220 localhost ESMTP\r\n", token);
        var envelope = new List<string>();
        string? sender = null;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            string verb = line.Split(' ', 2)[0].ToUpperInvariant();
            _commands.Enqueue("SMTP " + verb);
            string response;
            switch (verb)
            {
                case "EHLO":
                    response = "250-localhost\r\n250 AUTH PLAIN\r\n";
                    break;
                case "AUTH":
                    string encoded = line.Split(' ', 3) is [_, _, var payload] ? payload : "";
                    if (encoded.Length == 0)
                    {
                        await WriteAsync(stream, "334 \r\n", token);
                        encoded = await reader.ReadLineAsync(token) ?? "";
                    }
                    response = Authenticate(encoded) ? "235 2.7.0 authenticated\r\n" : "535 5.7.8 credentials rejected\r\n";
                    break;
                case "MAIL":
                    sender = Address(line);
                    envelope.Clear();
                    response = "250 2.1.0 sender accepted\r\n";
                    break;
                case "RCPT":
                    envelope.Add(Address(line));
                    response = "250 2.1.5 recipient accepted\r\n";
                    break;
                case "DATA":
                    await WriteAsync(stream, "354 Send data\r\n", token);
                    var body = new StringBuilder();
                    while (await reader.ReadLineAsync(token) is { } content && content != ".")
                    {
                        body.Append(content.StartsWith("..", StringComparison.Ordinal) ? content[1..] : content).Append("\r\n");
                        if (body.Length > MailMime.MaximumMessageBytes) throw new InvalidDataException("Test message limit exceeded.");
                    }
                    if (sender is null || envelope.Count == 0) throw new InvalidDataException("Missing SMTP envelope.");
                    var result = _replies.TryDequeue(out var next) ? next : SmtpResult.Accept;
                    _submissions.Enqueue(new(sender, envelope.ToArray(), body.ToString(), result));
                    if (result == SmtpResult.DropAfterData) return;
                    response = result == SmtpResult.RejectTemporarily ? "451 4.3.0 temporary refusal\r\n" : "250 2.0.0 loopback-accepted\r\n";
                    break;
                case "RSET":
                case "NOOP":
                    response = "250 OK\r\n";
                    break;
                case "QUIT":
                    await WriteAsync(stream, "221 Goodbye\r\n", token);
                    return;
                default:
                    throw new InvalidDataException($"Unexpected SMTP command {verb}.");
            }
            await WriteAsync(stream, response, token);
        }
    }

    private async Task ImapAsync(Stream stream, CancellationToken token)
    {
        using var reader = Reader(stream);
        await WriteAsync(stream, $"* OK [CAPABILITY {ImapCapabilities}] localhost ready\r\n", token);
        var inbox = Volatile.Read(ref _inbox);
        Submission? sent = null;
        ImmutableArray<InboxMessage> messages = [];
        while (await reader.ReadLineAsync(token) is { } line)
        {
            var parts = line.Split(' ', 4);
            string tag = parts[0];
            if (parts.Length < 2) throw new InvalidDataException("Missing IMAP command.");
            bool uid = parts[1].Equals("UID", StringComparison.OrdinalIgnoreCase);
            string verb = parts[uid ? 2 : 1].ToUpperInvariant();
            string args = string.Join(' ', parts.Skip(uid ? 3 : 2));
            _commands.Enqueue("IMAP " + (uid ? "UID " : "") + verb);
            string completion = $"{tag} OK {verb} completed\r\n";
            switch (verb)
            {
                case "CAPABILITY":
                    await WriteAsync(stream, $"* CAPABILITY {ImapCapabilities}\r\n", token);
                    break;
                case "AUTHENTICATE":
                    var fields = args.Split(' ', 2);
                    if (fields[0] != "PLAIN") throw new InvalidDataException("Unexpected IMAP authentication mechanism.");
                    string credentials;
                    if (fields.Length == 1)
                    {
                        await WriteAsync(stream, "+ \r\n", token);
                        credentials = await reader.ReadLineAsync(token) ?? "";
                    }
                    else credentials = fields[1];
                    if (!Authenticate(credentials)) completion = $"{tag} NO Authentication failed\r\n";
                    break;
                case "LIST":
                    if (args == "\"\" \"\"") await WriteAsync(stream, "* LIST (\\Noselect) \"/\" \"\"\r\n", token);
                    else if (args.Contains("SPECIAL-USE", StringComparison.OrdinalIgnoreCase) || args.Contains("Sent", StringComparison.OrdinalIgnoreCase))
                        await WriteAsync(stream, "* LIST (\\HasNoChildren \\Sent) \"/\" \"Sent\"\r\n", token);
                    else await WriteAsync(stream, "* LIST (\\HasNoChildren) \"/\" \"INBOX\"\r\n", token);
                    break;
                case "EXAMINE":
                    bool isSent = args.Trim('"').Equals("Sent", StringComparison.OrdinalIgnoreCase);
                    sent = isSent ? Volatile.Read(ref _sentReceipt) : null;
                    messages = isSent ? sent is null ? [] : [new InboxMessage(1, Encoding.UTF8.GetBytes(sent.Eml))] : inbox.Messages;
                    await WriteAsync(stream,
                        $"* FLAGS (\\Seen \\Flagged \\Deleted)\r\n* {messages.Length} EXISTS\r\n* 0 RECENT\r\n" +
                        $"* OK [UIDVALIDITY {(isSent ? 1u : inbox.Validity)}] validity\r\n* OK [UIDNEXT {(isSent ? 2u : inbox.NextUid)}] next\r\n",
                        token);
                    completion = $"{tag} OK [READ-ONLY] EXAMINE completed\r\n";
                    break;
                case "SEARCH":
                    IEnumerable<uint> found = messages.Select(message => message.Uid);
                    if (args.StartsWith("UID ", StringComparison.OrdinalIgnoreCase))
                    {
                        string set = args[4..].Split(' ', 2)[0];
                        found = found.Where(id => Includes(set, id));
                    }
                    else if (args.Contains("Message-ID", StringComparison.OrdinalIgnoreCase) && (sent is null || !args.Contains(sent.MessageId)))
                        found = [];
                    string ids = string.Join(' ', found);
                    await WriteAsync(stream, ids.Length == 0 ? "* SEARCH\r\n" : $"* SEARCH {ids}\r\n", token);
                    break;
                case "FETCH":
                    string selected = args.Split(' ', 2)[0];
                    for (int i = 0; i < messages.Length; i++)
                    {
                        var message = messages[i];
                        if (!Includes(selected, uid ? message.Uid : (uint)i + 1)) continue;
                        string start = $"* {i + 1} FETCH (UID {message.Uid}";
                        if (args.Contains("BODY.PEEK", StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteAsync(stream, $"{start} BODY[]<0> {{{message.Bytes.Length}}}\r\n", token);
                            await stream.WriteAsync(message.Bytes, token);
                            await WriteAsync(stream, ")\r\n", token);
                        }
                        else if (args.Contains("ENVELOPE", StringComparison.OrdinalIgnoreCase) && sent is not null)
                            await WriteAsync(stream, $"{start} ENVELOPE (NIL \"Receipt\" NIL NIL NIL NIL NIL NIL NIL \"{sent.MessageId}\"))\r\n", token);
                        else if (args.Contains("RFC822.SIZE", StringComparison.OrdinalIgnoreCase))
                            await WriteAsync(stream, $"{start} RFC822.SIZE {message.Bytes.Length} FLAGS ({(message.Seen ? "\\Seen" : "")}))\r\n", token);
                        else await WriteAsync(stream, start + ")\r\n", token);
                    }
                    break;
                case "LOGOUT":
                    await WriteAsync(stream, $"* BYE Goodbye\r\n{completion}", token);
                    return;
                default:
                    throw new InvalidDataException($"Unexpected IMAP command {verb}.");
            }
            await WriteAsync(stream, completion, token);
        }
    }

    private static bool Authenticate(string encoded) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).EndsWith($"\0{UserName}\0{Credential}", StringComparison.Ordinal);

    private static string Address(string line) => line[(line.IndexOf('<') + 1)..line.IndexOf('>')];

    private static bool Includes(string sequenceSet, uint id)
    {
        foreach (var item in sequenceSet.Split(','))
        {
            var bounds = item.Split(':', 2);
            if (!uint.TryParse(bounds[0], out uint first)) continue;
            if (bounds.Length == 1 && id == first) return true;
            if (bounds.Length == 2 && uint.TryParse(bounds[1], out uint last) && id >= first && id <= last) return true;
        }
        return false;
    }

    private static StreamReader Reader(Stream stream) => new(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
    private static ValueTask WriteAsync(Stream stream, string value, CancellationToken token) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(value), token);

    internal enum SmtpResult { Accept, RejectTemporarily, DropAfterData }
    internal sealed record InboxMessage(uint Uid, byte[] Bytes, bool Seen = false);
    private sealed record Inbox(uint Validity, uint NextUid, ImmutableArray<InboxMessage> Messages);
    internal sealed record Submission(string Sender, string[] Recipients, string Eml, SmtpResult Result)
    {
        internal string MessageId => Eml.Split("\r\n").First(header => header.StartsWith("Message-Id:", StringComparison.OrdinalIgnoreCase))[11..].Trim();
    }
}
