using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Output;

internal sealed class VeraPdfValidation
{
    private const int ReportLimit = 4 * 1024 * 1024;
    private readonly PdfValidationProfile _profile;
    private readonly string _flavour;
    private readonly string _java;
    private readonly string _jar;
    private readonly TimeSpan _timeout;

    private VeraPdfValidation(PdfValidationProfile profile, string flavour, string java, string jar, TimeSpan timeout) =>
        (_profile, _flavour, _java, _jar, _timeout) = (profile, flavour, java, jar, timeout);

    internal static VeraPdfValidation Prepare(PdfValidationOptions options, PdfValidationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(options);
        var flavour = profile switch
        {
            PdfValidationProfile.PdfA2b => "2b",
            PdfValidationProfile.PdfUa1 => "ua1",
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
        if (string.IsNullOrWhiteSpace(options.VeraPdfJar) || !Path.IsPathFullyQualified(options.VeraPdfJar) ||
            !string.Equals(Path.GetExtension(options.VeraPdfJar), ".jar", StringComparison.OrdinalIgnoreCase) || !File.Exists(options.VeraPdfJar))
            throw new ArgumentException("请选择已安装的 veraPDF 命令行 JAR 文件。", nameof(options));
        var timeout = options.Timeout ?? TimeSpan.FromSeconds(90);
        if (timeout < TimeSpan.FromSeconds(1) || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(options), "验证超时须在 1 秒到 5 分钟之间。");
        return new(profile, flavour, FindJava(options.JavaExecutable), Path.GetFullPath(options.VeraPdfJar), timeout);
    }

    internal static Task<PdfValidationReport> ValidateAsync(ReadOnlyMemory<byte> bytes, PdfValidationProfile profile,
        PdfValidationOptions options, CancellationToken cancellationToken) => Prepare(options, profile).CheckAsync(bytes, cancellationToken);

    internal async Task<PdfValidationReport> CheckAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.IsEmpty)
            throw new ArgumentException("请选择有内容的 PDF 文件。", nameof(bytes));
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes.Span)).ToLowerInvariant();
        var temporary = Directory.CreateTempSubdirectory("jalium-verapdf-");
        try
        {
            string candidate = Path.Combine(temporary.FullName, "candidate.pdf");
            await File.WriteAllBytesAsync(candidate, bytes, cancellationToken).ConfigureAwait(false);
            var (xml, exitCode) = await RunAsync(candidate, cancellationToken).ConfigureAwait(false);
            await using var staged = File.OpenRead(candidate);
            var checkedHash = await SHA256.HashDataAsync(staged, cancellationToken).ConfigureAwait(false);
            if (staged.Length != bytes.Length || !string.Equals(Convert.ToHexString(checkedHash), sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("等待验证期间，临时 PDF 的字节发生了变化。");
            return ReadReport(xml, _profile, candidate, bytes.Length, sha256, exitCode);
        }
        finally
        {
            try { temporary.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<(string Xml, int ExitCode)> RunAsync(string candidate, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(_java)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(candidate)!
        };
        foreach (var argument in new[] { "-Djava.awt.headless=true", "-Dfile.encoding=UTF-8", "-Xmx640m", "-jar", _jar,
            "--format", "xml", "--flavour", _flavour, "--loglevel", "1", "--maxfailuresdisplayed", "1", "--disableerrormessages", candidate })
            startInfo.ArgumentList.Add(argument);
        foreach (string key in new[] { "JDK_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS" })
            startInfo.Environment.Remove(key);
        using var worker = new Process { StartInfo = startInfo };
        try
        {
            if (!worker.Start())
                throw new IOException("无法启动 veraPDF 验证进程。");
        }
        catch (Win32Exception error) { throw new IOException("无法启动 Java 以运行 veraPDF。", error); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var report = ReadOutputAsync(worker.StandardOutput, collect: true, deadline.Token);
        var stderr = ReadOutputAsync(worker.StandardError, collect: false, deadline.Token);
        try
        {
            await Task.WhenAll(worker.WaitForExitAsync(deadline.Token), report, stderr).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return (await report.ConfigureAwait(false), worker.ExitCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("veraPDF 未在配置的时间内完成验证。");
        }
        finally
        {
            if (!worker.HasExited)
            {
                try { worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await worker.WaitForExitAsync(shutdown.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private static async Task<string> ReadOutputAsync(StreamReader stream, bool collect, CancellationToken token)
    {
        var buffer = new char[8 * 1024];
        StringBuilder? text = collect ? new StringBuilder() : null;
        bool exceeded = false;
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (text is null || exceeded) continue;
            exceeded = text.Length + count > ReportLimit;
            if (!exceeded) text.Append(buffer, 0, count);
        }
        if (exceeded) throw new InvalidDataException("veraPDF 验证报告超出资源预算。");
        return text?.ToString() ?? "";
    }

    internal static PdfValidationReport ReadReport(string xml, PdfValidationProfile profile, string candidate,
        long byteLength, string sha256, int exitCode)
    {
        XDocument parsed;
        try
        {
            using var source = new StringReader(xml);
            using var reader = XmlReader.Create(source, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = ReportLimit });
            parsed = XDocument.Load(reader);
        }
        catch (XmlException error) { throw new InvalidDataException("veraPDF 没有返回可读取的验证报告。", error); }

        var root = parsed.Element("report") ?? throw InvalidReport();
        var versions = root.Element("buildInformation")?.Elements("releaseDetails");
        var version = versions?.FirstOrDefault(item => (string?)item.Attribute("id") == "validation-model")?.Attribute("version")?.Value;
        var summary = root.Element("batchSummary");
        var results = summary?.Element("validationReports");
        var jobs = root.Element("jobs")?.Elements("job").ToArray();
        if (string.IsNullOrWhiteSpace(version) || jobs is not { Length: 1 } || Count(summary, "totalJobs") != 1 ||
            Count(summary, "failedToParse") != 0 || Count(summary, "encrypted") != 0 || Count(summary, "outOfMemory") != 0 ||
            Count(summary, "veraExceptions") != 0 || Count(results, "failedJobs") != 0)
            throw InvalidReport();
        var job = jobs[0];
        var item = job.Element("item");
        var itemPath = item?.Element("name")?.Value;
        var validations = job.Elements("validationReport").ToArray();
        if (string.IsNullOrWhiteSpace(itemPath) || !string.Equals(Path.GetFullPath(itemPath), Path.GetFullPath(candidate),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            Count(item, "size") != byteLength || validations.Length != 1)
            throw InvalidReport();
        var result = validations[0];
        var name = profile == PdfValidationProfile.PdfA2b ? "PDF/A-2b validation profile" : "PDF/UA-1 validation profile";
        if (!string.Equals((string?)result.Attribute("profileName"), name, StringComparison.OrdinalIgnoreCase) ||
            (string?)result.Attribute("jobEndStatus") is { } endStatus && endStatus != "normal" ||
            !bool.TryParse((string?)result.Attribute("isCompliant"), out bool compliant) ||
            Count(results, "compliant") != (compliant ? 1 : 0) || Count(results, "nonCompliant") != (compliant ? 0 : 1) ||
            exitCode != (compliant ? 0 : 1))
            throw InvalidReport();

        var details = result.Element("details") ?? throw InvalidReport();
        long passedRules = Count(details, "passedRules"), failedRules = Count(details, "failedRules");
        long passedChecks = Count(details, "passedChecks"), failedChecks = Count(details, "failedChecks");
        var failures = details.Elements("rule").Where(rule => (string?)rule.Attribute("status") == "failed")
            .Select(rule => new PdfValidationFailure(Required(rule, "specification"), Required(rule, "clause"),
                Required(rule, "testNumber"), rule.Element("description")?.Value ?? "", Count(rule, "failedChecks"))).ToImmutableArray();
        if (compliant != (failedRules == 0 && failedChecks == 0) || failedRules != failures.Length ||
            !compliant && (failedRules == 0 || failedChecks == 0) || passedRules == 0 && failedRules == 0)
            throw InvalidReport();
        return new(profile, compliant, sha256, byteLength, "veraPDF", version, passedRules, failedRules, passedChecks, failedChecks, failures);

        static string Required(XElement element, string key) => (string?)element.Attribute(key) is { Length: > 0 } value ? value : throw InvalidReport();
        static long Count(XElement? element, string key) => long.TryParse((string?)element?.Attribute(key), NumberStyles.None,
            CultureInfo.InvariantCulture, out long count) ? count : throw InvalidReport();
        static InvalidDataException InvalidReport() => new("veraPDF 未提供与所选配置和文件一致的完整验证结果。");
    }

    private static string FindJava(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathFullyQualified(configured) && File.Exists(configured)) return Path.GetFullPath(configured);
            throw new ArgumentException("Java 路径须指向现有的可执行文件。", nameof(configured));
        }
        string executable = OperatingSystem.IsWindows() ? "java.exe" : "java";
        var home = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(home) && Path.IsPathFullyQualified(home))
        {
            var candidate = Path.Combine(home, "bin", executable);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException("找不到 Java。请安装 Java 或指定 Java 的绝对路径。");
    }
}
