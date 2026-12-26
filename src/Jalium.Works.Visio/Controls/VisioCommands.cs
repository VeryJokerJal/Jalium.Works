using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Visio;

public sealed partial class VisioWorkspace
{
    private sealed partial class View
    {
        internal void Invoke(string action)
        {
            if (Busy || token.IsCancellationRequested) return;
            try
            {
                if (action == "Dismiss") { ResetTool(); return; }
                if (action == "Open") { PickFile("Open"); return; }
                if (!Ready) return;
                switch (action)
                {
                    case "Cancel":
                        if (reviewing) CancelPost(); else ReadInspector();
                        Message = "已取消修改";
                        return;
                    case "Apply":
                        if (reviewing) Post(); else if (CanApply) ApplyInspector();
                        return;
                    case "Post": Post(); return;
                    case "Inspector":
                        if (!Guard()) return;
                        if (reviewing) { OpenReview(false); SetInspector(true); }
                        else SetInspector(!inspector);
                        return;
                    case "Palette":
                        palette = !palette;
                        Changed(nameof(ShowPalette), nameof(Stencil));
                        return;
                    case "ZoomIn": ZoomBy(1.2); return;
                    case "ZoomOut": ZoomBy(1 / 1.2); return;
                    case "Fit": ZoomBy(0); return;
                    case "Grid":
                        ShowGrid = !ShowGrid;
                        Changed(nameof(ShowGrid), nameof(GridVisibility));
                        return;
                }
                if (!Guard()) return;
                switch (action)
                {
                    case "Undo" when CanUndo: Change(() => Session!.UndoAsync(Document.Revision, token), Selected, "已撤销"); break;
                    case "Redo" when CanRedo: Change(() => Session!.RedoAsync(Document.Revision, token), Selected, "已重做"); break;
                    case "Review": OpenReview(!reviewing); break;
                    case "Comment": OpenReview(true); owner.FocusComment(); break;
                    case "Threads": OpenReview(true); break;
                    case "Changes": OpenReview(true, true); break;
                    case "ReviewCopy": PickFile(action); break;
                    case "LoadReview": ChooseReview(); break;
                    case "DiscardPlan": ClearPlan(); ReadReview(); break;
                    case "Positions": TogglePositions(); break;
                    case "Merge": MergeReview(); break;
                    case "Properties": ShowProperties(false); break;
                    case "Data": ShowProperties(true); break;
                    case "NewField": ShowProperties(true, -1); break;
                    case "DeleteField": DeleteField(); break;
                    case "Link": PickTable(false); break;
                    case "RefreshData": PickTable(true); break;
                    case "Bind": BindSource(); break;
                    case "InspectPrior" when PreviousAvailable: importIndex--; PreviewPage(); break;
                    case "InspectNext" when NextAvailable: importIndex++; PreviewPage(); break;
                    case "AcceptImport": AcceptImport(); break;
                    case "SaveImport": SaveImport(false); break;
                    case "Report": SaveImport(true); break;
                    case "Unlink" when Figure is { } node && CurrentField is { Link: not null } field:
                        Commit(() => VisioSdk.UnlinkField(Document, pageId, node.Shape.Id, field.Name),
                            node.Shape.Id, "已解除关联，保留最近一次的值");
                        break;
                    case "Indicator": SetIndicator(); break;
                    case "Invert": Inverse = !Inverse; break;
                    case "ApplyIndicator": ApplyIndicator(false); break;
                    case "ClearIndicator": ApplyIndicator(true); break;
                    case "Delete" when CanDelete:
                        Commit(() => VisioSdk.Remove(Document, pageId, Selected!.Value), null, "已删除，可撤销");
                        break;
                    case "Duplicate" when Figure is { } f:
                        Insert(f.Master, null, f.Shape);
                        break;
                    case "Blank": AddPage("空白绘图", DiagramTemplate.Blank); break;
                    case "Gallery": case "Export": case "Checks":
                        var open = mode != action;
                        ResetTool();
                        if (!open) break;
                        if (action == "Checks") CheckDrawing();
                        if (action == "Gallery") BuildGallery();
                        mode = action;
                        PanelsChanged();
                        owner.FocusPanel(action, true);
                        break;
                    case "Svg": case "Pdf": case "Copy": PickFile(action); break;
                    case "Layout": case "Vertical":
                        var plan = VisioSdk.PlanLayout(Document, pageId, action == "Layout"
                            ? DiagramOrientation.LeftToRight : DiagramOrientation.TopToBottom, token);
                        if (!plan.CanApply) Locate(plan.Issues[0]);
                        else Commit(() => plan.Draft, Selected, "已重新布局，可整体撤销");
                        break;
                    case "Connect":
                        bool begin = !Connecting;
                        ResetTool();
                        Connecting = begin;
                        connectionStart = begin ? Figure?.Shape.Id : null;
                        Notify(nameof(Connecting));
                        Message = !begin ? "已取消连接" : connectionStart is null ? "依次点选起点和终点，按 Esc 取消" : "请选择终点，按 Esc 取消";
                        break;
                    case "NewLayer": NewLayer(); break;
                    case "Bend" when Route is not null:
                        placingBend = true;
                        Message = "请在画布空白处点选折点，按 Esc 取消";
                        break;
                    case "ResetBends" when Route is not null: SetBends([]); break;
                    case "Arrow" when Route is { } r: UpdateEdge(r.Connector with { Arrow = !r.Connector.Arrow }); break;
                    case "Jumps" when Route is { } r: UpdateEdge(r.Connector with { Jump = !r.Connector.Jump }); break;
                    case "From" when Route is { } r: UpdateEdge(r.Connector with { From = Next(r.Connector.From) }); break;
                    case "To" when Route is { } r: UpdateEdge(r.Connector with { To = Next(r.Connector.To) }); break;
                    case "Master" when Figure is { } master: RestoreMaster(master); break;
                    case "SetMaster" when Figure is { } source: TransferMaster(source); break;
                    case "Previous": case "Next": StepSelection(action == "Next" ? 1 : -1); break;
                }
            }
            catch (Exception error) when (Expected(error))
            {
                Message = error.Message;
                if (PanelOpen) InputError = error.Message;
            }
            static DiagramEndpoint Next(DiagramEndpoint end) => end with { Port = (DiagramPort)(((int)end.Port + 1) % 5) };
        }

