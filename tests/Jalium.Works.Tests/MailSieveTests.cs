using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class MailSieveTests
{
    private const string Ok = "OK\r\n";
    private const string Capabilities = "\"SIEVE\" \"fileinto vacation imap4flags\"\r\n" + Ok;
    private static readonly MailAccount Account = new(Guid.NewGuid(), "Local", "local@example.test", "local",
        new("imap.example.test", 993), new("smtp.example.test", 465));
    private static readonly MailRule Away = new(Guid.NewGuid(), "年假", MailRuleScope.Server, new(),
        new(Vacation: "外出中。\n周一回复。"), Account.Id);
    private static readonly MailServerRulePlan Plan = MailSieve.Compile(Account, [Away], 1);
    private static string Name => $"JaliumWorks-{Account.Id:N}";
    private static string State(bool active, string? script = null)
    {
        string source = script ?? Plan.Script;
        return $"\"{Name}\"{(active ? " ACTIVE" : "")}\r\n{Ok}{{{Encoding.UTF8.GetByteCount(source)}}}\r\n{source}\r\n{Ok}";
    }

    [Fact]
    public async Task PublishesOnlyAfterCheckAndVerifiesLiteralWithNonAsciiOctets()
    {
        // CAPABILITY, LISTSCRIPTS, CHECKSCRIPT, LISTSCRIPTS, PUTSCRIPT, inactive inspection, SETACTIVE, active inspection.
        using var wire = new Exchange(Capabilities + Ok + Ok + Ok + Ok + State(false) + Ok + State(true));
        var published = await MailSievePublisher.DeployAsync(wire.Protocol, Plan, null);
        Assert.Equal(Name, published.ActiveScript);
        Assert.Equal(Plan.Digest, published.Digest);
        string literal = "{" + Encoding.UTF8.GetByteCount(Plan.Script) + "+}\r\n" + Plan.Script;
        Assert.Contains("CHECKSCRIPT " + literal + "\r\n", wire.Commands);
        Assert.Contains($"PUTSCRIPT \"{Name}\" {literal}\r\n", wire.Commands);
        Assert.Contains($"GETSCRIPT \"{Name}\"\r\nSETACTIVE \"{Name}\"\r\nLISTSCRIPTS", wire.Commands);

        using var again = new Exchange(Capabilities + State(true) + State(true));
        await MailSievePublisher.DeployAsync(again.Protocol, Plan, published);
        Assert.DoesNotContain("PUTSCRIPT", again.Commands);
        Assert.DoesNotContain("SETACTIVE", again.Commands);

        using var disable = new Exchange(Capabilities + State(true) + Ok + State(false));
        var empty = MailSieve.Compile(Account, [], 2);
        var stopped = await MailSievePublisher.DeployAsync(disable.Protocol, empty, published);
        Assert.Null(stopped.ActiveScript);
        Assert.Equal(Plan.Digest, stopped.Digest);
        Assert.Contains("SETACTIVE \"\"\r\n", disable.Commands);
        Assert.DoesNotContain("DELETESCRIPT", disable.Commands);
    }

    [Theory]
    [InlineData("extension")]
    [InlineData("foreign")]
    [InlineData("changed")]
    [InlineData("race")]
    [InlineData("syntax")]
    [InlineData("warning")]
    public async Task UnsupportedConflictingOrInvalidPlansNeverReachUpload(string scenario)
    {
        string replies = scenario switch
        {
            "extension" => "\"SIEVE\" \"fileinto\"\r\n" + Ok,
            "foreign" => Capabilities + "\"personal\" ACTIVE\r\n" + Ok,
            "changed" => Capabilities + State(true, "keep;\r\n"),
            "race" => Capabilities + Ok + Ok + "\"other\" ACTIVE\r\n" + Ok,
            "syntax" => Capabilities + Ok + "NO \"invalid\"\r\n",
            _ => Capabilities + Ok + "OK (WARNINGS) \"check\"\r\n"
        };
        using var wire = new Exchange(replies);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailSievePublisher.DeployAsync(wire.Protocol, Plan, null));
        Assert.DoesNotContain("PUTSCRIPT", wire.Commands);
        Assert.DoesNotContain("SETACTIVE", wire.Commands);
    }

    [Fact]
    public async Task DoesNotConfirmOnDisconnectOrDifferentServerReadback()
    {
        using var quit = new Exchange(Capabilities + Ok + Ok + Ok + Ok + State(false) + Ok);
        await Assert.ThrowsAsync<EndOfStreamException>(() => MailSievePublisher.DeployAsync(quit.Protocol, Plan, null));
        using var corrupt = new Exchange(Capabilities + Ok + Ok + Ok + Ok + State(false, "other;\r\n"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailSievePublisher.DeployAsync(corrupt.Protocol, Plan, null));
        Assert.DoesNotContain("SETACTIVE", corrupt.Commands);
    }

    [Fact]
    public async Task CredentialsAreNotSentOnMissingStartTlsOrUnsupportedMechanisms()
    {
        using var clear = new Exchange("\"SASL\" \"PLAIN\"\r\n" + Ok);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailSievePublisher.StartTlsAsync(clear.Protocol));
        Assert.Empty(clear.Commands);
        using var upgrade = new Exchange("\"SASL\" \"PLAIN\"\r\n\"STARTTLS\"\r\n" + Ok + Ok);
        await MailSievePublisher.StartTlsAsync(upgrade.Protocol);
        Assert.Equal("STARTTLS\r\n", upgrade.Commands);
        using var different = new Exchange("\"SASL\" \"GSSAPI\"\r\n" + Ok);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailSievePublisher.LoginAsync(different.Protocol, Account, "secret"));
        Assert.Empty(different.Commands);
        using var reject = new Exchange("\"SASL\" \"PLAIN\"\r\n" + Ok + "NO \"secret\"\r\n");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => MailSievePublisher.LoginAsync(reject.Protocol, Account, "secret"));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.StartsWith("AUTHENTICATE \"PLAIN\" ", reject.Commands);
        using var challenge = new Exchange("\"SASL\" \"PLAIN\"\r\n" + Ok + "\"challenge\"\r\n");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => MailSievePublisher.LoginAsync(challenge.Protocol, Account, "secret"));
        Assert.DoesNotContain("secret", refused.ToString());
    }

    [Theory]
    [InlineData("{99887766}\r\n")]
    [InlineData("OK\n")]
    [InlineData("\"not-closed\r\n")]
    [InlineData("{-1}\r\n")]
    [InlineData("\"bad\\escape\"\r\n")]
    public async Task RejectsMalformedOrOversizedResponses(string response)
    {
        using var wire = new Exchange(response);
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Protocol.ReadAsync("读取"));
    }

    private sealed class Exchange(string replies) : Stream
    {
        private readonly MemoryStream _received = new(Encoding.UTF8.GetBytes(replies));
        private readonly MemoryStream _sent = new();
        internal MailSieveProtocol Protocol => new(this, CancellationToken.None);
        internal string Commands => Encoding.UTF8.GetString(_sent.ToArray());
        public override int Read(byte[] buffer, int offset, int count) => _received.Read(buffer, offset, Math.Min(7, count));
        public override void Write(byte[] buffer, int offset, int count) => _sent.Write(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override void Flush() { }
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _received.Dispose(); _sent.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
