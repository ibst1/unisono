using System.Text.Json;
using System.Text.Json.Serialization;

namespace Unisono;

public enum EntryKind
{
    Folder,
    /// <summary>A real file synced both ways.</summary>
    File,
    /// <summary>A Google-native document exported to Office format; derived, one-way, read-only locally.</summary>
    Export,
    /// <summary>A .url shortcut to the file on Drive; derived, one-way.</summary>
    Link,
}

/// <summary>What both sides looked like the last time this path was in sync. The third leg of the three-way compare.</summary>
public sealed class StateEntry
{
    /// <summary>Path relative to the pair root, '/'-separated, as named on Drive.</summary>
    public string Path { get; set; } = "";

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EntryKind Kind { get; set; }

    public string DriveId { get; set; } = "";
    public string? Md5 { get; set; }
    /// <summary>The remote's SHA-1 where it gives one (Box): tells a remote change apart without relying on dates.</summary>
    public string? Sha1 { get; set; }
    public long Size { get; set; }
    public DateTime DriveModifiedUtc { get; set; }

    public long LocalMtimeTicks { get; set; }
    public long LocalSize { get; set; }

    /// <summary>For Export/Link: the derived local path ("Plan.docx", "Video.mp4.url"). Null for File/Folder (same as Path).</summary>
    public string? LocalName { get; set; }
    /// <summary>Exports of Google Docs: the document's revision (Docs API) the export was made from.</summary>
    public string? Revision { get; set; }
    /// <summary>Exports: the <see cref="DocxFix.Version"/> they were made with (0 = before repairs existed).</summary>
    public int ExportVersion { get; set; }

    /// <summary>
    /// The md5 of the content this computer last began to upload over the remote file. An upload can go through without
    /// its answer ever arriving (the network drops, the computer goes to sleep, the program is closed): the remote file
    /// then differs from this entry although nobody else touched it. A remote file with this md5 is that upload, not a
    /// change made elsewhere (see SyncEngine.RemoteUnchanged). Also kept in <see cref="PendingUploads"/>, which survives
    /// a cycle that never reached the point where the state is saved.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PendingMd5 { get; set; }
}

/// <summary>
/// The uploads begun since the state file was last saved, one "md5 TAB path" line each in state\&lt;pair&gt;.pending,
/// written before the upload starts. The state itself is saved at the end of a cycle; a cycle cut short by the program
/// being closed leaves only this. Read back into <see cref="StateEntry.PendingMd5"/> when the state is loaded, and
/// removed whenever the state is saved (the entries hold it then).
/// </summary>
public static class PendingUploads
{
    private static readonly object Gate = new();

    public static string FilePathFor(SyncPair pair) => Path.Combine(AppPaths.DataDir, "state", pair.Id + ".pending");

    public static void Note(SyncPair pair, string rel, string md5)
    {
        try
        {
            lock (Gate)
            {
                var path = FilePathFor(pair);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, md5 + "\t" + rel + "\n");
            }
        }
        catch (IOException) { }                 // only a safeguard: never worth failing an upload for
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Path to md5; of several lines for a path the last one counts.</summary>
    public static Dictionary<string, string> Read(SyncPair pair)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string[] lines;
            lock (Gate)
            {
                var path = FilePathFor(pair);
                if (!File.Exists(path)) return found;
                lines = File.ReadAllLines(path);
            }
            foreach (var line in lines)
                if (line.Length > 33 && line[32] == '\t') found[line[33..]] = line[..32]; // a line cut short is skipped
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return found;
    }

    public static void Clear(SyncPair pair)
    {
        try { lock (Gate) File.Delete(FilePathFor(pair)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Per-pair, per-machine persistent state: the remote index (with its changes token) and the sync entries.</summary>
public sealed class SyncState
{
    public string? RootId { get; set; }
    public string? ChangesToken { get; set; }
    /// <summary>When the index was last built from a full listing (the periodic safety rescan is timed from this).</summary>
    public DateTime IndexBuiltUtc { get; set; }
    public List<RemoteNode> Index { get; set; } = new();
    public Dictionary<string, StateEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Encrypted pairs: the small vault files already read (directory ids, long names), by remote id + date + size.</summary>
    public Dictionary<string, string> VaultFiles { get; set; } = new();

    /// <summary>Running program files moved aside for their new versions (full paths), deleted once free.</summary>
    public List<string> Parked { get; set; } = new();

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static string FilePathFor(SyncPair pair) => System.IO.Path.Combine(AppPaths.DataDir, "state", pair.Id + ".json");

    public static SyncState Load(SyncPair pair)
    {
        var path = FilePathFor(pair);
        if (!System.IO.File.Exists(path)) { PendingUploads.Clear(pair); return new SyncState(); } // no history they could belong to
        var s = JsonSerializer.Deserialize<SyncState>(System.IO.File.ReadAllText(path), Options) ?? new SyncState();
        // The comparer is not serialized; paths on Windows are case-insensitive.
        s.Entries = new Dictionary<string, StateEntry>(s.Entries, StringComparer.OrdinalIgnoreCase);
        // Uploads begun in a cycle that never saved the state: remembered on their entries.
        foreach (var (rel, md5) in PendingUploads.Read(pair))
            if (s.Entries.TryGetValue(rel, out var e) && e.Kind == EntryKind.File) e.PendingMd5 = md5;
        return s;
    }

    public void Save(SyncPair pair)
    {
        var path = FilePathFor(pair);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
        System.IO.File.Move(tmp, path, overwrite: true);
        PendingUploads.Clear(pair); // the entries just saved hold them
    }

    public void RemoveUnder(string relPath)
    {
        var prefix = relPath + "/";
        foreach (var key in Entries.Keys.Where(k => k.Equals(relPath, StringComparison.OrdinalIgnoreCase) || k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            Entries.Remove(key);
    }
}
