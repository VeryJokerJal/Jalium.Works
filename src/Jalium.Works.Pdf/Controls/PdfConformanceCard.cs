using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Output;

namespace Jalium.Works.Pdf;

/// <summary>Displays the profile, outcome and failed rules from one local PDF validation.</summary>
public class PdfConformanceCard : Control
{
    static PdfConformanceCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfConformanceCard),
        new FrameworkPropertyMetadata(typeof(PdfConformanceCard)));

    public static readonly DependencyProperty ReportProperty = DependencyProperty.Register(nameof(Report),
        typeof(PdfValidationReport), typeof(PdfConformanceCard), new PropertyMetadata(null, OnReportChanged));
    public static readonly DependencyProperty FileNameProperty = DependencyProperty.Register(nameof(FileName),
        typeof(string), typeof(PdfConformanceCard), new PropertyMetadata("", OnReportChanged));

    public PdfValidationReport? Report { get => (PdfValidationReport?)GetValue(ReportProperty); set => SetValue(ReportProperty, value); }
    public string FileName { get => (string)GetValue(FileNameProperty)!; set => SetValue(FileNameProperty, value); }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReportView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FailureView))]
    public PdfConformanceCard() { }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        BindReport();
    }

    private static void OnReportChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) =>
        ((PdfConformanceCard)owner).BindReport();

    private void BindReport()
    {
        if (GetTemplateChild("PART_ConformanceSurface") is FrameworkElement surface)
            surface.DataContext = Report is { } report ? new ReportView(report, FileName) : null;
    }

    private sealed class ReportView(PdfValidationReport report, string fileName)
    {
        public string FileName => fileName;
        public string Profile => report.Profile == PdfValidationProfile.PdfA2b ? "PDF/A-2b" : "PDF/UA-1";
        public bool IsCompliant => report.IsCompliant;
        public string Status => report.IsCompliant ? "通过验证" : "未通过验证";
        public string Summary => $"{report.PassedRules:N0} 项规则通过 · {report.FailedRules:N0} 项规则失败";
        public string Validator => $"{report.Validator} {report.ValidatorVersion}";
        public Visibility FailuresVisibility => Failures.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        public ImmutableArray<FailureView> Failures { get; } = report.Failures.Select(rule => new FailureView(rule)).ToImmutableArray();
    }

    private sealed class FailureView(PdfValidationFailure rule)
    {
        public string Reference => $"{rule.Specification} § {rule.Clause} · {rule.Test}";
        public string Description => rule.Description;
        public string Count => $"{rule.FailedChecks:N0} 处";
    }
}