        private void StepSelection(int direction)
        {
            var all = Nodes.Concat(Lines).ToArray();
            if (all.Length == 0) return;
            int n = Array.FindIndex(all, item => item.Id == Selected);
            Select(all[n == -1 ? direction > 0 ? 0 : all.Length - 1 : (n + direction + all.Length) % all.Length].Id);
            CenterSelection();
        }

        private void CenterSelection()
        {
            if (owner.viewport is not { } scroll || (Figure?.Bounds.Center ?? Route?.LabelPoint) is not { } center) return;
            scroll.ScrollToHorizontalOffset(center.X * zoom + 26 - viewportWidth / 2);
            scroll.ScrollToVerticalOffset(center.Y * zoom + 24 - viewportHeight / 2);
        }

        private void SetInspector(bool value)
        {
            inspector = value;
            Changed(nameof(ShowInspector), nameof(Inspector));
        }

        private void ResetTool()
        {
            connectionStart = null;
            Connecting = placingBend = false;
            string previous = mode;
            mode = "";
            if (previous == "Import") ClearImport();
            if (previous == "Table")
            {
                table = null;
                Matches = Columns = [];
                sourceKey = sourceColumn = destination = search = "";
                Changed(nameof(Matches), nameof(Columns), nameof(Destination), nameof(Filter), nameof(BindStatus), nameof(TableName));
            }
            InputError = "";
            PanelsChanged();
            if (previous.Length > 0) owner.FocusPanel(previous, false);
        }

        private void PanelsChanged() => Changed(nameof(Backdrop), nameof(Gallery), nameof(ExportPanel),
            nameof(Checks), nameof(Connecting), nameof(NoIssues), nameof(Issues), nameof(PanelWidth), nameof(ImportPanel), nameof(TablePanel), nameof(IndicatorPanel));

        private void Locate(DiagramIssue issue)
        {
            ResetTool();
            Select(issue.TargetId);
            CenterSelection();
            Message = issue.Message;
        }

        private void CheckDrawing()
        {
            Issues = VisioSdk.Inspect(Document, pageId, token).Select(issue =>
                new Choice(issue.Message, new(() => Locate(issue)), Detail: NameOf(issue.TargetId))).ToArray();
            Message = Issues.Length == 0 ? "未发现重叠、断连或路径问题" : $"本页发现 {Issues.Length} 个问题，选择一项可定位";
        }

        private string NameOf(Guid id) => Nodes.Concat(Lines).FirstOrDefault(n => n.Id == id)?.Name ?? Page.Name;

