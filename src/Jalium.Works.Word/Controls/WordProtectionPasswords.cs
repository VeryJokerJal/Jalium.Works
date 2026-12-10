using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class ProtectionTools : IDisposable
    {
        private readonly LatestUiRequest _passwordRequests = new();
        private PasswordBox? _newPassword, _passwordConfirmation, _unlockPassword;
        private bool _useProtectionPassword, _passwordBusy;
        private string _passwordStatus = "";

        public WorksCommand StopWithPassword { get; }
        public WorksCommand CancelPasswordOperation { get; }

        public int MaximumNewPasswordLength => WordEditingProtectionKey.MaximumNewPasswordLength;
        public int MaximumUnlockPasswordLength => WordEditingProtectionKey.MaximumVerificationPasswordLength;
        public bool UseProtectionPassword
        {
            get => _useProtectionPassword;
            set
            {
                if (value && (!CanAuthorPasswords || !IsConfigurable) || !Set(ref _useProtectionPassword, value)) return;
                ClearPasswordBoxes();
                PasswordStatus = "";
                RequeryPasswords();
                if (value && _newPassword is { } part)
                    _owner.Dispatcher.BeginInvoke(() =>
                    {
                        if (IsOpen && UseProtectionPassword && IsConfigurable && ReferenceEquals(_newPassword, part))
                            part.Focus();
                    });
            }
        }

        public string PasswordStatus
        {
            get => _passwordStatus;
            private set
            {
                if (Set(ref _passwordStatus, value)) Notify(nameof(PasswordStatusVisibility));
            }
        }

        public Visibility PasswordStatusVisibility => UiState.Visible(PasswordStatus.Length != 0);
        public Visibility PasswordOptionVisibility => UiState.Visible(CanAuthorPasswords);
        public Visibility AuthorPasswordVisibility => UiState.Visible(CanAuthorPasswords && UseProtectionPassword);
        public Visibility UnlockPasswordVisibility => UiState.Visible(CanVerifyCurrentPassword && _unlockPassword is not null);
        public Visibility PasswordOperationVisibility => UiState.Visible(_passwordBusy);
        public bool UnlockPasswordEnabled => _owner.CanEdit && !_passwordBusy && CanVerifyCurrentPassword;

        private bool CanAuthorPasswords => _newPassword is not null && _passwordConfirmation is not null;
        private bool CanVerifyCurrentPassword => _settings is { IsActive: true, RequiresNativeUnlock: true, CanVerifyPassword: true };
        private bool CanStartProtection => IsConfigurable && (!UseProtectionPassword ||
            HasSecret(_newPassword) && HasSecret(_passwordConfirmation));

        internal void BindPasswords(PasswordBox? password, PasswordBox? confirmation, PasswordBox? unlock)
        {
            ResetPasswordInput();
            Wire(_newPassword, add: false);
            Wire(_passwordConfirmation, add: false);
            Wire(_unlockPassword, add: false);
            _newPassword = password;
            _passwordConfirmation = confirmation;
            _unlockPassword = unlock;
            ClearPasswordBoxes();
            Wire(_newPassword, add: true);
            Wire(_passwordConfirmation, add: true);
            Wire(_unlockPassword, add: true);
            Requery();

            void Wire(PasswordBox? box, bool add)
            {
                if (box is null) return;
                if (add) box.PasswordChanged += PasswordChanged;
                else box.PasswordChanged -= PasswordChanged;
            }
        }

        public void Dispose()
        {
            BindPasswords(null, null, null);
            _passwordRequests.Dispose();
        }

        private void PasswordChanged(object sender, RoutedEventArgs args)
        {
            Apply.Requery();
            StopWithPassword.Requery();
        }

        private static bool HasSecret(PasswordBox? box)
        {
            using var value = box?.SecurePassword;
            return value is { Length: > 0 };
        }

        private void StartProtection()
        {
            if (!IsConfigurable || !_owner.TryCommitPendingInput() || !IsConfigurable) return;
            var restriction = new TextEditingProtection(DraftMode, RestrictFormatting: Formatting);
            if (!UseProtectionPassword)
            {
                if (_owner.Execute(new SetTextEditingProtection(restriction))) PasswordStatus = "";
                return;
            }

            if (_owner.Session is not { IsReadOnly: false } session ||
                session.Snapshot is not { Document: TextDocument document } snapshot ||
                document.EditingProtection is { IsActive: true }) return;
            if (_newPassword?.Password is not { Length: > 0 } password || password.Length > MaximumNewPasswordLength)
            {
                PasswordStatus = $"请输入密码，长度不得超过 {MaximumNewPasswordLength} 个字符。";
                _newPassword?.Focus();
                return;
            }
            if (!string.Equals(password, _passwordConfirmation?.Password, StringComparison.Ordinal))
            {
                PasswordStatus = "两次输入的密码不一致。";
                _passwordConfirmation?.Clear();
                _passwordConfirmation?.Focus();
                return;
            }

            ClearPasswordBoxes();
            _ = ChangePasswordProtectionAsync(session, snapshot, password, restriction);
        }

        private void StopProtectionWithPassword()
        {
            if (!UnlockPasswordEnabled || !_owner.TryCommitPendingInput() || !UnlockPasswordEnabled ||
                _owner.Session is not { IsReadOnly: false } session ||
                session.Snapshot is not
                    { Document: TextDocument { EditingProtection: { IsActive: true, RequiresNativeUnlock: true, CanVerifyPassword: true } } } snapshot ||
                _unlockPassword?.Password is not { Length: > 0 } password) return;

            ClearPasswordBoxes();
            _ = ChangePasswordProtectionAsync(session, snapshot, password, restriction: null);
        }

        private async Task ChangePasswordProtectionAsync(DocumentSession session, DocumentSnapshot snapshot, string password,
            TextEditingProtection? restriction)
        {
            using var request = _passwordRequests.Begin();
            if (request is null) return;
            bool removing = restriction is null;
            _passwordBusy = true;
            PasswordStatus = removing ? "正在验证密码…" : "正在启用密码保护…";
            Requery();

            string message;
            try
            {
                await Task.Run(() =>
                {
                    var token = request.Token;
                    if (restriction is null)
                        return session.RemoveTextEditingProtection(password, token, snapshot.Revision);

                    var key = WordEditingProtectionKey.Create(password, token);
                    token.ThrowIfCancellationRequested();
                    var edit = new SetTextEditingProtection(restriction with { PasswordKey = key });
                    return session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                }, request.Token).ConfigureAwait(false);
                message = removing ? "已解除编辑限制。" : "已启用密码保护。";
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { return; }
            catch (EditConflictException) { message = "文档已更新，请重试。"; }
            catch (WordEditingPasswordException error) { message = error.Message; }
            catch (UnauthorizedAccessException) { message = "当前文档不允许更改编辑限制。"; }
            catch (ArgumentException) { message = "密码不符合此文档的编辑限制要求。"; }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException) { message = error.Message; }
            finally { password = ""; }

            await UiState.PublishAsync(_owner.Dispatcher, request, () =>
            {
                _passwordBusy = false;
                if (ReferenceEquals(_owner.Session, session) && IsOpen)
                {
                    if (!removing && _settings is { IsActive: true }) UseProtectionPassword = false;
                    PasswordStatus = message;
                    if (removing && CanVerifyCurrentPassword) _unlockPassword?.Focus();
                }
                Requery();
            }).ConfigureAwait(false);
        }

        private void CancelPasswordWork()
        {
            if (!_passwordBusy) return;
            _passwordRequests.Cancel();
            _passwordBusy = false;
            ClearPasswordBoxes();
            PasswordStatus = "已请求取消密码操作。";
            Requery();
        }

        private void ClearPasswordBoxes()
        {
            _newPassword?.Clear();
            _passwordConfirmation?.Clear();
            _unlockPassword?.Clear();
        }

        private void ResetPasswordInput()
        {
            _passwordRequests.Cancel();
            _passwordBusy = false;
            ClearPasswordBoxes();
            UseProtectionPassword = false;
            PasswordStatus = "";
            RequeryPasswords();
        }

        private void RequeryPasswords()
        {
            Notify(nameof(PasswordOptionVisibility));
            Notify(nameof(AuthorPasswordVisibility));
            Notify(nameof(UnlockPasswordVisibility));
            Notify(nameof(UnlockPasswordEnabled));
            Notify(nameof(PasswordOperationVisibility));
            Apply.Requery();
            StopWithPassword.Requery();
            CancelPasswordOperation.Requery();
        }
    }
}
