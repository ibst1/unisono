using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Unisono.App;

/// <summary>
/// The sync engines' calls about open Word, Excel and PowerPoint documents (<see cref="IOpenDocuments"/>), and comparing
/// two versions in Word or PowerPoint. They run on the AutoSave thread (an STA thread of Unisono's own, as Office's
/// objects want), queued and taken between rounds. Office is reached through its windows, as for AutoSave; nothing here
/// saves or closes a document with changes nobody saved, and a change that does not go through leaves the document as
/// it was saved (closed without saving and opened again).
/// </summary>
sealed partial class OfficeAutoSave
{
    private readonly ConcurrentQueue<Action<bool>> _jobs = new();
    private readonly AutoResetEvent _jobSignal = new(false);

    private void RunJobs()
    {
        while (_jobs.TryDequeue(out var job))
        {
            try { job(true); }
            finally { LetGoOfOffice(); }
        }
    }

    /// <summary>Runs <paramref name="work"/> on the Office thread; <paramref name="whenStopped"/> when Unisono is closing.</summary>
    private Task<T> OnOfficeThread<T>(Func<T> work, T whenStopped, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Enqueue(run =>
        {
            if (!run) { tcs.TrySetResult(whenStopped); return; }
            if (ct.IsCancellationRequested) { tcs.TrySetCanceled(ct); return; }
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        _jobSignal.Set();
        // Closing: nobody takes the queue any more.
        if (_stop.WaitOne(0) && !_thread.IsAlive)
            while (_jobs.TryDequeue(out var job)) job(false);
        return tcs.Task;
    }

    /// <summary>A busy Office (a dialog open, a cell being edited) refuses calls: then it is "not now".</summary>
    private OpenDocResult Guarded(string path, Func<OpenDocResult> work)
    {
        try { return work(); }
        catch (COMException ex)
        {
            _log.Debug($"open document {path}: Office did not answer ({ex.Message})");
            return OpenDocResult.Later($"Office did not answer ({ex.Message})");
        }
    }

    // ------------------------------------------------------------ IOpenDocuments

    public Task<OpenDocResult> ReplaceAsync(string path, Func<bool> swap, CancellationToken ct) =>
        OnOfficeThread(() => Guarded(path, () =>
        {
            if (FindOpen(path) is not { } f) return OpenDocResult.NotOpen;
            try
            {
                if (Busy(f.Kind, f.App, f.Doc, path) is { } why) return OpenDocResult.Later(why);
                if (!IsSaved(f.Kind, f.Doc)) return OpenDocResult.Later("it has unsaved changes");
                var result = Reopen(f.Kind, f.App, f.Doc, path, swap);
                if (result.State == OpenDocState.Done) _log.Info($"opened again with the new version from the other side: {path}");
                return result;
            }
            finally { Release(f.Doc); Release(f.App); }
        }), OpenDocResult.NotOpen, ct);

    public Task<OpenDocResult> SaveAsync(string path, CancellationToken ct) =>
        OnOfficeThread(() => Guarded(path, () =>
        {
            if (FindOpen(path) is not { } f) return OpenDocResult.NotOpen;
            try
            {
                if (IsReadOnly(f.Kind, f.Doc)) return OpenDocResult.Failed("it is open read-only");
                if (IsSaved(f.Kind, f.Doc)) return OpenDocResult.Done;
                if (f.Kind == Kind.Excel && !(bool)((dynamic)f.App).Ready) return OpenDocResult.Later("Excel is busy");
                if (f.Kind == Kind.Word) { if (!SaveWord(f.App, f.Doc, path)) return OpenDocResult.Later("Word asks before saving a document with comments"); }
                else ((dynamic)f.Doc).Save();
                return IsSaved(f.Kind, f.Doc) ? OpenDocResult.Done : OpenDocResult.Later("it was not saved");
            }
            finally { Release(f.Doc); Release(f.App); }
        }), OpenDocResult.NotOpen, ct);

    public Task<OpenDocResult> ApplyAsync(string path, OfficePlan plan, string otherVersion, string md5, CancellationToken ct) =>
        OnOfficeThread(() => Guarded(path, () =>
        {
            if (FindOpen(path) is not { } f) return OpenDocResult.NotOpen;
            try { return Apply(f.Kind, f.App, f.Doc, path, plan, otherVersion, md5); }
            finally { Release(f.Doc); Release(f.App); }
        }), OpenDocResult.NotOpen, ct);

    private OpenDocResult Apply(Kind kind, object app, object doc, string path, OfficePlan plan, string other, string md5)
    {
        var expected = plan.Kind switch { OfficeKind.Word => Kind.Word, OfficeKind.Excel => Kind.Excel, _ => Kind.PowerPoint };
        if (kind != expected) return OpenDocResult.Failed($"it is open in {kind}, not {expected}");
        if (Busy(kind, app, doc, path) is { } busy) return OpenDocResult.Later(busy);
        if (IsReadOnly(kind, doc)) return OpenDocResult.Failed("it is open read-only");
        if (!IsSaved(kind, doc)) return OpenDocResult.Later("it has unsaved changes");
        if (!string.Equals(PathUtil.Md5Of(path), md5, StringComparison.OrdinalIgnoreCase)) return OpenDocResult.Later("it was saved again meanwhile");

        // Everything is checked before anything is changed.
        List<(int Word, string Text)>? paragraphs = null;
        var problem = kind switch
        {
            Kind.Word => CheckWord(doc, plan, out paragraphs),
            Kind.Excel => CheckCells(doc, plan),
            _ => CheckSlides(doc, plan),
        };
        if (problem != null) return OpenDocResult.Failed(problem);

        string? wrong;
        try
        {
            switch (kind)
            {
                case Kind.Word: ApplyWord(app, doc, plan, paragraphs!); break;
                case Kind.Excel: ApplyCells(doc, plan); break;
                default: ApplySlides(doc, plan, other); break;
            }
            wrong = kind switch
            {
                Kind.Word => WordResultProblem(doc, plan),
                Kind.PowerPoint => (int)((dynamic)doc).Slides.Count == plan.SlidesAfter ? null : "the slides did not come out as expected",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or ArgumentException)
        {
            wrong = ex.Message;
        }
        if (wrong != null)
        {
            // Back to the saved file: closed without saving, opened again.
            Reopen(kind, app, doc, path, () => true);
            return OpenDocResult.Failed($"{wrong}; the document was opened again as it was saved");
        }

        if (kind == Kind.Word) { if (!SaveWord(app, doc, path)) return OpenDocResult.Later("the changes are in the document, but Word asks before saving it (comments)"); }
        else ((dynamic)doc).Save();
        if (!IsSaved(kind, doc)) return OpenDocResult.Later("the changes are in the document, but it was not saved yet");
        _log.Info($"the other side's changes ({plan}) were made in the open document: {path}");
        return OpenDocResult.Done;
    }

    // ------------------------------------------------------------ Word

    private const int WdWithInTable = 12;

    /// <summary>The body's paragraphs outside tables (their number among all paragraphs, from 1, and their text).</summary>
    private static List<(int Word, string Text)> BodyParagraphs(dynamic doc)
    {
        var list = new List<(int, string)>();
        dynamic paras = doc.Paragraphs;
        dynamic? p = paras.First;
        var i = 1;
        while (p != null)
        {
            dynamic r = p.Range;
            if (!(bool)r.Information(WdWithInTable)) list.Add((i, ParaText(r)));
            Release(r);
            dynamic? next = p.Next();
            Release(p);
            p = next;
            i++;
        }
        Release(paras);
        return list;
    }

    private static string ParaText(dynamic range)
    {
        string t = range.Text ?? "";
        return t.EndsWith('\r') ? t[..^1] : t;
    }

    private static string? CheckWord(dynamic doc, OfficePlan plan, out List<(int Word, string Text)> paragraphs)
    {
        paragraphs = BodyParagraphs(doc);
        if (paragraphs.Count != plan.WordParagraphs)
            return $"the open document has {paragraphs.Count} paragraphs outside tables where the saved file has {plan.WordParagraphs} (content controls or the like)";
        foreach (var op in plan.Word)
            if (op.Para >= paragraphs.Count || paragraphs[op.Para].Text != op.Expect
                || op.Template >= 0 && op.Template >= paragraphs.Count)
                return $"paragraph {op.Para + 1} is not what the saved file has";
        return null;
    }

    private static void ApplyWord(dynamic app, dynamic doc, OfficePlan plan, List<(int Word, string Text)> paragraphs)
    {
        dynamic? undo = null;
        try { undo = app.UndoRecord; undo.StartCustomRecord("Changes from the other computer (Unisono)"); } catch (COMException) { undo = null; }
        try
        {
            var done = new List<WordOp>();
            dynamic At(int para) => doc.Paragraphs[paragraphs[para].Word + OfficeMerge.Shift(para, done)].Range;
            foreach (var op in plan.Word)
            {
                switch (op.Kind)
                {
                    case WordOpKind.SetText:
                    {
                        dynamic r = At(op.Para);
                        dynamic text = doc.Range(r.Start, r.End - 1);
                        text.Text = op.Text;
                        break;
                    }
                    case WordOpKind.InsertBefore:
                    {
                        // A copy of the template paragraph (its formatting, its paragraph mark) before the target, then its text.
                        dynamic target = At(op.Para);
                        dynamic template = At(op.Template);
                        int pos = target.Start;
                        int length = template.End - template.Start;
                        dynamic at = doc.Range(pos, pos);
                        at.FormattedText = template.FormattedText;
                        dynamic text = doc.Range(pos, pos + length - 1);
                        text.Text = op.Text;
                        break;
                    }
                    case WordOpKind.AppendAfter:
                    {
                        // A paragraph break and the text at the end of the paragraph: formatted as it is.
                        dynamic r = At(op.Para);
                        int pos = r.End - 1;
                        doc.Range(pos, pos).InsertAfter("\r" + op.Text);
                        break;
                    }
                    case WordOpKind.Delete:
                        At(op.Para).Delete();
                        break;
                }
                done.Add(op);
            }
        }
        finally
        {
            if (undo != null) try { undo.EndCustomRecord(); } catch (COMException) { }
        }
    }

    private static string? WordResultProblem(dynamic doc, OfficePlan plan)
    {
        var now = BodyParagraphs(doc);
        if (now.Count != plan.WordResult.Count) return "the paragraphs did not come out as expected";
        for (var i = 0; i < now.Count; i++)
            if (plan.WordResult[i] is { } want && now[i].Text != want) return $"paragraph {i + 1} did not come out as expected";
        return null;
    }

    // ------------------------------------------------------------ Excel

    private static string? CheckCells(dynamic workbook, OfficePlan plan)
    {
        foreach (var sheet in plan.Cells.Select(c => c.Sheet).Distinct())
        {
            dynamic? ws = null;
            try { ws = workbook.Worksheets[sheet]; }
            catch (COMException) { return $"the open workbook has no sheet '{sheet}'"; }
            if ((bool)ws.ProtectContents) return $"the sheet '{sheet}' is protected";
            Release(ws);
        }
        return null;
    }

    private static void ApplyCells(dynamic workbook, OfficePlan plan)
    {
        foreach (var c in plan.Cells)
        {
            dynamic ws = workbook.Worksheets[c.Sheet];
            dynamic range = ws.Range[c.Cell];
            if (c.Formula == null) range.ClearContents();
            else range.Formula = c.Formula;
        }
    }

    // ------------------------------------------------------------ PowerPoint

    private static string? CheckSlides(dynamic presentation, OfficePlan plan)
    {
        dynamic slides = presentation.Slides;
        foreach (var id in plan.Slides.Select(s => s.Kind == SlideOpKind.Insert ? s.AfterId : s.SlideId).Where(id => id != 0).Distinct())
        {
            try { Release(slides.FindBySlideID(id)); }
            catch (COMException) { return "a slide the changes refer to is not in the open presentation"; }
        }
        return null;
    }

    private static void ApplySlides(dynamic presentation, OfficePlan plan, string other)
    {
        dynamic slides = presentation.Slides;
        // New slides first (the slides they follow keep their ids), then the replacements, then what goes.
        foreach (var s in plan.Slides.Where(s => s.Kind == SlideOpKind.Insert))
        {
            int after = s.AfterId == 0 ? 0 : (int)slides.FindBySlideID(s.AfterId).SlideIndex;
            slides.InsertFromFile(other, after + s.Offset, s.RemoteIndex, s.RemoteIndex);
        }
        foreach (var s in plan.Slides.Where(s => s.Kind == SlideOpKind.Replace))
        {
            dynamic old = slides.FindBySlideID(s.SlideId);
            int index = old.SlideIndex;
            slides.InsertFromFile(other, index, s.RemoteIndex, s.RemoteIndex);
            old.Delete();
        }
        foreach (var s in plan.Slides.Where(s => s.Kind == SlideOpKind.Delete))
            slides.FindBySlideID(s.SlideId).Delete();
    }

    // ------------------------------------------------------------ closing and opening again

    private sealed class View
    {
        public int Start = -1, End = -1;
        public double Scroll = -1;
        public string? Sheet, Cell;
        public int ScrollRow, ScrollColumn;
        public int Slide;
    }

    /// <summary>
    /// Closes the document without saving, runs <paramref name="swap"/> (the file may be replaced then) and opens it again
    /// where it was. While it is closed, a hidden blank document keeps the program from quitting when it was the only one.
    /// </summary>
    private OpenDocResult Reopen(Kind kind, object app, object doc, string path, Func<bool> swap)
    {
        var view = CaptureView(kind, app, doc, path);
        var keeper = KeepOpen(kind, app);
        var swapped = false;
        string? why = null;
        try
        {
            CloseWithoutSaving(kind, doc);
            try { swapped = swap(); if (!swapped) why = "the file changed here meanwhile"; }
            catch (Exception ex) { why = ex.Message; }
            object? again = null;
            try
            {
                again = Open(kind, app, path);
                RestoreView(kind, app, again, view);
            }
            catch (COMException ex)
            {
                _log.Warn($"could not open {path} again: {ex.Message}");
                return swapped ? new OpenDocResult(OpenDocState.Done, $"it could not be opened again ({ex.Message}); open it yourself") : OpenDocResult.Failed($"it could not be opened again ({ex.Message})");
            }
            finally { Release(again); }
        }
        finally { CloseKeeper(kind, keeper); }
        return swapped ? OpenDocResult.Done : OpenDocResult.Later(why ?? "it was not replaced");
    }

    private static void CloseWithoutSaving(Kind kind, dynamic doc)
    {
        switch (kind)
        {
            case Kind.Word: doc.Close(0); break;               // wdDoNotSaveChanges
            case Kind.Excel: doc.Close(false); break;
            default: doc.Saved = -1; doc.Close(); break;       // PowerPoint asks unless it thinks there is nothing to save
        }
    }

    private static object Open(Kind kind, dynamic app, string path) => kind switch
    {
        Kind.Word => app.Documents.Open(path, false, false, false),   // FileName, ConfirmConversions, ReadOnly, AddToRecentFiles
        Kind.Excel => app.Workbooks.Open(path, 0),                    // UpdateLinks: no
        _ => app.Presentations.Open(path),
    };

    private static object? KeepOpen(Kind kind, dynamic app)
    {
        try
        {
            return kind switch
            {
                Kind.Word when (int)app.Documents.Count == 1 => app.Documents.Add(Type.Missing, false, 0, false), // Visible: false
                Kind.Excel when (int)app.Workbooks.Count == 1 => app.Workbooks.Add(),
                Kind.PowerPoint when (int)app.Presentations.Count == 1 => app.Presentations.Add(0),                // WithWindow: false
                _ => null,
            };
        }
        catch (COMException) { return null; }
    }

    private static void CloseKeeper(Kind kind, object? keeper)
    {
        if (keeper == null) return;
        try { CloseWithoutSaving(kind, keeper); }
        catch (COMException) { }
        finally { Release(keeper); }
    }

    private static View CaptureView(Kind kind, dynamic app, dynamic doc, string path)
    {
        var v = new View();
        try
        {
            switch (kind)
            {
                case Kind.Word:
                    dynamic w = doc.ActiveWindow;
                    v.Start = w.Selection.Start;
                    v.End = w.Selection.End;
                    v.Scroll = w.VerticalPercentScrolled;
                    break;
                case Kind.Excel:
                    v.Sheet = doc.ActiveSheet.Name;
                    if (string.Equals((string)app.ActiveWorkbook.FullName, path, StringComparison.OrdinalIgnoreCase))
                    {
                        v.Cell = app.ActiveCell.Address;
                        v.ScrollRow = app.ActiveWindow.ScrollRow;
                        v.ScrollColumn = app.ActiveWindow.ScrollColumn;
                    }
                    break;
                default:
                    if ((int)doc.Windows.Count > 0) v.Slide = doc.Windows[1].View.Slide.SlideIndex;
                    break;
            }
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        return v;
    }

    private static void RestoreView(Kind kind, dynamic app, dynamic doc, View v)
    {
        try
        {
            switch (kind)
            {
                case Kind.Word when v.Start >= 0:
                    int end = doc.Content.End;
                    dynamic w = doc.ActiveWindow;
                    w.Selection.SetRange(Math.Min(v.Start, end - 1), Math.Min(v.End, end - 1));
                    if (v.Scroll >= 0) w.VerticalPercentScrolled = v.Scroll;
                    break;
                case Kind.Excel when v.Sheet != null:
                    doc.Worksheets[v.Sheet].Activate();
                    if (v.Cell != null)
                    {
                        app.ActiveSheet.Range[v.Cell].Select();
                        app.ActiveWindow.ScrollRow = Math.Max(1, v.ScrollRow);
                        app.ActiveWindow.ScrollColumn = Math.Max(1, v.ScrollColumn);
                    }
                    break;
                case Kind.PowerPoint when v.Slide > 0:
                    int count = doc.Slides.Count;
                    if (count > 0 && (int)doc.Windows.Count > 0) doc.Windows[1].View.GotoSlide(Math.Min(v.Slide, count));
                    break;
            }
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
    }

    // ------------------------------------------------------------ finding the document

    private (Kind Kind, object App, object Doc)? FindOpen(string path)
    {
        (Kind, object, object)? found = null;
        foreach (var (kind, app) in RunningApps())
        {
            if (found != null) { Release(app); continue; }
            object? list = null;
            try
            {
                list = kind switch { Kind.Word => ((dynamic)app).Documents, Kind.Excel => ((dynamic)app).Workbooks, _ => ((dynamic)app).Presentations };
                int count = ((dynamic)list).Count;
                for (var i = 1; i <= count && found == null; i++)
                {
                    object doc = ((dynamic)list)[i];
                    if (SamePath((string)((dynamic)doc).FullName, path)) found = (kind, app, doc);
                    else Release(doc);
                }
            }
            catch (COMException) { }
            finally
            {
                Release(list);
                if (found == null) Release(app);
            }
        }
        return found;
    }

    private static bool SamePath(string a, string b)
    {
        if (a.Length < 3 || a[1] != ':' && !a.StartsWith(@"\\", StringComparison.Ordinal)) return false; // not saved, or a web address
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    private static bool IsSaved(Kind kind, object doc) => kind == Kind.PowerPoint ? (int)((dynamic)doc).Saved == -1 : (bool)((dynamic)doc).Saved;
    private static bool IsReadOnly(Kind kind, object doc) => kind == Kind.PowerPoint ? (int)((dynamic)doc).ReadOnly == -1 : (bool)((dynamic)doc).ReadOnly;

    private static string? Busy(Kind kind, object app, object doc, string path)
    {
        if (kind == Kind.Excel && !(bool)((dynamic)app).Ready) return "Excel is busy (a cell is being edited or a dialog is open)";
        if (kind != Kind.PowerPoint) return null;
        dynamic shows = ((dynamic)app).SlideShowWindows;
        int n = shows.Count;
        for (var i = 1; i <= n; i++)
            if (SamePath((string)shows[i].Presentation.FullName, path)) return "a slide show of it is running";
        return null;
    }

    // ------------------------------------------------------------ comparing in Word or PowerPoint

    /// <summary>
    /// Shows what differs between two versions in the program's own comparison: Word's Compare (a new document with
    /// the differences as tracked changes), PowerPoint's (the newer one merged into the older, in the Revisions pane).
    /// Both are copied first, so the files themselves are never touched. Starts the program when it is not running.
    /// </summary>
    public Task CompareAsync(string older, string newer, string olderLabel, string newerLabel)
    {
        var kind = OfficeMerge.KindOf(newer) switch
        {
            OfficeKind.Word => Kind.Word,
            OfficeKind.PowerPoint => Kind.PowerPoint,
            _ => throw new InvalidOperationException("Excel has no comparison of its own; see the differences here."),
        };
        return OnOfficeThread(() => { Compare(kind, older, newer, olderLabel, newerLabel); return true; }, false, CancellationToken.None);
    }

    private void Compare(Kind kind, string older, string newer, string olderLabel, string newerLabel)
    {
        var root = Path.Combine(AppPaths.DataDir, "compare");
        // Copies from earlier comparisons, a day old or more, are not needed any more.
        try
        {
            if (Directory.Exists(root))
                foreach (var d in Directory.GetDirectories(root).Where(d => Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1)))
                    try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        var dir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        var ext = Path.GetExtension(newer);
        var stem = Path.GetFileNameWithoutExtension(newer);
        var a = Path.Combine(dir, $"{stem} ({Safe(olderLabel)}){ext}");
        var b = Path.Combine(dir, $"{stem} ({Safe(newerLabel)}){ext}");
        CopyShared(older, a);
        CopyShared(newer, b);

        var app = RunningApps().Where(x => x.Kind == kind).Select(x => x.App).FirstOrDefault()
                  ?? Activator.CreateInstance(Type.GetTypeFromProgID(kind == Kind.Word ? "Word.Application" : "PowerPoint.Application")
                                              ?? throw new InvalidOperationException($"{kind} is not installed on this computer."))!;
        dynamic o = app;
        if (kind == Kind.Word)
        {
            o.Visible = true;
            // Open(FileName, ConfirmConversions, ReadOnly, AddToRecentFiles, PasswordDocument, PasswordTemplate, Revert,
            //      WritePasswordDocument, WritePasswordTemplate, Format, Encoding, Visible)
            dynamic da = o.Documents.Open(a, false, true, false, Type.Missing, Type.Missing, Type.Missing, Type.Missing, Type.Missing, Type.Missing, Type.Missing, false);
            dynamic db = o.Documents.Open(b, false, true, false, Type.Missing, Type.Missing, Type.Missing, Type.Missing, Type.Missing, Type.Missing, Type.Missing, false);
            // CompareDocuments(OriginalDocument, RevisedDocument, Destination: new document, Granularity: words, ..., RevisedAuthor)
            dynamic result = o.CompareDocuments(da, db, 2, 1, true, true, false, true, true, true, true, true, true, true, newerLabel);
            da.Close(0);
            db.Close(0);
            result.Activate();
            Release(result);
        }
        else
        {
            o.Visible = -1;
            dynamic pres = o.Presentations.Open(a);
            pres.Merge(b);
            Release(pres);
        }
        try { o.Activate(); } catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        Release(app);
        _log.Info($"compared in {kind}: {olderLabel} and {newerLabel} of {Path.GetFileName(newer)}");
    }

    private static string Safe(string label) => string.Concat(label.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));

    private static void CopyShared(string from, string to)
    {
        using var src = PathUtil.OpenShared(from);
        using var dst = File.Create(to);
        src.CopyTo(dst);
    }
}
