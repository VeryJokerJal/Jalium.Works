using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Publisher;

public sealed partial class PublisherWorkspace
{
    private sealed partial class View
    {
        private ImmutableArray<PublicationRecord> _records = [];
        public ProofField[] RecordFields { get; private set; } = [];
        public Visibility CheckVisibility => UiState.Visible(RecordFields.Length != 0);
        public string CheckLabel => $"字段核对   ·   {RecordLabel}";

        private void ShowFields()
        {
            RecordFields = [];
            if (IsBatch && Proof is { } proof && _page < proof.Pages.Length && !_records.IsEmpty)
            {
                var row = _records[proof.Pages[_page].RecordNumber - 1];
                RecordFields = [.. _template.Fields.Select(item =>
                {
                    string value = row.Values.GetValueOrDefault(item.Name, "");
                    return new ProofField(item.Name, string.IsNullOrWhiteSpace(value) ? "未填写" : value.ReplaceLineEndings(" "));
                })];
            }
            Notify(nameof(RecordFields)); Notify(nameof(CheckVisibility)); Notify(nameof(CheckLabel));
        }

        private void Refresh(bool debounce = false, PublicationProof? reuse = null)
        {
            if (!_attached || _owner._disposed) return;
            _rendering = true;
            Proof = reuse;
            if (reuse is null) _records = [];
            ShowFields();
            MessageFor("");
            UpdateCommands();
            _ = RenderAsync(Draft, _page, debounce, reuse);
        }

        private async Task RenderAsync(PublicationDraft draft, int page, bool debounce, PublicationProof? reuse)
        {
            using var work = _preview.Begin();
            if (work is null) return;
            try
            {
                if (debounce) await Task.Delay(240, work.Token);
                if (!work.IsCurrent) return;
                var (proof, records) = reuse is null
                    ? await Task.Run(() => draft.Prepare(work.Token), work.Token)
                    : (reuse, _records);
                if (!work.IsCurrent) return;
                page = Math.Min(page, proof.Pages.Length - 1);
                var document = proof.Document;
                double dpi = Math.Clamp(72 * 1260 / Math.Max(document.Width, document.Height), 72, 300);
                using var bytes = new MemoryStream();
                await DocumentOutput.RenderPagePngAsync(new(0, document), bytes, new(page + 1, dpi), work.Token);
                if (!work.IsCurrent || !ReferenceEquals(draft, Draft)) return;
                var pixels = await Task.Run(() => RasterAssetDecoder.Decode(
                    RasterAsset.Read(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)))), work.Token);
                if (!work.IsCurrent || !ReferenceEquals(draft, Draft)) return;
                var image = ScreenImage(pixels);
                _page = page;
                Proof = proof;
                _records = records;
                ShowFields();
                SwapBitmap(image);
                if (!proof.Issues.IsEmpty)
                {
                    if (reuse is null) _issue = Math.Max(0, proof.Issues.IndexOf(
                        proof.Issues.FirstOrDefault(issue => issue.Severity == PublicationSeverity.Error)!));
                    MessageFor(proof.Issues[_issue].Message);
                }
            }
            catch (OperationCanceledException) when (!work.IsCurrent) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!work.IsCurrent) return;
                Proof = null;
                _records = [];
                ShowFields();
                SwapBitmap(null);
                MessageFor(error is InvalidDataException or ArgumentException or InvalidOperationException
                    ? error.Message : "无法生成预览，请检查内容后重试。");
            }
            finally
            {
                if (work.IsCurrent)
                {
                    _rendering = false;
                    UpdateCommands();
                }
            }
        }

        private void SwapBitmap(BitmapImage? image)
        {
            var old = Preview;
            Preview = image;
            Notify(nameof(Preview));
            Fit();
            old?.Dispose();
        }

        private async Task OpenAsync()
        {
            if (!Editable || _owner.OpenDraft is not { } handler) return;
            PublicationDraft? incoming = null;
            bool opened = await WithFileAsync(async token =>
            {
                incoming = await handler(token);
                incoming?.Check();
                return incoming is not null;
            });
            if (opened && incoming is not null && !_owner._disposed) Offer(incoming);
        }

        internal async Task<bool> SaveAsync()
        {
            if (!Editable || _owner.SaveDraft is not { } handler) return false;
            var current = Draft;
            bool saved = await WithFileAsync(token => handler(current, token));
            if (!saved || !ReferenceEquals(current, Draft)) return false;
            Dirty = false;
            Notify(nameof(Status));
            return true;
        }

        private async Task ExportAsync()
        {
            if (CanExport && _owner.ExportPdf is { } handler && Proof is { } proof)
                await WithFileAsync(token => handler(proof, token));
        }

        private async Task<bool> WithFileAsync(Func<CancellationToken, Task<bool>> operation)
        {
            if (_owner._disposed || Busy) return false;
            Busy = true;
            UpdateCommands();
            try { return await operation(_owner._lifetime.Token) && !_owner._disposed; }
            catch (OperationCanceledException) { return false; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!_owner._disposed)
                {
                    if (Migration is null) MessageFor(error.Message);
                    else ReviewMessage(error.Message);
                }
                return false;
            }
            finally
            {
                Busy = false;
                if (!_owner._disposed) UpdateCommands();
            }
        }

        private void CreateEditable()
        {
            if (!CanExport || Proof is not { } proof || _owner.CreateCopy is not { } handler) return;
            try { handler(proof); }
            catch (Exception error) when (error is not OutOfMemoryException) { MessageFor(error.Message); }
        }
    }
}
