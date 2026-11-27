using Jalium.UI;
using MimeKit;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private sealed record RecipientRow(string Name, string Address, string AccessibleName, WorksCommand Choose);

    private sealed partial class MailView
    {
        private enum RecipientField { To, Cc, Bcc }
        private AddressBookSnapshot? _contacts;
        private RecipientField _recipientField;
        private string _contactQuery = "";
        private bool _showRecipients;

        public WorksCommand ToggleRecipientsCommand { get; }
        public WorksCommand RememberSenderCommand { get; }
        public WorksCommand RecipientToCommand { get; }
        public WorksCommand RecipientCcCommand { get; }
        public WorksCommand RecipientBccCommand { get; }
        public RecipientRow[] RecipientRows { get; private set; } = [];
        public Visibility RecipientVisibility => UiState.Visible(_showRecipients && _draft is not null);
        public Visibility RecipientEmpty => UiState.Visible(RecipientRows.Length == 0);
        public bool RecipientToCurrent => _recipientField == RecipientField.To;
        public bool RecipientCcCurrent => _recipientField == RecipientField.Cc;
        public bool RecipientBccCurrent => _recipientField == RecipientField.Bcc;

        public string ContactQuery
        {
            get => _contactQuery;
            set { if (Set(ref _contactQuery, value ?? "")) UpdateRecipients(); }
        }

        private async Task ToggleRecipientsAsync()
        {
            if (_showRecipients) { HideRecipients(); return; }
            var book = await OpenContactsAsync();
            _contacts = await book.SnapshotAsync(Token);
            _showRecipients = true;
            SelectRecipientField(RecipientField.To);
            UpdateRecipients();
            Changed(nameof(RecipientVisibility));
        }

        private void HideRecipients()
        {
            if (!_showRecipients) return;
            _showRecipients = false;
            _contacts = null;
            ContactQuery = "";
            UpdateRecipients();
            Changed(nameof(RecipientVisibility));
        }

        private void SelectRecipientField(RecipientField field)
        {
            _recipientField = field;
            Changed(nameof(RecipientToCurrent), nameof(RecipientCcCurrent), nameof(RecipientBccCurrent));
        }

        private void UpdateRecipients()
        {
            RecipientRows = [];
            if (_contacts is { } contacts)
            {
                try
                {
                    RecipientRows = [.. ContactsSdk.Search(contacts, new(ContactQuery)).SelectMany(match => match.Profile.Emails.Select(channel =>
                    {
                        var profile = match.Profile;
                        return new RecipientRow(profile.Name, channel.Value, $"添加 {profile.Name}，{channel.Value}",
                            new(() => ChooseRecipient(profile.Name, channel.Value)));
                    })).Take(30)];
                }
                catch (InvalidDataException) { }
            }
            Changed(nameof(RecipientRows), nameof(RecipientEmpty));
        }

        private void ChooseRecipient(string name, string address)
        {
            if (_draft is null) return;
            string current = _recipientField switch { RecipientField.Cc => DraftCc, RecipientField.Bcc => DraftBcc, _ => DraftTo };
            var recipients = new InternetAddressList();
            if (!string.IsNullOrWhiteSpace(current) && !InternetAddressList.TryParse(current, out recipients))
            {
                Report("请先修正当前收件地址，再添加联系人。");
                return;
            }
            if (recipients.Mailboxes.Any(value => value.Address.Equals(address, StringComparison.OrdinalIgnoreCase)))
            {
                Report("此邮箱已在当前收件栏中。");
                return;
            }
            recipients.Add(new MailboxAddress(name, address));
            string updated = recipients.ToString(encode: false);
            switch (_recipientField)
            {
                case RecipientField.Cc: DraftCc = updated; break;
                case RecipientField.Bcc: DraftBcc = updated; break;
                default: DraftTo = updated; break;
            }
            Report($"已添加 {name}。");
        }

        private async Task RememberSenderAsync()
        {
            if (_selected?.Message.From.FirstOrDefault() is not { } sender) return;
            var session = await OpenContactsAsync();
            var snapshot = await session.SnapshotAsync(Token);
            if (snapshot.Contacts.Any(contact => contact.Profile.Emails.Any(channel =>
                channel.Value.Equals(sender.Address, StringComparison.OrdinalIgnoreCase))))
            {
                Report("发件人已在个人通讯录中。");
                return;
            }
            string name = MailMime.SafeText(sender.Name, 256, singleLine: true).Trim();
            var contact = new ContactProfile(name.Length > 0 ? name : sender.Address)
            {
                Emails = [new(sender.Address)]
            };
            await session.SaveContactAsync(new(Guid.NewGuid(), 0, contact), snapshot.Revision, Token);
            Report("发件人已保存到个人通讯录。");
        }

        private Task<AddressBookSession> OpenContactsAsync() => ContactsSdk.OpenAsync(_owner.StoragePath
            ?? throw new InvalidOperationException("尚未配置本地通讯录目录。"), Token);
    }
}
