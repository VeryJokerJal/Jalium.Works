using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Output;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private PdfReadAccess? _access;
    private PasswordBox? _passwordBox;

    internal long? PreviewSourceRevision { get; init; }
    internal PdfReadAccess? PageRasterAuthorization => _access;
    internal event Action? PageRasterAuthorizationRevoked;

    private bool IsProtected => _tools.PasswordRequired || _access?.Info.IsEncrypted == true;
    private bool MayExtract => _access?.Info.MayExtract == true;

    private void AttachAccess()
    {
        _passwordBox = GetTemplateChild("PART_PdfPassword") as PasswordBox;
        if (_passwordBox is { } box) box.KeyDown += PasswordKey;
        _tools.UnlockCommand.Requery();
    }

    private void DetachAccess()
    {
        if (_passwordBox is { } box)
        {
            box.KeyDown -= PasswordKey;
            box.Password = "";
        }
        _passwordBox = null;
    }

    private void ResetAccess()
    {
        if (_access is { } access)
        {
            _access = null;
            access.Dispose();
            PageRasterAuthorizationRevoked?.Invoke();
        }
        if (_passwordBox is { } box) box.Password = "";
        _tools.ShowSecurity(false, false, "", "");
    }

    private void PasswordKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !_tools.UnlockCommand.CanExecute(null)) return;
        _tools.UnlockCommand.Execute(null);
        e.Handled = true;
    }

    private void Unlock()
    {
        if (_passwordBox is not { } box || _model is not { } model || !_tools.PasswordRequired) return;
        string password = box.Password;
        box.Password = "";
        _ = LoadAsync(model, password.AsMemory());
    }

    private void LockPdf()
    {
        if (_model is not { } model || _access?.Info.IsEncrypted != true) return;
        var view = CaptureViewState();
        ResetDocument();
        _restoredView = view;
        _model = model;
        _tools.ShowSecurity(true, false, "已锁定此 PDF。", "");
        UpdateOrganizer();
        NotifyPage();
        _passwordBox?.Focus();
    }

    private static string PermissionSummary(PdfAccessInfo info)
    {
        if (!info.IsEncrypted) return "";
        string printing = !info.MayPrint ? "禁止打印" : info.MayPrintHighQuality ? "允许打印" : "限低分辨率打印";
        string extraction = info.MayExtract ? "允许复制" : "禁止复制";
        return (info.Role == PdfAccessRole.Owner ? "所有者授权" : "查看授权") + $" · {extraction} · {printing}";
    }

    private sealed partial class ReaderTools
    {
        private bool _passwordRequired, _accessBusy;
        private string _accessError = "", _securityBadge = "";
        public WorksCommand UnlockCommand { get; }
        public WorksCommand LockCommand { get; }
        public Visibility PasswordVisibility => UiState.Visible(_passwordRequired);
        public Visibility SecurityVisibility => UiState.Visible(_securityBadge.Length > 0);
        public Visibility AccessErrorVisibility => UiState.Visible(_accessError.Length > 0);
        public string AccessError => _accessError;
        public string SecurityBadge => _securityBadge;
        internal bool PasswordRequired => _passwordRequired;
        internal bool CanUnlock => _passwordRequired && !_accessBusy && _owner._passwordBox is not null;

        internal void ShowSecurity(bool locked, bool busy, string error, string badge)
        {
            if (Set(ref _passwordRequired, locked, nameof(PasswordRequired))) Notify(nameof(PasswordVisibility));
            _accessBusy = busy;
            if (Set(ref _accessError, error, nameof(AccessError))) Notify(nameof(AccessErrorVisibility));
            if (Set(ref _securityBadge, badge, nameof(SecurityBadge))) Notify(nameof(SecurityVisibility));
            UnlockCommand.Requery();
            LockCommand.Requery();
        }
    }
}
