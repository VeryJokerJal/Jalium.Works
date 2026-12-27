using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Jalium.UI;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private sealed partial class ProtectionTools
    {
        private string? _personal;
        private string[] _recipients = [];

        public string PersonalLabel => _personal is null ? "PFX 或 P12，包含私钥" : Path.GetFileName(_personal);
        public string RecipientLabel => _recipients.Length == 0 ? "请选择 DER 格式的 CER 或 CRT 文件" :
            $"{_recipients.Length} 张 · " + string.Join("、", _recipients.Select(Path.GetFileName));

        private void PickCertificate(bool personal)
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = personal ? "选择个人证书" : "选择收件人公钥证书",
                Filter = personal ? "个人证书|*.pfx;*.p12" : "公钥证书 (DER)|*.cer;*.crt",
                Multiselect = !personal
            };
            if (dialog.ShowDialog(window) != true || !IsOpen || Busy) return;
            if (personal) SelectPersonal(dialog.FileName);
            else SelectRecipients(dialog.FileNames);
        }

        internal void SelectPersonal(string path)
        {
            if (!IsOpen || Busy) return;
            _personal = path;
            _owner.ClearPassword();
            _notice = "";
            Refresh();
            _owner.FocusMailPart("SmimePassword");
        }

        internal void SelectRecipients(string[] paths)
        {
            if (!IsOpen || Busy || !Encrypting) return;
            _recipients = paths.Length is < 1 or > 64 ? [] : paths.ToArray();
            _notice = _recipients.Length == 0 ? "请为不同的收件人和抄送地址选择 1 至 64 张证书。" : "";
            Refresh();
        }

        private void ForgetFiles()
        {
            _owner.ClearPassword();
            _personal = null;
            _recipients = [];
        }

        private static X509Certificate2 ReadCertificate(string path, char[]? password, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < 1 or > 4 * 1024 * 1024) throw new InvalidDataException("请选择不超过 4 MB 的有效证书文件。");
            var data = new byte[(int)file.Length];
            try
            {
                file.ReadExactly(data);
                token.ThrowIfCancellationRequested();
                if (password is not null)
                    return X509CertificateLoader.LoadPkcs12(data, password, X509KeyStorageFlags.EphemeralKeySet);
                if (data[0] != 0x30 || X509Certificate2.GetCertContentType(data) != X509ContentType.Cert)
                    throw new InvalidDataException("收件人证书需要使用 DER 编码的公钥证书。");
                return X509CertificateLoader.LoadCertificate(data);
            }
            catch (Exception error) when (error is CryptographicException or ArgumentException or NotSupportedException)
            {
                throw new InvalidDataException(password is not null
                    ? "无法打开个人证书。请检查证书文件和密码。" : "无法读取收件人公钥证书。请选择 DER 编码的 CER 或 CRT 文件。");
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }

        private async Task ApplyAsync(CancellationToken token)
        {
            if (_personal is not { } path) return;
            var request = _request;
            var account = SelectedAccount;
            var recipients = _recipients;
            bool encrypt = Encrypting;
            var password = _owner.TakePassword();
            X509Certificate2 personal;
            try { personal = await Task.Run(() => ReadCertificate(path, password, token), token); }
            finally { Array.Clear(password); }

            using (personal)
            {
                token.ThrowIfCancellationRequested();
                if (request is null)
                {
                    await InspectAsync(account, personal, token);
                    return;
                }

                List<X509Certificate2> certificates = [];
                try
                {
                    if (encrypt)
                        await Task.Run(() =>
                        {
                            foreach (string file in recipients) certificates.Add(ReadCertificate(file, null, token));
                        }, token);
                    token.ThrowIfCancellationRequested();
                    var options = new MailSmimeProtection(encrypt ? MailProtection.SignedAndEncrypted : MailProtection.Signed,
                        personal, certificates);
                    await _queue(request, options, token);
                    if (!token.IsCancellationRequested) Leave();
                }
                finally
                {
                    foreach (var certificate in certificates) certificate.Dispose();
                }
            }
        }
    }
}
