using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private sealed record SyncRow(string Title, string Label, string Detail, bool IsConflict);

    private sealed partial class WorkspaceState
    {
        private bool _needsReview;
        private NotesSyncPreview? _sync;
        private NotesRecoveryCopy? _recovery;
        private string _syncSource = "";
        private string _syncIssue = "";
        private byte[]? _outgoing;
        private long _outgoingRevision;
        private bool _package;

        public Visibility FileSyncEntry => Visible(Session?.Path is not null);
        public Visibility FileSyncPanel => Visible(_panel == "Sync");
        public Visibility SyncAlert => Visible(_needsReview);
        public string SyncLabel => _needsReview ? "处理保存冲突" : "检查文件更改";
        public string SyncSource => _syncSource;
        public string SyncTitle => _recovery is not null ? "已保存本机副本" : _outgoing is not null ? "准备保存更改包" : _syncIssue.Length > 0 ? "需要手动核对" :
            _sync is null ? "正在比较版本" : !_sync.HasIncomingChanges ? "磁盘上没有新更改" :
            _sync.ConflictCount > 0 ? $"有 {_sync.ConflictCount} 个页面需要保留两版" :
            _sync.WriteFile ? "可以合并这些更改" : "发现较新的文件版本";
        public string SyncAction => _recovery is not null ? "保留副本并载入原文件" : _outgoing is not null ? "选择保存位置" :
            _sync is { ConflictCount: > 0 } ? "合并并保留两版" :
            _sync?.WriteFile == true ? "合并并保存" : "载入文件版本";
        public Visibility SyncReady => Visible(_sync?.HasIncomingChanges == true || _outgoing is not null || _recovery is not null);
        public Visibility SyncActions => Visible(_outgoing is null && _recovery is null);
        public string CheckAction => _outgoing is null && _recovery is null ? "重新检查" : "返回核对";
        public SyncRow[] SyncRows { get; private set; } = [];
        private int _syncStart;
        public Visibility MoreChanges => Visible((_sync?.Pages.Length ?? 0) > 6);
        public bool HasPrevious => _syncStart > 0;
        public bool HasNext => _syncStart + 6 < (_sync?.Pages.Length ?? 0);
        public string SyncRange => $"{_syncStart + 1} – {_syncStart + SyncRows.Length} / {_sync?.Pages.Length}";
        public string SyncMessage
        {
            get
            {
                if (_recovery is not null)
                    return "本机修改已单独保存。载入后将切回原文件的当前版本，未合并的修改只保留在副本中。关闭面板可继续编辑本机版本。";
                if (_syncIssue.Length > 0) return _syncIssue;
                if (_outgoing is not null) return $"仅包含修改的内容和新增附件，约 {Math.Ceiling(_outgoing.Length / 1024d):N0} KB。更改包是明文文件，请只交给持有相同底稿的可信接收方。";
                if (_sync is null) return "不会自动覆盖本机或文件中的更改。";
                if (!_sync.HasIncomingChanges)
                    return Session?.HasPendingChanges == true ? "本机有修改等待保存。关闭后会继续自动保存。" : "本机和磁盘上的笔记一致。";
                string versions = $"本机版本 {_sync.LocalRevision}，{(_package ? "更改包" : "文件")}版本 {_sync.IncomingRevision}。";
                if (_sync.ConflictCount > 0) return versions + "同一对象的两版内容将分开放置。若一方已删除页面，将另存另一方的编辑。";
                return versions + (_sync.WriteFile ? "确认后将合并改动并写入本地笔记。" : "确认后将载入磁盘上的版本。");
            }
        }

        internal bool NeedsReview
        {
            get => _needsReview;
            set
            {
                if (_needsReview == value) return;
                _needsReview = value;
                Notify(nameof(SyncAlert));
                Notify(nameof(SyncLabel));
            }
        }

        private void ResetSync()
        {
            _sync = null;
            _recovery = null;
            _outgoing = null;
            _package = false;
            _syncSource = _syncIssue = "";
            _syncStart = 0;
            SyncRows = [];
            Notify(nameof(SyncRows));
        }

        private void UpdateSync()
        {
            foreach (string property in new[] { nameof(SyncSource), nameof(SyncTitle), nameof(SyncAction), nameof(SyncReady),
                nameof(SyncActions), nameof(CheckAction), nameof(SyncMessage), nameof(MoreChanges) }) Notify(property);
            ShowRows(0);
        }

        private void ShowRows(int offset)
        {
            if (offset < 0 && !HasPrevious || offset > 0 && !HasNext) return;
            _syncStart += offset;
            if (_sync is { } plan)
            {
                var removed = NotesSdk.TrashedPages(plan.Next);
                var ids = plan.Next.Nodes.Select(node => node.Id).ToHashSet();
                SyncRows = plan.Pages.Skip(_syncStart).Take(6).Select(page =>
                {
                    string label = page.Origin switch
                    {
                        NotesSyncOrigin.Conflict => "保留两版", NotesSyncOrigin.Both => "合并",
                        NotesSyncOrigin.Incoming => _package ? "更改包" : "来自文件", _ => "本机"
                    };
                    string details = page.CopyTitle ?? (!ids.Contains(page.PageId) ? "永久删除" :
                        removed.Contains(page.PageId) ? "移入回收站" : "保留页面内容与历史版本");
                    return new SyncRow(page.Title, label, details, page.Origin == NotesSyncOrigin.Conflict);
                }).ToArray();
            }
            Notify(nameof(SyncRows));
            Notify(nameof(HasPrevious)); Notify(nameof(HasNext)); Notify(nameof(SyncRange));
        }

        private async Task ReviewFileAsync(string? package = null)
        {
            if (Session is not { Path: { } path } session) return;
            _owner._saveDelay?.Cancel();
            var token = _owner._lifetime.Token;
            ResetSync();
            _package = package is not null;
            _syncSource = Path.GetFileName(package ?? path);
            Working = true;
            ProgressText = "正在核对更改…";
            ShowPanel("Sync", _panel == "Sync" ? null : NeedsReview && !Browsing ? "PART_ReviewSave" : "PART_CheckNotes");
            UpdateSync();
            try
            {
                NotesSyncPreview review;
                if (package is not null)
                {
                    await using var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read,
                        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (stream.Length is < 1 or > NotesValidation.MaximumStoreBytes) throw new InvalidDataException("更改包为空或超出容量。");
                    var data = new byte[(int)stream.Length];
                    await stream.ReadExactlyAsync(data, token);
                    review = await session.ReviewChangesAsync(data, token);
                }
                else review = await session.ReviewSyncAsync(token);
                if (_owner._disposed || Session != session) return;
                _sync = review;
                if (package is null) NeedsReview = review.HasIncomingChanges && session.HasPendingChanges;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error))
            {
                if (_owner._disposed || Session != session) return;
                if (package is null && session.HasPendingChanges) NeedsReview = true;
                _syncIssue = error.Message;
            }
            finally
            {
                Working = false;
                if (!_owner._disposed && Session == session)
                {
                    UpdateSync();
                    _owner.FocusLibrary("PART_CloseLibrary");
                }
            }
        }

        private async Task ChooseSourceAsync(bool makePackage)
        {
            if (Window.GetWindow(_owner) is not { } window || Session is not { } session) return;
            var token = _owner._lifetime.Token;
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = makePackage ? "选择接收方持有的较早笔记版本" : "选择要核对的更改包",
                    Filter = makePackage ? "笔记工作区|*.jnotes" : "笔记更改包|*.jnotesdiff"
                };
                if (picker.ShowDialog(window) != true) return;
                if (!makePackage) { await ReviewFileAsync(picker.FileName); return; }
                Working = true;
                ProgressText = "正在生成版本差异…";
                var current = session.Snapshot;
                using var basis = await NotesSdk.OpenAsync(picker.FileName, token);
                byte[] data = await Task.Run(() => NotesSdk.ExportChanges(basis.Snapshot, current), token);
                if (_owner._disposed || Session != session) return;
                ResetSync();
                _outgoingRevision = current.Revision;
                _outgoing = data;
                _syncSource = $"底稿  {Path.GetFileName(picker.FileName)}  ·  {basis.Snapshot.Revision} → {current.Revision}";
                UpdateSync();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error))
            { if (!_owner._disposed && Session == session) PanelError = error.Message; }
            finally { Working = false; }
        }

        private async Task SaveSideFileAsync(bool recovery)
        {
            if (Window.GetWindow(_owner) is not { } window || Session is not { } session) return;
            var token = _owner._lifetime.Token;
            try
            {
                var ext = recovery ? ".jnotes" : ".jnotesdiff";
                var picker = new Microsoft.Win32.SaveFileDialog
                {
                    Title = recovery ? "另存本机笔记副本" : "保存笔记更改包",
                    FileName = (recovery ? "本机笔记副本" : "笔记更改") + ext,
                    Filter = recovery ? "笔记工作区|*.jnotes" : "笔记更改包|*.jnotesdiff", OverwritePrompt = false
                };
                if (picker.ShowDialog(window) != true) return;
                string target = Path.GetFullPath(picker.FileName);
                if (Path.GetExtension(target).Length == 0) target += ext;
                if (!Path.GetExtension(target).Equals(ext, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("请选择扩展名为 " + ext + " 的新文件。");
                Working = true;
                ProgressText = recovery ? "正在保存本机副本…" : "正在写入更改包…";
                if (recovery)
                {
                    var saved = await session.SaveRecoveryCopyAsync(target, token);
                    if (_owner._disposed || Session != session) return;
                    if (NeedsReview)
                    {
                        OfferReload(saved);
                        return;
                    }
                }
                else if (_outgoing is { } data)
                {
                    await AtomicFile.WriteVerifiedAsync(target, data, false, cancellation =>
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (session.Snapshot.Revision != _outgoingRevision)
                            throw new NotesConflictException("生成更改包后笔记已改变。请重新生成。");
                        return Task.CompletedTask;
                    }, token);
                }
                else return;
                if (_owner._disposed || Session != session) return;
                Working = false;
                Dismiss();
                Status = $"已另存 {Path.GetFileName(target)}" + (NeedsReview ? "，原文件中的冲突仍待处理" : "");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error))
            { if (!_owner._disposed && Session == session) PanelError = error.Message; }
            finally { Working = false; }
        }

        internal void OfferReload(NotesRecoveryCopy copy)
        {
            ResetSync();
            _recovery = copy;
            _syncSource = Path.GetFileName(copy.Path);
            UpdateSync();
            _owner.FocusLibrary("PART_CloseLibrary");
        }

        private async Task AcceptFileAsync()
        {
            if (_outgoing is not null) { await SaveSideFileAsync(false); return; }
            if (Session is not { } session) return;
            var token = _owner._lifetime.Token;
            try
            {
                if (_recovery is { } copy)
                {
                    Working = true;
                    ProgressText = "正在核对副本并打开原文件…";
                    var original = await session.ReopenAfterRecoveryAsync(copy, token);
                    if (_owner._disposed || Session != session || session.Snapshot.Revision != copy.Revision)
                    {
                        original.Dispose();
                        if (!_owner._disposed && Session == session) PanelError = "本机笔记已改变，请重新保存副本。";
                        return;
                    }
                    Working = false;
                    Attach(original);
                    Browse(false);
                    _owner.ResetViewport();
                    Status = "已载入原文件，本机修改保存在 " + Path.GetFileName(copy.Path);
                    return;
                }
                if (_sync is not { HasIncomingChanges: true } plan) return;
                Working = true;
                ProgressText = "正在核实版本并更新笔记…";
                var updated = await session.AcceptSyncAsync(plan, token);
                if (_owner._disposed || Session != session) return;
                NeedsReview = false;
                Working = false;
                Dismiss();
                Query = "";
                _pageId ??= FirstPage(updated);
                Refresh(updated, full: true);
                if (plan.Pages.FirstOrDefault(p => p.CopyPageId is not null)?.CopyPageId is { } duplicateId)
                    SelectNode(duplicateId);
                Browse(false);
                _owner.ResetViewport();
                Status = plan.ConflictCount > 0 ? $"已合并并保留 {plan.ConflictCount} 个冲突副本" :
                    plan.WriteFile ? "已合并并保存" : "已载入文件版本";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error))
            {
                if (_owner._disposed || Session != session) return;
                if (error is NotesConflictException)
                {
                    NeedsReview = session.HasPendingChanges;
                    _recovery = null;
                    _sync = null;
                    _syncIssue = error.Message;
                    SyncRows = [];
                    UpdateSync();
                }
                else PanelError = error.Message;
            }
            finally { Working = false; }
        }
    }
}
