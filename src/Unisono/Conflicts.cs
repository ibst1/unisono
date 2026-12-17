namespace Unisono.App;

/// <summary>
/// The conflict copies in the pairs' local folders, for the Conflicts window. When a file changed on both sides the
/// engine merges text files whose edits touch different lines; otherwise it keeps both: the remote version under the
/// original name and the local one as "name (conflict COMPUTER yyyy-MM-dd HHmm).ext"; a Word edit of a Google document
/// that could not go back into the document is kept as "name (edited COMPUTER ...).docx". Both kinds sync like any
/// file, so every computer sees them.
/// </summary>
static class Conflicts
{
    /// <param name="CanMerge">A text copy whose common ancestor with the original was kept on this computer.</param>
    /// <param name="CanDiff">The differences can be shown: a text file, or a Word, Excel or PowerPoint file (see OfficeMerge.Diff).</param>
    /// <param name="CompareIn">The program with a comparison of its own ("Word", "PowerPoint"), or null.</param>
    public sealed record Copy(string PairId, string PairName, string Rel, string OriginalRel, string Kind, string Machine, string When,
        long Size, DateTime Modified, bool OriginalExists, long OriginalSize, DateTime? OriginalModified, bool IsText, bool CanMerge,
        bool CanDiff, string? CompareIn);

    /// <summary>Whether the differences of two versions of the file can be shown, and in which program besides.</summary>
    public static (bool CanDiff, string? CompareIn) Comparable(string file, long size, long otherSize)
    {
        if (TextMerge.Eligible(file) && size <= TextMerge.MaxBytes && otherSize <= TextMerge.MaxBytes) return (true, null);
        if (!OfficeMerge.Handles(file) || size > OfficeMerge.MaxBytes || otherSize > OfficeMerge.MaxBytes) return (false, null);
        return (true, OfficeMerge.KindOf(file) switch { OfficeKind.Word => "Word", OfficeKind.PowerPoint => "PowerPoint", _ => null });
    }

