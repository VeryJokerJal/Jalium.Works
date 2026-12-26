using Jalium.UI;
using Jalium.UI.Controls;
using System.Globalization;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private sealed partial class WorkspaceState
    {
        private async Task SecureAsync()
        {
            if (Session is not { } session || CurrentSection is not { } section ||
                _panel is not ("Protect" or "Unlock" or "Lock" or "Remove")) return;
            string operation = _panel;
            string password = (_owner.GetTemplateChild("PART_SectionPassword") as PasswordBox)?.Password ?? "";
            if (operation == "Protect" && (_owner.GetTemplateChild("PART_PasswordAgain") as PasswordBox)?.Password != password)
            {
                PanelError = "两次密码不同，请重新输入。";
                _owner.ClearCredentials();
                _owner.FocusLibrary("PART_SectionPassword");
                return;
            }
            _owner.ClearCredentials();
            ProgressText = operation == "Unlock" ? "正在解锁分区…" : "正在更新分区保护…";
            Working = true;
            try
            {
                long revision = session.Snapshot.Revision;
                var token = _owner._lifetime.Token;
                var updated = await (operation switch
                {
                    "Protect" => session.ProtectSectionAsync(section.Id, revision, password, token),
                    "Unlock" => session.UnlockSectionAsync(section.Id, revision, password, token),
                    "Lock" => session.LockSectionAsync(section.Id, revision, token),
                    _ => session.RemoveSectionPasswordAsync(section.Id, revision, password, token)
                });
                if (_owner._disposed || Session != session) return;
                Query = Tag = "";
                Recognition = null;
                _pageId = updated.Nodes.FirstOrDefault(n => n.ParentId == section.Id && n.DeletedUtc is null)?.Id;
                _selected = null;
                Refresh(updated, full: true);
                SelectNode(_pageId ?? section.Id);
                _owner.ResetViewport();
                Status = operation switch
                {
                    "Unlock" => "分区已解锁，保存时仍会加密",
                    "Remove" => "已移除分区密码",
                    _ => "分区已锁定"
                };
                Working = false;
                Dismiss();
                Browse(false);
            }
            catch (OperationCanceledException) when (_owner._disposed) { }
            catch (Exception e) when (Expected(e))
            {
                if (!_owner._disposed && Session == session)
                {
                    PanelError = e is UnauthorizedAccessException && operation == "Unlock"
                        ? "无法解锁，请检查分区密码或文件是否完整。" : e.Message;
                    Working = false;
                    _owner.FocusLibrary(operation == "Lock" ? "PART_SectionApply" : "PART_SectionPassword");
                }
            }
            finally { Working = false; }
        }

        private void ReadTimeline(Guid? focus = null)
        {
            if (Session?.Snapshot is not { } snapshot) return;
            var rows = new List<LibraryRow>();
            DetailTitle = Details = "";
            _target = null;
            if (_panel == "History" && _pageId is { } page)
            {
                foreach (var version in NotesSdk.PageVersions(snapshot, page))
                    Row(version.Id, version.Label, version.Title, version.CapturedUtc, () => Preview(version.Objects));
            }
            else if (_panel == "Bin")
            {
                foreach (var node in NotesSdk.RecycleBin(snapshot))
                    Row(node.Id, node.Title, node.Title, node.DeletedUtc!.Value, () =>
                    {
                        int children = NotesSdk.Descendants(snapshot, [node.Id]).Count - 1;
                        return $"{children} 个子页   ·   " + Preview(snapshot.Objects.Where(o => o.PageId == node.Id));
                    });
            }
            Timeline = [.. rows];
            foreach (var name in new[] { nameof(Timeline), nameof(Details), nameof(DetailTitle), nameof(HasTimeline), nameof(EmptyTimeline) })
                Notify(name);

            void Row(Guid id, string name, string title, DateTimeOffset time, Func<string> preview)
            {
                bool selected = focus == id || (focus is null && rows.Count == 0);
                if (selected)
                {
                    _target = id;
                    DetailTitle = title;
                    Details = preview();
                }
                rows.Add(new LibraryRow(name, time.ToLocalTime().ToString("yyyy-MM-dd  HH:mm", CultureInfo.InvariantCulture),
                    new(() => ReadTimeline(id)), selected));
            }
        }

        private static string Preview(IEnumerable<NotesObject> items)
        {
            var cards = items.ToArray();
            var lines = cards.Select(item => item.Content switch
            {
                NotesText text => string.Join(" ", text.Blocks.Take(3).Select(block => block.Text)),
                NotesTable table => $"表格  {table.Rows.Length} 行 × {table.Rows[0].Length} 列",
                NotesInk ink => $"手写  {ink.Strokes.Length} 笔",
                NotesImage image => "图片  " + image.Caption,
                NotesAttachment file => "附件  " + file.Caption,
                _ => ""
            }).Where(line => !string.IsNullOrWhiteSpace(line)).Take(5);
            return $"{cards.Length} 个对象\n\n" + string.Join("\n", lines.Select(line => line.Length < 190 ? line :
                line[..(char.IsHighSurrogate(line[188]) ? 188 : 189)] + "…"));
        }

        private void Restore()
        {
            if (_target is not { } id || _panel is not ("History" or "Bin") || Session is null) return;
            bool trash = _panel == "Bin";
            var edit = trash ? (NotesEdit)new RestoreNotesPage(id) : new RestoreNotesPageVersion(id);
            if (!CollectAndCommit([edit])) { PanelError = Status; return; }
            Dismiss();
            Query = "";
            if (trash) { SelectNode(id); Browse(false); }
            else Refresh(Session.Snapshot, full: true);
            Status = trash ? "页面已恢复" : "已恢复此版本，恢复前的内容仍保存在历史中";
        }

        private void ConfirmRemoval()
        {
            NotesEdit? edit = _panel switch
            {
                "Trash" when _selected?.Node.Kind == NotesNodeKind.Page => new TrashNotesPage(_selected.Node.Id),
                "Purge" when _target.HasValue => new PurgeNotesPage(_target.Value),
                "DeleteVersion" when _target.HasValue => new DeleteNotesPageVersion(_target.Value),
                _ => null
            };
            if (edit is null) return;
            if (!CollectAndCommit([edit])) { PanelError = Status; return; }
            if (_panel == "Trash")
            {
                Dismiss();
                _owner.ResetViewport();
                Status = "已移入回收站，可随时恢复";
            }
            else
            {
                ShowPanel(_panel == "Purge" ? "Bin" : "History");
                ReadTimeline();
            }
        }
    }
}
