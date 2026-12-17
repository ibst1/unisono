using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Unisono;

public enum OfficeKind { Word, Excel, PowerPoint }

/// <summary>
/// What the other computer changed in a Word, Excel or PowerPoint file, as changes that can be made in the same document
/// while it is open on this computer (see <see cref="OfficeMerge"/>). <see cref="Why"/> says why it cannot, otherwise null.
/// </summary>
public sealed class OfficePlan
{
    public OfficeKind Kind { get; init; }
    public string? Why { get; init; }

    /// <summary>Word: the changes, in the order they are made (see <see cref="WordOp"/>).</summary>
    public List<WordOp> Word { get; } = new();
    /// <summary>Word: the paragraphs of the document's body (outside tables) as this computer has it.</summary>
    public int WordParagraphs { get; set; }
    /// <summary>Word: the texts of those paragraphs once the changes are made, to check the result against (null: not
    /// checked, a paragraph with fields, links or the like, whose text Word shows otherwise).</summary>
    public List<string?> WordResult { get; } = new();

    /// <summary>Excel: the cells to set.</summary>
    public List<CellChange> Cells { get; } = new();

    /// <summary>PowerPoint: the slides to put in, replace or take out.</summary>
    public List<SlideChange> Slides { get; } = new();
    /// <summary>PowerPoint: the number of slides once the changes are made.</summary>
    public int SlidesAfter { get; set; }

    public int Changes => Word.Count + Cells.Count + Slides.Count;

    public static OfficePlan No(OfficeKind kind, string why) => new() { Kind = kind, Why = why };

    public override string ToString() => Why ?? Kind switch
    {
        OfficeKind.Word => $"{Word.Count} paragraph change(s)",
        OfficeKind.Excel => $"{Cells.Count} cell(s)",
        _ => $"{Slides.Count} slide(s)",
    };
}

public enum WordOpKind
{
    /// <summary>The paragraph's text becomes <see cref="WordOp.Text"/>; its formatting stays.</summary>
    SetText,
    /// <summary>A new paragraph before paragraph <see cref="WordOp.Para"/>: a copy of paragraph <see cref="WordOp.Template"/> with the text.</summary>
    InsertBefore,
    /// <summary>A new paragraph right after paragraph <see cref="WordOp.Para"/>, formatted as it is (a paragraph break and the text at its end).</summary>
    AppendAfter,
    /// <summary>Paragraph <see cref="WordOp.Para"/> is taken out.</summary>
    Delete,
}

/// <summary>
/// One change in a Word document. Paragraphs are numbered from 0 among the body's paragraphs outside tables, as they are
/// before any change is made. <see cref="Expect"/> is the paragraph's text then, checked before anything is changed.
/// The changes are made in the order given: first every SetText, then the new paragraphs (several before the same
/// paragraph in the order they end up in; several after it in reverse), then the deletions. A paragraph's place at the
/// time of a change follows from the changes made before it (see <see cref="OfficeMerge.Shift"/>).
/// </summary>
public sealed record WordOp(WordOpKind Kind, int Para, string Expect, string Text = "", int Template = -1);

/// <summary>An Excel cell to set: <see cref="Formula"/> as Range.Formula takes it (English), or null to empty the cell.</summary>
public sealed record CellChange(string Sheet, string Cell, string? Formula);

public enum SlideOpKind { Insert, Replace, Delete }

/// <summary>
/// One slide change. Insert: slide <see cref="RemoteIndex"/> of the other version (from 1) goes in after the slide with id
/// <see cref="AfterId"/> (0: at the start), <see cref="Offset"/> places after it when several go in there. Replace: the
/// slide with id <see cref="SlideId"/> is replaced by slide <see cref="RemoteIndex"/>. Delete: it is taken out. Made in
/// that order (every insert, then the replacements, then the deletions).
/// </summary>
public sealed record SlideChange(SlideOpKind Kind, int SlideId, int RemoteIndex, int AfterId = 0, int Offset = 0);

/// <summary>
/// Three-way comparison of Word, Excel and PowerPoint files: the version last synced (the ancestor), this computer's
/// and the other one's. Used when such a file changed on both sides while it is open here: what the other computer
/// changed is then made in the open document itself (by the tray app, through Office), so neither edit is lost and no
/// conflict copy is needed. Only changes that can be made exactly are taken on:
/// <list type="bullet">
/// <item>Word: paragraphs of the body outside tables, as plain text in one formatting each (a new paragraph is formatted
/// as one of the document's own paragraphs that looks the same). Tables, pictures, fields, comments, tracked changes,
/// mixed formatting inside a changed paragraph, and changes to styles, headers or footers are not.</item>
/// <item>Excel: cell contents (values and formulas). Not cell formatting, merged cells, tables, new or renamed sheets.</item>
/// <item>PowerPoint: whole slides (changed, new or taken out). Not slides moved to another place, or changes to the masters,
/// layouts or theme.</item>
/// </list>
/// When the two computers changed the same paragraph, cell or slide (or paragraphs next to each other), or the other one
/// changed something else, the file is not merged: <see cref="OfficePlan.Why"/> says why.
/// </summary>
public static class OfficeMerge
{
    /// <summary>Larger files are not compared (nor is a base kept for them, see <see cref="MergeBase"/>).</summary>
    public const long MaxBytes = 30L << 20;