        private void Commit(Func<DiagramDocument> draft, Guid? id, string notice, Guid? newPage = null, bool allowDraft = false) =>
            Change(() => Session!.ApplyAsync(draft(), token), id, notice, newPage, allowDraft);

        private async void Change(Func<Task<DiagramDocument>> work, Guid? selected, string notice,
            Guid? newPage = null, bool allowDraft = false)
        {
            if (!Ready || (!allowDraft && !Guard())) return;
            if (Scene is null || Scene.Revision != Document.Revision)
            {
                Message = "当前图示已被其他操作修改，请重新打开。";
                return;
            }
            Busy = true;
            StateChanged();
            try
            {
                var result = await work();
                if (token.IsCancellationRequested || Session?.Current != result) return;
                if (newPage is { } id) pageId = id;
                ResetTool();
                Refresh(selected, Session.FormulaIssues.IsEmpty ? notice : $"{notice} · {Session.FormulaIssues.Length} 个公式保留原值，可通过检查定位");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error))
            {
                Message = error.Message;
                if (PanelOpen) InputError = error.Message;
            }
            finally
            {
                Busy = false;
                if (!token.IsCancellationRequested) StateChanged();
            }
        }

        private void AddPage(string name, DiagramTemplate template)
        {
            if (!Guard()) return;
            try
            {
                string title = UniqueName(name, Document.Pages.Select(p => p.Name));
                var next = VisioSdk.AddPage(Document, title, template);
                Commit(() => next, null, "已添加绘图页", next.Pages[^1].Id);
            }
            catch (Exception error) when (Expected(error)) { Message = error.Message; }
        }

