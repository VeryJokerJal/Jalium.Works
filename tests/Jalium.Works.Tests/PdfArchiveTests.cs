using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public class PdfArchiveTests
{
    private readonly string _candidate = Path.GetFullPath("candidate.pdf");
    private static readonly string Hash = Convert.ToHexString(SHA256.HashData("fixture"u8)).ToLowerInvariant();

    [Fact]
    public async Task BindsConformanceAndSavedReportToExactBytes()
    {
        var report = VeraPdfValidation.ReadReport(Xml(), PdfValidationProfile.PdfA2b, _candidate, 7, Hash, 0);
        Assert.True(report.IsCompliant);
        Assert.Equal("1.30.4", report.ValidatorVersion);
        Assert.Empty(report.Failures);

        var temporary = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(temporary.FullName, "validation.json");
            await report.SaveAsync(path);
            using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            Assert.Equal(Hash, json.RootElement.GetProperty("sha256").GetString());
            Assert.Equal("PdfA2b", json.RootElement.GetProperty("profile").GetString());
            Assert.True(json.RootElement.GetProperty("isCompliant").GetBoolean());
            await Assert.ThrowsAsync<IOException>(() => report.SaveAsync(path));
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public void ARealFailureReturnsRulesAndCheckCounts()
    {
        var report = VeraPdfValidation.ReadReport(Xml(compliant: false), PdfValidationProfile.PdfA2b, _candidate, 7, Hash, 1);
        Assert.False(report.IsCompliant);
        Assert.Equal(3, report.FailedChecks);
        var rule = Assert.Single(report.Failures);
        Assert.Equal("6.2.11.4.1", rule.Clause);
        Assert.Equal(3, rule.FailedChecks);
    }

    [Theory]
    [InlineData("PDF/A-2b validation profile", "PDF/A-1b validation profile")]
    [InlineData("jobEndStatus=\"normal\"", "jobEndStatus=\"exception\"")]
    [InlineData("isCompliant=\"true\"", "isCompliant=\"false\"")]
    [InlineData("candidate.pdf", "different.pdf")]
    [InlineData("size=\"7\"", "size=\"8\"")]
    [InlineData("totalJobs=\"1\"", "totalJobs=\"2\"")]
    [InlineData("failedToParse=\"0\"", "failedToParse=\"1\"")]
    [InlineData("failedRules=\"0\"", "failedRules=\"1\"")]
    [InlineData("passedRules=\"144\"", "passedRules=\"0\"")]
    public void AnIncompleteOrUnrelatedResponseCannotAuthorizePublication(string original, string replacement) =>
        Assert.Throws<InvalidDataException>(() => VeraPdfValidation.ReadReport(Xml().Replace(original, replacement, StringComparison.Ordinal),
            PdfValidationProfile.PdfA2b, _candidate, 7, Hash, 0));

    [Fact]
    public void WrongExitCodeAndDocumentTypeDeclarationRejectAnOtherwisePassingReport()
    {
        Assert.Throws<InvalidDataException>(() => VeraPdfValidation.ReadReport(Xml(), PdfValidationProfile.PdfA2b, _candidate, 7, Hash, 1));
        Assert.Throws<InvalidDataException>(() => VeraPdfValidation.ReadReport("<!DOCTYPE report SYSTEM 'file:///unexpected'>" + Xml(),
            PdfValidationProfile.PdfA2b, _candidate, 7, Hash, 0));
    }

    private string Xml(bool compliant = true)
    {
        string successful = compliant ? "true" : "false";
        int failedRules = compliant ? 0 : 1;
        int failedChecks = compliant ? 0 : 3;
        string rules = compliant ? "" : """
            <rule specification="ISO 19005-2:2011" clause="6.2.11.4.1" testNumber="1" status="failed" failedChecks="3">
              <description>Embed the font program.</description>
            </rule>
            """;
        return $"""
            <report>
              <buildInformation><releaseDetails id="validation-model" version="1.30.4" /></buildInformation>
              <jobs><job>
                <item size="7"><name>{System.Security.SecurityElement.Escape(_candidate)}</name></item>
                <validationReport jobEndStatus="normal" profileName="PDF/A-2b validation profile" isCompliant="{successful}">
                  <details passedRules="144" failedRules="{failedRules}" passedChecks="1000" failedChecks="{failedChecks}">{rules}</details>
                </validationReport>
              </job></jobs>
              <batchSummary totalJobs="1" failedToParse="0" encrypted="0" outOfMemory="0" veraExceptions="0">
                <validationReports compliant="{1 - failedRules}" nonCompliant="{failedRules}" failedJobs="0">1</validationReports>
              </batchSummary>
            </report>
            """;
    }
}
