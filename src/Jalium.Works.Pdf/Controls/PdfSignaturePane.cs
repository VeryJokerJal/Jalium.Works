using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>A template-driven report for PDF signature coverage, integrity, and offline chain status.</summary>
public class PdfSignaturePane : Control
{
    private readonly SignatureTools _tools;

    static PdfSignaturePane() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfSignaturePane), new FrameworkPropertyMetadata(typeof(PdfSignaturePane)));

    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(PdfSignaturePane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object TemplateState => _tools;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SignatureTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SignatureRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SignerRow))]
    public PdfSignaturePane()
    {
        _tools = new SignatureTools(this);
        SetValue(TemplateStatePropertyKey, _tools);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_SignatureSurface") is FrameworkElement surface)
            surface.DataContext = _tools;
    }

    internal event EventHandler? Dismissed;

    internal void ShowStatus(string status) => _tools.SetResult([], status);

    internal void ShowReport(PdfSignatureReport report) =>
        _tools.SetResult(report.Signatures.Select(result => new SignatureRow(result)).ToImmutableArray(),
            report.Signatures.IsEmpty ? "此 PDF 没有可检查的密码学签名。页面上的签章图形不提供签名证明。" : "");

    private sealed class SignatureTools(PdfSignaturePane owner) : Bindable
    {
        private ImmutableArray<SignatureRow> _rows = [];
        private string _status = "";

        public WorksCommand CloseCommand { get; } = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
        public ImmutableArray<SignatureRow> Rows => _rows;
        public string Status => _status;
        public Visibility StatusVisibility => UiState.Visible(_status.Length > 0);
        public Visibility ResultsVisibility => UiState.Visible(!_rows.IsEmpty);

        internal void SetResult(ImmutableArray<SignatureRow> rows, string status)
        {
            if (Set(ref _rows, rows, nameof(Rows))) Notify(nameof(ResultsVisibility));
            if (Set(ref _status, status, nameof(Status))) Notify(nameof(StatusVisibility));
        }
    }

    private sealed class SignatureRow(PdfSignatureResult result)
    {
        public string Field => result.FieldName;
        public string Coverage => result.Coverage switch
        {
            PdfSignatureCoverage.EntireFile => "字节范围覆盖当前文件",
            PdfSignatureCoverage.EarlierRevision => "签名后存在新增内容",
            _ => "无法确认签名覆盖范围"
        };
        public string Integrity => result.Integrity switch
        {
            PdfSignatureIntegrity.Verified => "已校验签名所覆盖内容的完整性",
            PdfSignatureIntegrity.Invalid => "验证失败",
            PdfSignatureIntegrity.Unsupported => "此签名格式无法验证",
            _ => "未完成检查"
        };
        public string Detail => result.Code switch
        {
            "SIGNATURE_BYTE_RANGE_INVALID" => "签名字节范围与签名值所在位置不符。",
            "SIGNATURE_REVISION_INVALID" => "未能确认被签名版本的文件边界。",
            "SIGNATURE_CMS_INVALID" => "签名值、内容摘要或签名者校验失败。",
            "SIGNATURE_CMS_NOT_DETACHED" => "没有可校验的分离式 CMS 签名。",
            "SIGNATURE_SIGNER_CERTIFICATE_MISSING" => "签名中缺少签名者证书。",
            "SIGNATURE_DIGEST_UNSUPPORTED" => "签名使用了此版本不支持的摘要算法。",
            _ => result.SubFilter.TrimStart('/')
        };
        public Visibility DetailVisibility => UiState.Visible(Detail.Length > 0);
        public ImmutableArray<SignerRow> Signers { get; } = result.Signers.Select(certificate => new SignerRow(certificate)).ToImmutableArray();
    }

    private sealed class SignerRow(PdfSignatureSigner certificate)
    {
        public string Subject => certificate.Subject;
        public string Fingerprint => certificate.CertificateSha256;
        public string Chain => certificate.ChainStatus switch
        {
            PdfSignerChainStatus.ValidOffline => "证书链通过本地信任检查",
            PdfSignerChainStatus.Untrusted => "证书链未通过本地信任检查",
            _ => "本地证书链不可用"
        };
    }
}