    /// <summary>What differs between two versions: line by line for text, by paragraph, cell or slide for Office files.</summary>
    public static List<TextMerge.DiffLine> DiffFiles(string left, string right, string name)
    {
        byte[] Read(string path)
        {
            using var fs = PathUtil.OpenShared(path); // it may be open in Word or Excel
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        if (OfficeMerge.Handles(name))
            return OfficeMerge.Diff(Read(left), Read(right), name)
                   ?? throw new InvalidOperationException("These files could not be read to compare.");
        return TextMerge.Diff(Read(left), Read(right))
               ?? throw new InvalidOperationException("These files are not plain text, or too different to compare line by line.");
    }

    /// <summary>The copy and the original it is a copy of, full paths.</summary>
    public static (string Copy, string Original) PathsOf(SyncPair pair, string copyRel) => Paths(pair, copyRel);

    /// <remarks>
    /// A sync group's conflict copy lies in the hub and in every member, and the hub's copy also in the pair the hub is
    /// part of: one conflict, listed once (<see cref="ConflictCopy.KeyOf"/>). Of its copies the one that can be merged
    /// here is listed, otherwise an ordinary pair's before a group's; sorting it out there is carried to the others.
    /// </remarks>
    public static List<Copy> Find(IEnumerable<SyncPair> pairs)
    {
        var found = new List<(string Key, bool InGroup, Copy Copy)>();
        foreach (var pair in pairs.Where(p => p.LocalPath.Length > 0 && Directory.Exists(p.LocalFullPath)))
        {
            var root = pair.LocalFullPath.TrimEnd('\\');
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*(*)*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }); }
            catch { continue; }
            foreach (var file in files)
            {
                var m = ConflictCopy.Name.Match(Path.GetFileName(file));
                if (!m.Success) continue;
                var original = Path.Combine(Path.GetDirectoryName(file)!, m.Groups["stem"].Value + m.Groups["ext"].Value);
                var info = new FileInfo(file);
                var orig = new FileInfo(original);
                if (!orig.Exists) continue; // archived elsewhere or the original deleted: nothing left to decide (ConflictCopy.OriginalOf)
                var rel = Rel(root, file);
                var isText = TextMerge.Eligible(file) && info.Length <= TextMerge.MaxBytes && (!orig.Exists || orig.Length <= TextMerge.MaxBytes);
                var (canDiff, compareIn) = Comparable(file, info.Length, orig.Length);
                found.Add((ConflictCopy.KeyOf(pair, rel), pair.Group != null, new Copy(pair.Id, pair.Name, rel, Rel(root, original), m.Groups["kind"].Value.ToLowerInvariant(),
                    m.Groups["machine"].Value, m.Groups["when"].Value, info.Length, info.LastWriteTime,
                    orig.Exists, orig.Exists ? orig.Length : 0, orig.Exists ? orig.LastWriteTime : null,
                    isText, isText && orig.Exists && MergeBase.Ancestor(pair, rel) != null, canDiff, compareIn)));
            }
        }
        return found.GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(f => f.Copy.CanMerge).ThenBy(f => f.InGroup).First().Copy)
            .OrderByDescending(c => c.When).ToList();
    }

    private static string Rel(string root, string full) => full[(root.Length + 1)..].Replace('\\', '/');

    private static (string Copy, string Original) Paths(SyncPair pair, string copyRel)
    {
        var root = pair.LocalFullPath.TrimEnd('\\');
        var copy = Path.GetFullPath(Path.Combine(root, copyRel.Replace('/', '\\')));
        var m = ConflictCopy.Name.Match(Path.GetFileName(copy));
        if (!copy.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) || !m.Success || !File.Exists(copy))
            throw new InvalidOperationException("That conflict copy is no longer there.");
        return (copy, Path.Combine(Path.GetDirectoryName(copy)!, m.Groups["stem"].Value + m.Groups["ext"].Value));
    }

    /// <summary>What the copy has that the current version does not ('-') and the other way round ('+'), line by line
    /// (for Word, Excel and PowerPoint files by paragraph, cell or slide).</summary>
    public static List<TextMerge.DiffLine> Diff(SyncPair pair, string copyRel)
    {
        var (copy, original) = Paths(pair, copyRel);
        if (!File.Exists(original)) throw new InvalidOperationException("The original is gone; only the copy is left.");
        return DiffFiles(copy, original, copy);
    }

    /// <summary>
    /// keepCopy: the copy's content replaces the original (whose content is kept among the pair's earlier versions)
    /// and the copy goes to the Recycle Bin. keepOriginal: only the copy goes. merge: both sides' edits go into the
    /// original (kept among the earlier versions first) and the copy goes; where both changed the same lines, both
    /// versions of them are written between "&lt;&lt;&lt;&lt;&lt;&lt;&lt;" and "&gt;&gt;&gt;&gt;&gt;&gt;&gt;" lines to sort out by hand.
    /// The next cycle carries it all over.
    /// </summary>
    public static string Resolve(SyncPair pair, string copyRel, string action, AppOptions options)
    {
        var root = pair.LocalFullPath.TrimEnd('\\');
        var (copy, original) = Paths(pair, copyRel);
        if (action == "merge")
        {
            var ancestor = MergeBase.Ancestor(pair, copyRel) ?? throw new InvalidOperationException("The common earlier version of these two is not known on this computer.");
            if (!File.Exists(original)) throw new InvalidOperationException("The original is gone; only the copy is left.");
            var machine = ConflictCopy.Name.Match(Path.GetFileName(copy)).Groups["machine"].Value;
            var outcome = TextMerge.Merge(ancestor, File.ReadAllBytes(original), File.ReadAllBytes(copy), ("current version", $"conflict copy from {machine}"))
                          ?? throw new InvalidOperationException("These files are not plain text, or too different to merge line by line.");
            VersionStore.Save(pair, Rel(root, original), original, options);
            File.WriteAllBytes(original, outcome.Bytes!);
            RecycleBin.Delete(copy);
            MergeBase.DropAncestor(pair, copyRel);
            return outcome.Overlaps == 0
                ? $"merged the conflict copy into {Rel(root, original)}"
                : $"merged the conflict copy into {Rel(root, original)}; {outcome.Overlaps} place(s) changed on both sides are marked with <<<<<<< and >>>>>>>";
        }
        if (action == "keepCopy")
        {
            if (File.Exists(original))
            {
                VersionStore.Save(pair, Rel(root, original), original, options);
                File.Copy(copy, original, overwrite: true);
            }
            else File.Copy(copy, original);
            RecycleBin.Delete(copy);
            MergeBase.DropAncestor(pair, copyRel);
            return $"kept the conflict copy's content as {Rel(root, original)}";
        }
        MergeBase.DropAncestor(pair, copyRel);
        return $"removed the conflict copy {copyRel}: {RecycleBin.Delete(copy)}";
    }
}