        private static string UniqueName(string name, IEnumerable<string> existing)
        {
            var names = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!names.Contains(name)) return name;
            int i = 2;
            while (names.Contains($"{name} {i}")) i++;
            return $"{name} {i}";
        }

        private bool Writable()
        {
            if (!Guard()) return false;
            if (Page.Layers.Any(layer => layer.Id == layerId && !layer.Locked && layer.Visible)) return true;
            Message = "请选择可见且未锁定的图层。";
            SetInspector(true);
            return false;
        }

        internal void Insert(DiagramMaster master, DiagramPoint? cursor = null, DiagramShape? source = null)
        {
            if (!Writable()) return;
            var id = Guid.NewGuid();
            var node = source is null
                ? new DiagramShape(id, layerId, master.Id, 0, 0, master.Name)
                : source with { Id = id, LayerId = layerId, SheetId = 0 };
            var bounds = VisioSdk.Resolve(node, master).Bounds;
            if (bounds.Width > Page.Width || bounds.Height > Page.Height) { Message = "该形状大于页面。"; return; }
            if (cursor is { } point)
            {
                double x = Snap(point.X - bounds.Width / 2), y = Snap(point.Y - bounds.Height / 2);
                node = node with { X = Math.Clamp(x, 0, Page.Width - bounds.Width), Y = Math.Clamp(y, 0, Page.Height - bounds.Height) };
            }
            else
            {
                var placement = FindSpace(bounds);
                if (placement is null) { Message = "没有足够空白，请直接拖到目标位置。"; return; }
                node = node with { X = placement.Value.X, Y = placement.Value.Y };
            }
            Commit(() => VisioSdk.WithShape(Document, pageId, node), id, source is null ? "已插入形状" : "已复制形状");

            DiagramPoint? FindSpace(DiagramBounds b)
            {
                int checks = 0;
                foreach (double y in Steps(Page.Height - b.Height))
                    foreach (double x in Steps(Page.Width - b.Width))
                    {
                        if (++checks > 4096) return null;
                        var spot = (b with { X = x, Y = y }).Expand(8);
                        if (!Scene!.Figures.Any(item => !item.Shape.IsContainer && item.Bounds.Intersects(spot)))
                            return new(x, y);
                    }
                return null;
            }
            static IEnumerable<double> Steps(double extent)
            {
                for (int position = 32; position <= extent; position += 24) yield return position;
                yield return 0;
            }
        }

        private double Snap(double value) => ShowGrid ? Math.Round(value / 8) * 8 : value;

        internal void Move(Guid id, double x, double y, bool grid)
        {
            if (!Guard()) return;
            Commit(() => VisioSdk.Move(Document, pageId, id, new(x, y), ShowGrid && grid ? 8 : 0), id, "已移动形状，连线已更新");
        }

        private void Connect(Guid start, Guid end)
        {
            if (!Writable()) return;
            var edge = new DiagramConnector(Guid.NewGuid(), layerId, new(start), new(end));
            Commit(() => VisioSdk.WithConnector(Document, pageId, edge), edge.Id, "已连接两个形状");
        }

        private void SetBends(ImmutableArray<DiagramPoint> points)
        {
            if (Route is { } route) UpdateEdge(route.Connector with { Waypoints = points });
        }

        private void UpdateEdge(DiagramConnector edge) =>
            Commit(() => VisioSdk.WithConnector(Document, pageId, edge), edge.Id, "已更新连线");

        private void NewLayer()
        {
            var layer = new DiagramLayer(Guid.NewGuid(), UniqueName("新图层", Page.Layers.Select(l => l.Name)));
            layerId = layer.Id;
            Commit(() => VisioSdk.WithLayer(Document, pageId, layer), null, "已创建并选中新图层");
        }

        private LayerItem Layer(DiagramLayer layer)
        {
            WorksCommand Toggle(DiagramLayer next) => new(() =>
                Commit(() => VisioSdk.WithLayer(Document, pageId, next), Selected, "已更新图层"));
            return new(layer.Name, layerId == layer.Id, layer.Visible ? "\uE7B3" : "\uED1A", layer.Locked ? "\uE72E" : "\uE785",
                layer.Printable ? "\uE749" : "\uE711", (layer.Visible ? "隐藏" : "显示") + layer.Name,
                (layer.Locked ? "解锁" : "锁定") + layer.Name, (layer.Printable ? "停止打印" : "打印") + layer.Name,
                new(() =>
                {
                    if (!Guard()) return;
                    layerId = layer.Id;
                    Layers = Page.Layers.Select(Layer).ToArray();
                    Notify(nameof(Layers));
                    Message = "新形状所在图层 · " + layer.Name;
                }),
                Toggle(layer with { Visible = !layer.Visible }), Toggle(layer with { Locked = !layer.Locked }),
                Toggle(layer with { Printable = !layer.Printable }));
        }

        private async void PickFile(string action)
        {
            if (Busy || Dirty || token.IsCancellationRequested || Window.GetWindow(owner) is not { } window) return;
            try
            {
                ResetTool();
                if (action == "Open")
                {
                    var picker = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = "打开图示",
                        Filter = "图示文件|*.jdiagram;*.vsdx;*.vsdm;*.vsd|Jalium 图示|*.jdiagram|Visio 文件（导入预览）|*.vsdx;*.vsdm;*.vsd"
                    };
                    if (picker.ShowDialog(window) != true) return;
                    if (Path.GetExtension(picker.FileName).Equals(".jdiagram", StringComparison.OrdinalIgnoreCase))
                        await owner.OpenAsync(picker.FileName, token);
                    else
                        await owner.PreviewMigrationAsync(picker.FileName, token);
                    return;
                }
                string extension = action switch { "Svg" => "svg", "Pdf" => "pdf", _ => "jdiagram" };
                string description = action switch
                {
                    "Svg" => "当前页矢量图", "Pdf" => "全部打印页面", "ReviewCopy" => "评审页原件", _ => "可编辑图示"
                };
                string title = string.Concat(Document.Name.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
                var save = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "导出" + description, FileName = (action == "ReviewCopy" ? "图示评审" : title) + "." + extension,
                    Filter = $"{description}|*.{extension}"
                };
                if (save.ShowDialog(window) != true) return;
                string path = Path.GetFullPath(save.FileName);
                if (Path.GetExtension(path) == "") path += "." + extension;
                if (!Path.GetExtension(path).Equals("." + extension, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("文件扩展名与所选格式不一致。");
                if (File.Exists(path)) throw new IOException("请使用新的文件名，以免覆盖现有文件。");
                Busy = true;
                StateChanged();
                Message = "正在导出…";
                switch (action)
                {
                    case "Svg": await VisioSdk.ExportSvgAsync(Document, pageId, path, token: token); break;
                    case "Pdf": await VisioSdk.ExportPdfAsync(Document, path, token: token); break;
                    case "ReviewCopy":
                        await VisioSdk.SaveCopyAsync(VisioSdk.CreateReviewCopy(Document, pageId, token), path, token: token);
                        Message = "已导出评审页。请保留原件，并把另一份副本交给评审人。";
                        return;
                    default: await VisioSdk.SaveCopyAsync(Document, path, token: token); break;
                }
                Message = "已导出 " + Path.GetFileName(path);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error)) { Message = error.Message; }
            finally
            {
                Busy = false;
                if (!token.IsCancellationRequested) StateChanged();
            }
        }
    }
}