    private static readonly Dictionary<string, OfficeKind> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = OfficeKind.Word, [".docm"] = OfficeKind.Word,
        [".xlsx"] = OfficeKind.Excel, [".xlsm"] = OfficeKind.Excel,
        [".pptx"] = OfficeKind.PowerPoint, [".pptm"] = OfficeKind.PowerPoint,
    };

    public static bool Handles(string rel) => KindOf(rel) != null;

    public static OfficeKind? KindOf(string rel) => Types.TryGetValue(Path.GetExtension(rel), out var k) ? k : null;

    public static OfficePlan Plan(byte[] ancestor, byte[] ours, byte[] theirs, string rel)
    {
        var kind = KindOf(rel) ?? throw new ArgumentException($"'{rel}' is not a Word, Excel or PowerPoint file");
        try
        {
            var a = new Pkg(ancestor);
            var o = new Pkg(ours);
            var t = new Pkg(theirs);
            return kind switch
            {
                OfficeKind.Word => WordPlan(a, o, t),
                OfficeKind.Excel => ExcelPlan(a, o, t),
                _ => SlidePlan(a, o, t),
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or KeyNotFoundException or FormatException or InvalidOperationException or IOException)
        {
            return OfficePlan.No(kind, $"it could not be read ({ex.Message})");
        }
    }

    // ================================================================ Word

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <summary>A child of the body: a paragraph, or anything else (a table, a section's properties...).</summary>
    private sealed class Block
    {
        public bool IsPara;
        /// <summary>Equal when the two are the same (formatting included, Word's bookkeeping left out).</summary>
        public string Key = "";
        /// <summary>A paragraph of plain text: runs of text, tabs and line breaks, nothing else.</summary>
        public bool Simple;
        public string Text = "";
        /// <summary>A simple paragraph's formatting: its paragraph properties and the one run formatting all its text has.
        /// Null when the text has more than one.</summary>
        public string? Sig;
        /// <summary>Its number among the body's paragraphs (blocks that are paragraphs), from 0.</summary>
        public int ParaIndex = -1;
    }

    private static readonly HashSet<string> WordIgnoredParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "word/document.xml", "word/_rels/document.xml.rels", "word/settings.xml", "word/fontTable.xml", "word/webSettings.xml",
        "[Content_Types].xml",
    };

    private static OfficePlan WordPlan(Pkg a, Pkg o, Pkg t)
    {
        const OfficeKind K = OfficeKind.Word;
        if (OtherPartChanged(a, t, p => WordIgnoredParts.Contains(p) || p.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase)) is { } part)
            return OfficePlan.No(K, $"the other computer changed more than paragraphs ({part})");
        var A = Blocks(a);
        var O = Blocks(o);
        var T = Blocks(t);
        var toOurs = Match(A, O);
        var toTheirs = Match(A, T);
        if (toOurs == null || toTheirs == null) return OfficePlan.No(K, "the document is too long to compare");

        var plan = new OfficePlan { Kind = K, WordParagraphs = O.Count(b => b.IsPara) };
        var hunks = Hunks(A.Count, T.Count, toTheirs);
        // Word always ends a document with a paragraph, and cannot take out its mark.
        var final = O.LastOrDefault(b => b.IsPara);

        var setText = new List<WordOp>();
        var inserts = new List<WordOp>();
        var deletes = new List<WordOp>();
        foreach (var (bs, be, rs, re) in hunks)
        {
            for (var i = bs; i < be; i++)
                if (!A[i].IsPara || !A[i].Simple) return OfficePlan.No(K, "the other computer changed a table, a picture, a field or other content that is not plain paragraphs");
            for (var i = rs; i < re; i++)
                if (!T[i].IsPara || !T[i].Simple) return OfficePlan.No(K, "the other computer added content that is not plain paragraphs (a table, a picture, a field...)");
                else if (T[i].Sig == null) return OfficePlan.No(K, "a paragraph the other computer changed has mixed formatting");
            // This computer must have left the place alone: the paragraphs changed there unchanged here and still one
            // after the other; for new paragraphs only, the two on either side still next to each other. (A paragraph next
            // to the place may have changed here: it is a paragraph of its own.)
            int LocalOf(int i) => i < 0 ? -1 : i >= A.Count ? O.Count : toOurs[i] ?? int.MinValue;
            bool SameAsLocal(int before, int after)
            {
                if (before == int.MinValue || after == int.MinValue || after < before) return false;
                if (after - before - 1 != re - rs) return false;
                for (var k = 0; k < re - rs; k++) if (O[before + 1 + k].Key != T[rs + k].Key) return false;
                return true;
            }
            if (be > bs)
            {
                for (var i = bs; i < be; i++)
                    if (LocalOf(i) == int.MinValue || i > bs && LocalOf(i) != LocalOf(i - 1) + 1)
                    {
                        // Changed here too: fine only when exactly as on the other computer.
                        if (SameAsLocal(LocalOf(bs - 1), LocalOf(be))) goto next;
                        return OfficePlan.No(K, "both computers changed the same paragraphs");
                    }
            }
            else
            {
                int before = LocalOf(bs - 1), after = LocalOf(be);
                if (before == int.MinValue || after == int.MinValue || after != before + 1)
                {
                    if (SameAsLocal(before, after)) continue;
                    return OfficePlan.No(K, "both computers added or changed paragraphs in the same place");
                }
            }

            var olds = Enumerable.Range(bs, be - bs).Select(i => O[toOurs[i]!.Value]).ToList();
            var news = Enumerable.Range(rs, re - rs).Select(i => T[i]).ToList();
            int n = olds.Count, m = news.Count, p = Math.Min(n, m);
            // Old and new paragraphs are paired in order; with the document's last paragraph among the old ones from the
            // end, so that it is the one kept.
            var fromEnd = final != null && olds.Contains(final);
            var oldFirst = fromEnd ? n - p : 0;
            var newFirst = fromEnd ? m - p : 0;
            var keep = new bool[n];
            var extra = fromEnd ? news.Take(m - p).ToList() : news.Skip(p).ToList();
            // Pairing from the end, the new paragraphs left over come first: before the first paired old one.
            if (fromEnd && extra.Count > 0)
            {
                var before = olds[oldFirst];
                foreach (var nb in extra)
                {
                    var tpl = Template(O, nb.Sig!, before);
                    if (tpl < 0) return OfficePlan.No(K, "a new paragraph from the other computer has formatting this document does not use");
                    inserts.Add(new WordOp(WordOpKind.InsertBefore, before.ParaIndex, before.Text, nb.Text, tpl));
                }
            }
            for (var k = 0; k < p; k++)
            {
                var ob = olds[oldFirst + k];
                var nb = news[newFirst + k];
                if (ob.Sig != null && ob.Sig == nb.Sig)
                {
                    keep[oldFirst + k] = true;
                    if (ob.Text != nb.Text) setText.Add(new WordOp(WordOpKind.SetText, ob.ParaIndex, ob.Text, nb.Text));
                    continue;
                }
                // Another formatting: the new one goes in before the old one, which goes.
                var tpl = Template(O, nb.Sig!, ob);
                if (tpl < 0) return OfficePlan.No(K, "a paragraph from the other computer has formatting this document does not use");
                inserts.Add(new WordOp(WordOpKind.InsertBefore, ob.ParaIndex, ob.Text, nb.Text, tpl));
            }
            if (final != null && olds.Contains(final) && !keep[olds.IndexOf(final)])
                return OfficePlan.No(K, "the other computer took out the document's last paragraph or changed its formatting");

            // Otherwise the new paragraphs left over come after the stretch.
            if (!fromEnd && extra.Count > 0)
            {
                // Right after the stretch as this computer has it, or between the two on either side.
                var prev = n > 0 ? olds[n - 1] : bs > 0 ? O[toOurs[bs - 1]!.Value] : null;
                var nextAt = n > 0 ? O.IndexOf(olds[n - 1]) + 1 : be < A.Count ? toOurs[be]!.Value : O.Count;
                var next = nextAt < O.Count ? O[nextAt] : null;
                if (prev is { IsPara: true, Simple: true, Sig: not null } && extra.All(x => x.Sig == prev.Sig))
                {
                    // Formatted as the paragraph before them: a paragraph break and the text at its end (several in reverse).
                    for (var j = extra.Count - 1; j >= 0; j--) inserts.Add(new WordOp(WordOpKind.AppendAfter, prev.ParaIndex, prev.Text, extra[j].Text));
                }
                else if (next is { IsPara: true })
                {
                    foreach (var nb in extra)
                    {
                        var tpl = Template(O, nb.Sig!, next);
                        if (tpl < 0) return OfficePlan.No(K, "a new paragraph from the other computer has formatting this document does not use");
                        inserts.Add(new WordOp(WordOpKind.InsertBefore, next.ParaIndex, next.Text, nb.Text, tpl));
                    }
                }
                else return OfficePlan.No(K, "new paragraphs from the other computer lie next to a table in another formatting");
            }
            for (var i = 0; i < n; i++)
                if (!keep[i]) deletes.Add(new WordOp(WordOpKind.Delete, olds[i].ParaIndex, olds[i].Text));
            next:;
        }
        plan.Word.AddRange(setText);
        plan.Word.AddRange(inserts);
        plan.Word.AddRange(deletes);
        var result = Simulate(O.Where(b => b.IsPara).Select(b => b.Simple ? b.Text : null).ToList(), plan.Word);
        if (result == null) return OfficePlan.No(K, "the changes could not be lined up with this document");
        plan.WordResult.AddRange(result);
        return plan;
    }

    /// <summary>
    /// A paragraph of this document (its number) formatted as <paramref name="sig"/> says, to be copied for a new one:
    /// the one it goes before when that matches, otherwise the first that does. -1: none. Every paragraph is still there
    /// while new ones go in (deletions come last).
    /// </summary>
    private static int Template(List<Block> doc, string sig, Block near)
    {
        if (near.IsPara && near.Sig == sig) return near.ParaIndex;
        foreach (var b in doc) if (b.IsPara && b.Simple && b.Sig == sig) return b.ParaIndex;
        return -1;
    }

    /// <summary>
    /// Where paragraph <paramref name="para"/> (numbered as before any change) is after the changes <paramref name="done"/>:
    /// a paragraph inserted before it or one appended after an earlier one moves it down, an earlier one taken out up.
    /// </summary>
    public static int Shift(int para, IEnumerable<WordOp> done)
    {
        var shift = 0;
        foreach (var op in done)
            switch (op.Kind)
            {
                case WordOpKind.InsertBefore when op.Para <= para: shift++; break;
                case WordOpKind.AppendAfter when op.Para < para: shift++; break;
                case WordOpKind.Delete when op.Para < para: shift--; break;
            }
        return shift;
    }

    /// <summary>The paragraphs' texts after <paramref name="ops"/>, made as the tray app makes them; null when they do not fit.</summary>
    public static List<string?>? Simulate(List<string?> paragraphs, IReadOnlyList<WordOp> ops)
    {
        var list = new List<string?>(paragraphs);
        var done = new List<WordOp>();
        foreach (var op in ops)
        {
            var at = op.Para + Shift(op.Para, done);
            if (at < 0 || at >= list.Count || list[at] != (op.Kind == WordOpKind.Delete || op.Kind == WordOpKind.InsertBefore || op.Kind == WordOpKind.AppendAfter ? CurrentText(op, paragraphs, done) : op.Expect)) return null;
            switch (op.Kind)
            {
                case WordOpKind.SetText: list[at] = op.Text; break;
                case WordOpKind.InsertBefore: list.Insert(at, op.Text); break;
                case WordOpKind.AppendAfter: list.Insert(at + 1, op.Text); break;
                case WordOpKind.Delete: list.RemoveAt(at); break;
            }
            done.Add(op);
        }
        return list;
    }

    /// <summary>The text paragraph <c>op.Para</c> has by the time <paramref name="op"/> is made (a SetText may have come first).</summary>
    private static string? CurrentText(WordOp op, List<string?> paragraphs, List<WordOp> done) =>
        done.LastOrDefault(d => d.Kind == WordOpKind.SetText && d.Para == op.Para)?.Text ?? paragraphs[op.Para];

    private static List<Block> Blocks(Pkg p)
    {
        var doc = p.Xml("word/document.xml");
        var body = doc.Root!.Element(W + "body") ?? throw new InvalidDataException("no document body");
        var list = new List<Block>();
        var paras = 0;
        foreach (var e in body.Elements())
        {
            if (e.Name == W + "p")
            {
                var b = Paragraph(e);
                b.ParaIndex = paras++;
                list.Add(b);
            }
            else if (e.Name == W + "bookmarkStart" || e.Name == W + "bookmarkEnd") continue; // markers between paragraphs
            else list.Add(new Block { Key = Norm(e) });
        }
        return list;
    }

    private static readonly HashSet<string> ParaChildren = new() { "pPr", "r", "proofErr", "bookmarkStart", "bookmarkEnd" };
    private static readonly HashSet<string> RunChildren = new() { "rPr", "t", "tab", "br", "lastRenderedPageBreak" };

    private static Block Paragraph(XElement p)
    {
        var b = new Block { IsPara = true, Simple = true };
        var pPr = p.Element(W + "pPr");
        var pPrKey = pPr == null ? "" : Norm(pPr);
        var text = new StringBuilder();
        var segments = new List<(string RPr, string Text)>();
        foreach (var c in p.Elements())
        {
            if (c.Name.Namespace != W || !ParaChildren.Contains(c.Name.LocalName)) { b.Simple = false; continue; }
            if (c.Name.LocalName != "r") continue;
            var rPr = c.Element(W + "rPr");
            var rKey = rPr == null ? "" : Norm(rPr);
            var runText = new StringBuilder();
            foreach (var rc in c.Elements())
            {
                if (rc.Name.Namespace != W || !RunChildren.Contains(rc.Name.LocalName)) { b.Simple = false; continue; }
                switch (rc.Name.LocalName)
                {
                    case "t": runText.Append(rc.Value); break;
                    case "tab": runText.Append('\t'); break;
                    case "br":
                        var type = (string?)rc.Attribute(W + "type");
                        if (type is null or "textWrapping") runText.Append('\v'); else b.Simple = false;
                        break;
                }
            }
            if (runText.Length == 0) continue;
            text.Append(runText);
            if (segments.Count > 0 && segments[^1].RPr == rKey) segments[^1] = (rKey, segments[^1].Text + runText);
            else segments.Add((rKey, runText.ToString()));
        }
        b.Text = text.ToString();
        var formats = segments.Select(s => s.RPr).Distinct().ToList();
        b.Sig = formats.Count switch { 0 => pPrKey + "§∅", 1 => pPrKey + "§" + formats[0], _ => null };
        // Simple paragraphs compare by what they show (Word splits runs differently from save to save); others as they are.
        b.Key = b.Simple ? "P|" + pPrKey + "|" + string.Join("|", segments.Select(s => s.RPr + "=" + s.Text)) : "X|" + Norm(p);
        if (!b.Simple) b.Sig = null;
        return b;
    }

    // ================================================================ Excel

    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private sealed class Sheet
    {
        public string Name = "";
        public string Rest = "";
        public Dictionary<string, Cell> Cells = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class Cell
    {
        public string Style = "0";
        /// <summary>What it holds, compared (a formula by its text, not by the value it last showed).</summary>
        public string Key = "";
        /// <summary>As Range.Formula takes it; null: empty. Unset when it cannot be set from outside (see <see cref="Problem"/>).</summary>
        public string? Formula;
        public string? Problem;
    }

    private static OfficePlan ExcelPlan(Pkg a, Pkg o, Pkg t)
    {
        const OfficeKind K = OfficeKind.Excel;
        if (OtherPartChanged(a, t, p => p.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) && !p.Contains("/_rels/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("xl/printerSettings/", StringComparison.OrdinalIgnoreCase)
                                        || p is "xl/sharedStrings.xml" or "xl/calcChain.xml" or "xl/workbook.xml" or "xl/_rels/workbook.xml.rels" or "[Content_Types].xml"
                                        || p.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase)) is { } part)
            return OfficePlan.No(K, $"the other computer changed more than cell contents ({part})");
        if (WorkbookKey(a) != WorkbookKey(t)) return OfficePlan.No(K, "the other computer changed the workbook's sheets or names");
        var A = Sheets(a);
        var O = Sheets(o);
        var T = Sheets(t);
        var plan = new OfficePlan { Kind = K };
        foreach (var (name, sa) in A)
        {
            var st = T[name];
            if (sa.Rest != st.Rest) return OfficePlan.No(K, $"the other computer changed more than cell contents on sheet '{name}' (columns, merged cells, conditional formatting...)");
            if (!O.TryGetValue(name, out var so)) return OfficePlan.No(K, $"the sheet '{name}' is no longer in this computer's version");
            foreach (var cell in sa.Cells.Keys.Union(st.Cells.Keys, StringComparer.OrdinalIgnoreCase))
            {
                sa.Cells.TryGetValue(cell, out var ca);
                st.Cells.TryGetValue(cell, out var ct);
                var ka = ca?.Key ?? "";
                var kt = ct?.Key ?? "";
                if (ka == kt)
                {
                    if (ca != null && ct != null && ca.Style != ct.Style) return OfficePlan.No(K, $"the other computer changed the formatting of {name}!{cell}");
                    continue;
                }
                if (ca != null && ct != null && ca.Style != ct.Style) return OfficePlan.No(K, $"the other computer changed the formatting of {name}!{cell}");
                so.Cells.TryGetValue(cell, out var co);
                var ko = co?.Key ?? "";
                if (ko != ka)
                {
                    if (ko == kt) continue; // the same change on both
                    return OfficePlan.No(K, $"both computers changed {name}!{cell}");
                }
                if (ct?.Problem is { } problem) return OfficePlan.No(K, $"{name}!{cell}: {problem}");
                plan.Cells.Add(new CellChange(name, cell, ct?.Formula));
            }
        }
        return plan;
    }

    private static string WorkbookKey(Pkg p)
    {
        var wb = p.Xml("xl/workbook.xml").Root!;
        var keep = new XElement(wb.Name,
            wb.Element(S + "sheets") is { } sheets ? new XElement(sheets.Name, sheets.Elements().Select(s => new XElement(s.Name, new XAttribute("name", (string?)s.Attribute("name") ?? ""), new XAttribute("state", (string?)s.Attribute("state") ?? "")))) : null,
            wb.Element(S + "definedNames") is { } names ? XElement.Parse(Norm(names)) : null);
        return keep.ToString(SaveOptions.DisableFormatting);
    }

    private static Dictionary<string, Sheet> Sheets(Pkg p)
    {
        var wb = p.Xml("xl/workbook.xml").Root!;
        var rels = p.Rels("xl/workbook.xml");
        var strings = SharedStrings(p);
        var result = new Dictionary<string, Sheet>(StringComparer.Ordinal);
        foreach (var s in wb.Element(S + "sheets")?.Elements(S + "sheet") ?? Enumerable.Empty<XElement>())
        {
            var name = (string?)s.Attribute("name") ?? "";
            var id = (string?)s.Attribute(R + "id") ?? "";
            if (!rels.TryGetValue(id, out var rel) || !rel.Type.EndsWith("/worksheet", StringComparison.Ordinal))
            {
                // A chart sheet or the like: compared as a part.
                result[name] = new Sheet { Name = name, Rest = rel.Target ?? "" };
                continue;
            }
            var ws = p.Xml(rel.Target).Root!;
            var sheet = new Sheet { Name = name };
            foreach (var c in ws.Element(S + "sheetData")?.Elements(S + "row").SelectMany(r => r.Elements(S + "c")) ?? Enumerable.Empty<XElement>())
            {
                var reference = (string?)c.Attribute("r");
                if (reference == null) throw new InvalidDataException("a cell without a reference");
                sheet.Cells[reference] = ReadCell(c, strings);
            }
            var rest = new XElement(ws);
            foreach (var n in new[] { "sheetData", "dimension", "sheetViews", "sheetFormatPr", "extLst" }) rest.Element(S + n)?.Remove();
            sheet.Rest = Norm(rest);
            result[name] = sheet;
        }
        return result;
    }

    private static List<(string Text, bool Rich)> SharedStrings(Pkg p)
    {
        var list = new List<(string, bool)>();
        if (!p.Has("xl/sharedStrings.xml")) return list;
        foreach (var si in p.Xml("xl/sharedStrings.xml").Root!.Elements(S + "si"))
        {
            var rich = si.Elements(S + "r").Any();
            var text = string.Concat(si.Elements().Where(e => e.Name == S + "t" || e.Name == S + "r").SelectMany(e => e.Name == S + "t" ? new[] { e } : e.Elements(S + "t")).Select(e => e.Value));
            list.Add((text, rich));
        }
        return list;
    }

    private static Cell ReadCell(XElement c, List<(string Text, bool Rich)> strings)
    {
        var cell = new Cell { Style = (string?)c.Attribute("s") ?? "0" };
        var type = (string?)c.Attribute("t") ?? "n";
        var f = c.Element(S + "f");
        var v = (string?)c.Element(S + "v");
        if (f != null)
        {
            var ft = (string?)f.Attribute("t") ?? "normal";
            cell.Key = $"F|{ft}|{(string?)f.Attribute("ref")}|{(string?)f.Attribute("si")}|{f.Value}";
            if (ft == "array" || ft == "dataTable") cell.Problem = "it holds an array formula";
            else if (ft == "shared" && f.Value.Length == 0) cell.Problem = "it holds part of a shared formula";
            else cell.Formula = "=" + f.Value;
            return cell;
        }
        switch (type)
        {
            case "s":
                var i = int.Parse(v ?? "-1", System.Globalization.CultureInfo.InvariantCulture);
                if (i < 0 || i >= strings.Count) throw new InvalidDataException("a text cell without its text");
                cell.Key = "S|" + strings[i].Text;
                if (strings[i].Rich) cell.Problem = "its text has mixed formatting";
                else cell.Formula = "'" + strings[i].Text;
                break;
            case "inlineStr":
                var text = string.Concat(c.Element(S + "is")?.Descendants(S + "t").Select(e => e.Value) ?? Enumerable.Empty<string>());
                cell.Key = "S|" + text;
                cell.Formula = "'" + text;
                break;
            case "str":
                cell.Key = "S|" + v;
                cell.Formula = "'" + v;
                break;
            case "b":
                cell.Key = "B|" + v;
                cell.Formula = v == "1" ? "TRUE" : "FALSE";
                break;
            case "e":
                cell.Key = "E|" + v;
                cell.Problem = "it holds an error value";
                break;
            case "d":
                cell.Key = "D|" + v;
                cell.Problem = "it holds a date in a form that cannot be set from outside";
                break;
            default:
                cell.Key = v == null ? "" : "N|" + v;
                cell.Formula = v;
                break;
        }
        return cell;
    }

    // ================================================================ PowerPoint

    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";

    private static OfficePlan SlidePlan(Pkg a, Pkg o, Pkg t)
    {
        const OfficeKind K = OfficeKind.PowerPoint;
        if (OtherPartChanged(a, t, p => p.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("ppt/slides/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("ppt/notesSlides/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("ppt/media/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("ppt/charts/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("ppt/embeddings/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("ppt/comments/", StringComparison.OrdinalIgnoreCase)
                                        || p.StartsWith("ppt/tags/", StringComparison.OrdinalIgnoreCase)
                                        || p is "ppt/presentation.xml" or "ppt/_rels/presentation.xml.rels" or "ppt/viewProps.xml" or "ppt/presProps.xml"
                                            or "ppt/commentAuthors.xml" or "[Content_Types].xml"
                                        || p.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase)) is { } part)
            return OfficePlan.No(K, $"the other computer changed more than slides ({part})");
        if (PresentationKey(a) != PresentationKey(t)) return OfficePlan.No(K, "the other computer changed the presentation's settings (slide size, sections...)");
        var A = Slides(a);
        var O = Slides(o);
        var T = Slides(t);
        var aIds = A.Select(s => s.Id).ToList();
        var tIds = T.Select(s => s.Id).ToList();
        var aSet = aIds.ToHashSet();
        var oById = O.ToDictionary(s => s.Id);
        var aById = A.ToDictionary(s => s.Id);
        if (!tIds.Where(aSet.Contains).SequenceEqual(aIds.Where(tIds.Contains)))
            return OfficePlan.No(K, "the other computer moved slides to other places");
        var plan = new OfficePlan { Kind = K };
        var count = O.Count;
        // New slides, in the other version's order, after the slide before them that both versions had.
        var anchor = 0;
        var offset = 0;
        for (var i = 0; i < T.Count; i++)
        {
            var s = T[i];
            if (aSet.Contains(s.Id)) { anchor = s.Id; offset = 0; continue; }
            if (anchor != 0 && !oById.ContainsKey(anchor)) return OfficePlan.No(K, "the other computer added a slide after one this computer took out");
            plan.Slides.Add(new SlideChange(SlideOpKind.Insert, 0, i + 1, anchor, offset++));
            count++;
        }
        for (var i = 0; i < T.Count; i++)
        {
            var s = T[i];
            if (!aById.TryGetValue(s.Id, out var was) || was.Key == s.Key) continue;
            if (!oById.TryGetValue(s.Id, out var ours)) return OfficePlan.No(K, $"the other computer changed slide {i + 1}, which this computer took out");
            if (ours.Key == s.Key) continue;
            if (ours.Key != was.Key) return OfficePlan.No(K, $"both computers changed slide {i + 1}");
            plan.Slides.Add(new SlideChange(SlideOpKind.Replace, s.Id, i + 1));
        }
        foreach (var was in A)
        {
            if (tIds.Contains(was.Id) || !oById.TryGetValue(was.Id, out var ours)) continue;
            if (ours.Key != was.Key) return OfficePlan.No(K, "the other computer took out a slide this computer changed");
            plan.Slides.Add(new SlideChange(SlideOpKind.Delete, was.Id, 0));
            count--;
        }
        plan.SlidesAfter = count;
        return plan;
    }

    private sealed record SlideInfo(int Id, string Key);

    private static string PresentationKey(Pkg p)
    {
        var pres = new XElement(p.Xml("ppt/presentation.xml").Root!);
        foreach (var n in new[] { "sldIdLst", "notesMasterIdLst", "handoutMasterIdLst", "sldMasterIdLst", "extLst" }) pres.Element(P + n)?.Remove(); // extLst: the sections, which list slide ids
        return Norm(pres);
    }

    private static List<SlideInfo> Slides(Pkg p)
    {
        var pres = p.Xml("ppt/presentation.xml").Root!;
        var rels = p.Rels("ppt/presentation.xml");
        var list = new List<SlideInfo>();
        foreach (var s in pres.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? Enumerable.Empty<XElement>())
        {
            var id = int.Parse((string?)s.Attribute("id") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            var target = rels[(string?)s.Attribute(R + "id") ?? ""].Target;
            list.Add(new SlideInfo(id, PartKey(p, target, 0)));
        }
        return list;
    }

    /// <summary>A part's content and what it refers to (pictures, notes, charts), followed two levels deep.</summary>
    private static string PartKey(Pkg p, string part, int depth)
    {
        var sb = new StringBuilder();
        sb.Append(Hash(part.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8.GetBytes(Norm(p.Xml(part).Root!)) : p.Bytes(part)));
        foreach (var (id, rel) in p.Rels(part).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            sb.Append('|').Append(id).Append('=').Append(rel.Type[(rel.Type.LastIndexOf('/') + 1)..]).Append(':');
            if (rel.External || rel.Type.EndsWith("/slideLayout", StringComparison.Ordinal) || rel.Type.EndsWith("/slide", StringComparison.Ordinal)
                || rel.Type.EndsWith("/notesMaster", StringComparison.Ordinal) || depth >= 2 || !p.Has(rel.Target))
                sb.Append(rel.Target);
            else sb.Append(PartKey(p, rel.Target, depth + 1));
        }
        return sb.ToString();
    }

    // ================================================================ comparing two versions

    /// <summary>
    /// What differs between two versions of a Word, Excel or PowerPoint file, as the line-by-line comparison of text
    /// files shows it (<see cref="TextMerge.Diff"/>): '-' only in <paramref name="left"/>, '+' only in <paramref name="right"/>,
    /// ' ' the same, '~' a note or unchanged lines left out. Word: paragraph by paragraph (a table, a picture and the like
    /// as one line); Excel: the cells that differ; PowerPoint: slide by slide, by the text on them. Null when either cannot
    /// be read. Formatting, styles, headers and the like are not shown in detail; that they changed is noted.
    /// </summary>
    public static List<TextMerge.DiffLine>? Diff(byte[] left, byte[] right, string rel, int context = 3)
    {
        var kind = KindOf(rel);
        if (kind == null) return null;
        try
        {
            var l = new Pkg(left);
            var r = new Pkg(right);
            return kind switch
            {
                OfficeKind.Word => WordDiff(l, r, context),
                OfficeKind.Excel => ExcelDiff(l, r),
                _ => SlideDiff(l, r, context),
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or KeyNotFoundException or FormatException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static List<TextMerge.DiffLine> WordDiff(Pkg l, Pkg r, int context)
    {
        var L = Blocks(l);
        var R = Blocks(r);
        var map = Match(L, R) ?? throw new InvalidOperationException("too long to compare");
        string Show(Block b) => b.IsPara ? (b.Simple ? b.Text : b.Text.Length > 0 ? b.Text + "  [with a field, picture or the like]" : "[a field, picture or the like]").Replace('\v', '⏎') : BlockName(b);
        var full = Lined(L.Count, R.Count, map, i => Show(L[i]), j => Show(R[j]), (i, j) => L[i].Key != R[j].Key);
        MarkFormatting(full);
        var notes = ChangedParts(l, r, p => p is "word/document.xml" or "word/_rels/document.xml.rels" or "word/settings.xml" or "word/fontTable.xml" or "word/webSettings.xml" or "[Content_Types].xml"
                                            || p.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase),
            p => p switch
            {
                "word/styles.xml" => "the styles", "word/numbering.xml" => "the list numbering", "word/comments.xml" => "the comments",
                "word/footnotes.xml" => "the footnotes", "word/endnotes.xml" => "the endnotes", "word/theme/theme1.xml" => "the theme",
                _ when p.StartsWith("word/header", StringComparison.OrdinalIgnoreCase) => "a header",
                _ when p.StartsWith("word/footer", StringComparison.OrdinalIgnoreCase) => "a footer",
                _ when p.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase) => "pictures",
                _ => p,
            });
        return WithNotes(notes, Shorten(full, context, "paragraph(s)"));
    }

    /// <summary>Something in the body other than a paragraph, for people: a table with its text, page settings...</summary>
    private static string BlockName(Block b)
    {
        XElement e;
        try { e = XElement.Parse(b.Key); } catch (System.Xml.XmlException) { return "[other content]"; }
        string Text(XElement x)
        {
            var t = string.Join(" | ", x.Descendants(W + "p").Select(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Trim()).Where(t => t.Length > 0));
            return t.Length > 120 ? t[..117] + "..." : t;
        }
        return e.Name.LocalName switch
        {
            "tbl" => $"[table: {Text(e)}]",
            "sectPr" => "[page settings]",
            "sdt" => $"[content control: {Text(e)}]",
            _ => $"[{e.Name.LocalName}: {Text(e)}]",
        };
    }

    private static List<TextMerge.DiffLine> ExcelDiff(Pkg l, Pkg r)
    {
        var L = Sheets(l);
        var R = Sheets(r);
        var lines = new List<TextMerge.DiffLine>();
        foreach (var name in L.Keys.Concat(R.Keys.Where(k => !L.ContainsKey(k))))
        {
            if (!R.TryGetValue(name, out var sr)) { lines.Add(new TextMerge.DiffLine('-', $"the sheet '{name}'")); continue; }
            if (!L.TryGetValue(name, out var sl)) { lines.Add(new TextMerge.DiffLine('+', $"the sheet '{name}'")); continue; }
            var any = false;
            foreach (var cell in sl.Cells.Keys.Union(sr.Cells.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(RowOf).ThenBy(ColumnOf))
            {
                sl.Cells.TryGetValue(cell, out var a);
                sr.Cells.TryGetValue(cell, out var b);
                var ka = a?.Key ?? "";
                var kb = b?.Key ?? "";
                if (ka == kb && (a?.Style ?? "0") == (b?.Style ?? "0")) continue;
                if (!any) { lines.Add(new TextMerge.DiffLine(' ', $"sheet '{name}':")); any = true; }
                if (ka == kb) { lines.Add(new TextMerge.DiffLine('+', $"{cell}  {CellText(b)}  [formatting changed]")); continue; }
                if (ka.Length > 0) lines.Add(new TextMerge.DiffLine('-', $"{cell}  {CellText(a)}"));
                if (kb.Length > 0) lines.Add(new TextMerge.DiffLine('+', $"{cell}  {CellText(b)}"));
            }
            if (sl.Rest != sr.Rest) lines.Add(new TextMerge.DiffLine('~', $"sheet '{name}': also columns, merged cells, conditional formatting or the like"));
        }
        var notes = ChangedParts(l, r, p => p.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                                            || p is "xl/sharedStrings.xml" or "xl/calcChain.xml" or "xl/workbook.xml" or "xl/_rels/workbook.xml.rels" or "[Content_Types].xml"
                                            || p.StartsWith("xl/printerSettings/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase),
            p => p switch
            {
                "xl/styles.xml" => "the cell styles", _ when p.StartsWith("xl/tables/", StringComparison.OrdinalIgnoreCase) => "a table",
                _ when p.StartsWith("xl/charts/", StringComparison.OrdinalIgnoreCase) => "a chart", _ when p.StartsWith("xl/pivot", StringComparison.OrdinalIgnoreCase) => "a pivot table",
                _ => p,
            });
        return WithNotes(notes, lines);
    }

    private static string CellText(Cell? c)
    {
        if (c == null || c.Key.Length == 0) return "(empty)";
        var bar = c.Key.IndexOf('|');
        return c.Key[0] switch
        {
            'F' => "=" + c.Key[(c.Key.LastIndexOf('|') + 1)..],
            'S' => "\"" + c.Key[(bar + 1)..] + "\"",
            _ => c.Key[(bar + 1)..],
        };
    }

    private static int RowOf(string cell) => int.TryParse(new string(cell.SkipWhile(char.IsLetter).ToArray()), out var r) ? r : 0;
    private static string ColumnOf(string cell) { var c = new string(cell.TakeWhile(char.IsLetter).ToArray()); return c.PadLeft(3, ' '); }

    private static List<TextMerge.DiffLine> SlideDiff(Pkg l, Pkg r, int context)
    {
        var L = Slides(l);
        var R = Slides(r);
        var lText = SlideTexts(l);
        var rText = SlideTexts(r);
        // Slides are the same one when their ids are; their place is what the numbers say.
        var map = new int?[L.Count];
        var rIndex = R.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var lastJ = -1;
        for (var i = 0; i < L.Count; i++)
            if (rIndex.TryGetValue(L[i].Id, out var j) && j > lastJ && L[i].Key == R[j].Key) { map[i] = j; lastJ = j; }
        var full = Lined(L.Count, R.Count, map,
            i => map[i] is { } j && j != i ? $"slide {i + 1} (now {j + 1}): {lText[i]}" : $"slide {i + 1}: {lText[i]}",
            j => $"slide {j + 1}: {rText[j]}", (i, j) => false);
        var notes = ChangedParts(l, r, p => p.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("ppt/slides/", StringComparison.OrdinalIgnoreCase)
                                            || p.StartsWith("ppt/notesSlides/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("ppt/media/", StringComparison.OrdinalIgnoreCase)
                                            || p.StartsWith("ppt/charts/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("ppt/embeddings/", StringComparison.OrdinalIgnoreCase)
                                            || p.StartsWith("ppt/comments/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("ppt/tags/", StringComparison.OrdinalIgnoreCase)
                                            || p is "ppt/presentation.xml" or "ppt/_rels/presentation.xml.rels" or "ppt/viewProps.xml" or "ppt/presProps.xml" or "ppt/commentAuthors.xml" or "[Content_Types].xml"
                                            || p.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase),
            p => p.StartsWith("ppt/slideMasters/", StringComparison.OrdinalIgnoreCase) ? "a slide master"
                : p.StartsWith("ppt/slideLayouts/", StringComparison.OrdinalIgnoreCase) ? "a layout"
                : p.StartsWith("ppt/theme/", StringComparison.OrdinalIgnoreCase) ? "the theme" : p);
        return WithNotes(notes, Shorten(full, context, "slide(s)"));
    }

    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    /// <summary>Each slide's text, shortened, and "(notes)" when it has notes.</summary>
    private static List<string> SlideTexts(Pkg p)
    {
        var pres = p.Xml("ppt/presentation.xml").Root!;
        var rels = p.Rels("ppt/presentation.xml");
        var list = new List<string>();
        foreach (var s in pres.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? Enumerable.Empty<XElement>())
        {
            var part = rels[(string?)s.Attribute(R + "id") ?? ""].Target;
            var text = string.Join(" · ", p.Xml(part).Descendants(A + "p").Select(x => string.Concat(x.Descendants(A + "t").Select(t => t.Value)).Trim()).Where(t => t.Length > 0));
            if (text.Length > 120) text = text[..117] + "...";
            list.Add(text.Length > 0 ? text : "(no text)");
        }
        return list;
    }

    /// <summary>The two sequences one after the other, as a comparison: matched items ' ' (or '-' and '+' when <paramref name="differ"/>).</summary>
    private static List<TextMerge.DiffLine> Lined(int lCount, int rCount, int?[] map, Func<int, string> left, Func<int, string> right, Func<int, int, bool> differ)
    {
        var full = new List<TextMerge.DiffLine>();
        int x = 0, y = 0;
        for (var i = 0; i <= lCount; i++)
        {
            if (i < lCount && map[i] == null) continue;
            var my = i < lCount ? map[i]!.Value : rCount;
            for (; x < i; x++) if (map[x] == null) full.Add(new TextMerge.DiffLine('-', left(x)));
            for (; y < my; y++) full.Add(new TextMerge.DiffLine('+', right(y)));
            if (i < lCount)
            {
                if (differ(i, my)) { full.Add(new TextMerge.DiffLine('-', left(i))); full.Add(new TextMerge.DiffLine('+', right(my))); }
                else full.Add(new TextMerge.DiffLine(' ', left(i)));
                x = i + 1;
                y = my + 1;
            }
        }
        return full;
    }

    /// <summary>A paragraph taken out and put back with the same text: only its formatting changed.</summary>
    private static void MarkFormatting(List<TextMerge.DiffLine> lines)
    {
        for (var i = 0; i + 1 < lines.Count; i++)
            if (lines[i].Op == '-' && lines[i + 1].Op == '+' && lines[i].Text == lines[i + 1].Text && !lines[i].Text.StartsWith('['))
            {
                lines[i + 1] = new TextMerge.DiffLine('+', lines[i + 1].Text + "  [formatting changed]");
                lines.RemoveAt(i);
            }
    }

    private static List<TextMerge.DiffLine> Shorten(List<TextMerge.DiffLine> full, int context, string what)
    {
        var keep = new bool[full.Count];
        for (var i = 0; i < full.Count; i++)
            if (full[i].Op != ' ')
                for (var j = Math.Max(0, i - context); j <= Math.Min(full.Count - 1, i + context); j++) keep[j] = true;
        var shown = new List<TextMerge.DiffLine>();
        for (var i = 0; i < full.Count; i++)
        {
            if (keep[i]) { shown.Add(full[i]); continue; }
            var skipped = 0;
            while (i < full.Count && !keep[i]) { skipped++; i++; }
            i--;
            shown.Add(new TextMerge.DiffLine('~', $"{skipped} unchanged {what}"));
        }
        return shown;
    }

    private static List<TextMerge.DiffLine> WithNotes(List<string> notes, List<TextMerge.DiffLine> lines)
    {
        if (notes.Count == 0) return lines;
        var all = new List<TextMerge.DiffLine> { new('~', "also changed: " + string.Join(", ", notes)) };
        all.AddRange(lines);
        return all;
    }

    /// <summary>What else differs between the two (parts <paramref name="ignored"/> does not cover), named for people.</summary>
    private static List<string> ChangedParts(Pkg a, Pkg b, Func<string, bool> ignored, Func<string, string> name)
    {
        var found = new List<string>();
        foreach (var part in a.Names.Union(b.Names, StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.Ordinal))
        {
            if (ignored(part) || part.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            if (a.Has(part) && b.Has(part))
            {
                if (a.Bytes(part).AsSpan().SequenceEqual(b.Bytes(part))) continue;
                if (part.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && Norm(a.Xml(part).Root!) == Norm(b.Xml(part).Root!)) continue;
            }
            var n = name(part);
            if (!found.Contains(n)) found.Add(n);
        }
        return found;
    }

    // ================================================================ the package

    /// <summary>The first part (other than those <paramref name="ignored"/> says) added, removed or changed from <paramref name="a"/> to <paramref name="t"/>.</summary>
    private static string? OtherPartChanged(Pkg a, Pkg t, Func<string, bool> ignored)
    {
        foreach (var name in a.Names.Union(t.Names, StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.Ordinal))
        {
            if (ignored(name) || name.EndsWith("/", StringComparison.Ordinal)) continue;
            if (!a.Has(name) || !t.Has(name)) return name;
            var ab = a.Bytes(name);
            var tb = t.Bytes(name);
            if (ab.AsSpan().SequenceEqual(tb)) continue;
            if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                if (Norm(a.Xml(name).Root!) == Norm(t.Xml(name).Root!)) continue;
            return name;
        }
        return null;
    }

    private static readonly XNamespace W14 = "http://schemas.microsoft.com/office/word/2010/wordml";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    /// <summary>
    /// An element as text, without what Office changes on every save without anyone changing anything: Word's revision
    /// ids (rsid...), paragraph ids, spelling marks and the bookmark it keeps at the last edit (_GoBack); Excel's
    /// revision ids (xr:uid...).
    /// </summary>
    private static string Norm(XElement e)
    {
        var copy = new XElement(e);
        foreach (var el in copy.DescendantsAndSelf().ToList())
        {
            foreach (var at in el.Attributes().ToList())
            {
                var ns = at.Name.NamespaceName;
                if (at.Name.LocalName.StartsWith("rsid", StringComparison.Ordinal)
                    || at.Name.Namespace == W14 && at.Name.LocalName is "paraId" or "textId"
                    || ns.StartsWith("http://schemas.microsoft.com/office/spreadsheetml/2014/revision", StringComparison.Ordinal)
                    || ns.StartsWith("http://schemas.microsoft.com/office/spreadsheetml/2015/revision", StringComparison.Ordinal)
                    || ns.StartsWith("http://schemas.microsoft.com/office/spreadsheetml/2016/revision", StringComparison.Ordinal)
                    || at.Name.Namespace == Mc && at.Name.LocalName == "Ignorable")
                    at.Remove();
            }
        }
        foreach (var el in copy.Descendants().Where(x => x.Name == W + "proofErr" || x.Name == W + "lastRenderedPageBreak").ToList()) el.Remove();
        var goBack = copy.Descendants(W + "bookmarkStart").Where(b => (string?)b.Attribute(W + "name") == "_GoBack").ToList();
        foreach (var b in goBack)
        {
            var id = (string?)b.Attribute(W + "id");
            foreach (var end in copy.Descendants(W + "bookmarkEnd").Where(x => (string?)x.Attribute(W + "id") == id).ToList()) end.Remove();
            b.Remove();
        }
        return copy.ToString(SaveOptions.DisableFormatting);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    // ================================================================ lining up

    /// <summary>
    /// For each block of <paramref name="a"/>, the block of <paramref name="b"/> it stays as (null: changed or gone), by
    /// the longest common subsequence. Null when the part that differs is too large to compare.
    /// </summary>
    private static int?[]? Match<T>(List<T> a, List<T> b) where T : class
    {
        string Key(T x) => x is Block bl ? bl.Key : x.ToString()!;
        var map = new int?[a.Count];
        var start = 0;
        while (start < a.Count && start < b.Count && Key(a[start]) == Key(b[start])) { map[start] = start; start++; }
        var endA = a.Count;
        var endB = b.Count;
        while (endA > start && endB > start && Key(a[endA - 1]) == Key(b[endB - 1])) { endA--; endB--; map[endA] = endB; }
        var n = endA - start;
        var m = endB - start;
        if (n == 0 || m == 0) return map;
        if ((long)n * m > 4_000_000) return null;
        var len = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                len[i, j] = Key(a[start + i]) == Key(b[start + j]) ? len[i + 1, j + 1] + 1 : Math.Max(len[i + 1, j], len[i, j + 1]);
        for (int i = 0, j = 0; i < n && j < m;)
        {
            if (Key(a[start + i]) == Key(b[start + j])) { map[start + i] = start + j; i++; j++; }
            else if (len[i + 1, j] >= len[i, j + 1]) i++;
            else j++;
        }
        return map;
    }

    /// <summary>The changed stretches: blocks <c>[Bs, Be)</c> of the ancestor became blocks <c>[Rs, Re)</c> of the other version.</summary>
    private static List<(int Bs, int Be, int Rs, int Re)> Hunks(int aCount, int tCount, int?[] map)
    {
        var hunks = new List<(int, int, int, int)>();
        int i = 0, j = 0;
        while (i < aCount || j < tCount)
        {
            if (i < aCount && map[i] == j) { i++; j++; continue; }
            var bs = i;
            var rs = j;
            while (i < aCount && map[i] == null) i++;
            var re = i < aCount ? map[i]!.Value : tCount;
            hunks.Add((bs, i, rs, re));
            j = re;
        }
        return hunks;
    }

    /// <summary>An Office file's parts, read into memory.</summary>
    private sealed class Pkg
    {
        private readonly Dictionary<string, byte[]> _parts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, XDocument> _xml = new(StringComparer.OrdinalIgnoreCase);

        public Pkg(byte[] bytes)
        {
            using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                _parts[entry.FullName.TrimStart('/')] = ms.ToArray();
            }
        }

        public IEnumerable<string> Names => _parts.Keys;
        public bool Has(string part) => _parts.ContainsKey(part);
        public byte[] Bytes(string part) => _parts.TryGetValue(part, out var b) ? b : throw new KeyNotFoundException($"no part '{part}'");

        public XDocument Xml(string part)
        {
            if (_xml.TryGetValue(part, out var d)) return d;
            using var ms = new MemoryStream(Bytes(part));
            return _xml[part] = XDocument.Load(ms, LoadOptions.PreserveWhitespace);
        }

        /// <summary>A part's relationships: id to type and target (a part name, or the address of an external one).</summary>
        public Dictionary<string, (string Type, string Target, bool External)> Rels(string part)
        {
            var dir = part.Contains('/') ? part[..part.LastIndexOf('/')] : "";
            var name = part[(part.LastIndexOf('/') + 1)..];
            var relsPart = (dir.Length > 0 ? dir + "/" : "") + "_rels/" + name + ".rels";
            var result = new Dictionary<string, (string, string, bool)>(StringComparer.Ordinal);
            if (!Has(relsPart)) return result;
            foreach (var r in Xml(relsPart).Root!.Elements())
            {
                var id = (string?)r.Attribute("Id") ?? "";
                var type = (string?)r.Attribute("Type") ?? "";
                var target = (string?)r.Attribute("Target") ?? "";
                var external = string.Equals((string?)r.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);
                result[id] = (type, external ? target : Resolve(dir, target), external);
            }
            return result;
        }

        private static string Resolve(string dir, string target)
        {
            if (target.StartsWith('/')) return target.TrimStart('/');
            var parts = (dir.Length > 0 ? dir.Split('/') : Array.Empty<string>()).ToList();
            foreach (var seg in Uri.UnescapeDataString(target).Split('/'))
            {
                if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else if (seg != "." && seg.Length > 0) parts.Add(seg);
            }
            return string.Join('/', parts);
        }
    }
}
