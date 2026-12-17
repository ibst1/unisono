using System.Text.RegularExpressions;

namespace Unisono;

/// <summary>
/// The names of the copies kept when a file changed on both sides, "name (conflict COMPUTER yyyy-MM-dd HHmm).ext", or
/// when a Word edit of a Google document could not go back into it, "name (edited COMPUTER ...).docx".
/// </summary>
public static class ConflictCopy
{
    public static readonly Regex Name = new(
        @"^(?<stem>.+) \((?<kind>conflict|edited) (?<machine>[^()]+?) (?<when>\d{4}-\d{2}-\d{2} \d{4})\)(?<ext>\.[^.]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsCopy(string rel) => Name.IsMatch(PathUtil.NameOf(rel));

    /// <summary>
    /// What tells one conflict copy from another across pairs: where it lies, and for a sync group's pair where it lies
    /// in the group's hub. A group's conflict copy syncs like any file, so it is in the hub and in every member, and
    /// the hub's copy is also part of the pair the hub lies in: all of them are the one conflict, sorted out in any of
    /// these places (the sync carries it to the others). Compare ignoring case.
    /// </summary>
    public static string KeyOf(SyncPair pair, string rel) =>
        Path.GetFullPath(Path.Combine(pair.Group != null ? pair.Group.HubFullPath : pair.LocalFullPath, rel.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// The original a copy belongs beside, or null when the name is not a copy's. A copy counts as waiting for a
    /// decision only while its original is there: one moved elsewhere (an archive or backup folder keeps its name) or
    /// left alone after the original was deleted has been dealt with.
    /// </summary>
    public static string? OriginalOf(string rel)
    {
        var m = Name.Match(PathUtil.NameOf(rel));
        return m.Success ? PathUtil.Join(PathUtil.ParentOf(rel), m.Groups["stem"].Value + m.Groups["ext"].Value) : null;
    }
}
