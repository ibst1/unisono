namespace Unisono;

// Files whose changes are transferred again and again are often better ignored - but only if a program keeps them for
// itself on one computer (logs, caches, locks, databases, an editor's session). A document being written or code being
// programmed changes as often, and must simply keep syncing - and so must the data and settings files programs share
// through the sync (.json, .ini, .xml, .csv, .txt: a status file another computer or the cloud reads is exactly what a
// sync is for). So what counts is the kind of file, by type, name and how its content changes:
//   edited by people (documents, notes, source code), and   never asked about
//     data and settings files (unless named like a session
//     or cache file, or only ever growing at the end)
//   kept by programs for themselves (logs, caches, locks,   asked after MachineTransfers changes within FrequentWindow
//     databases, session state, or a file that only ever
//     grows at its end)
//   anything else (unknown types)                           asked after OtherTransfers changes within FrequentWindow
// Asked once per file and run of the app; FrequentOk files never.
public sealed partial class SyncEngine
{
    public const int FrequentTransfers = 6;      // written by programs
    public const int OtherFrequentTransfers = 30; // neither clearly edited by people nor written by programs
    public static readonly TimeSpan FrequentWindow = TimeSpan.FromHours(1);

    private enum ChangeKind { Edited, Machine, Other }

    private static readonly HashSet<string> EditedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        // documents and notes
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".xls", ".xlsx", ".xlsm", ".xlsb", ".ppt", ".pptx", ".pptm", ".odt", ".ods",
        ".odp", ".rtf", ".md", ".markdown", ".tex", ".pdf", ".one", ".vsdx", ".drawio", ".canvas", ".excalidraw", ".svg",
        ".pages", ".numbers", ".key", ".odoc", ".osheet", ".oslides",
        // source code and project files
        ".cs", ".csproj", ".sln", ".props", ".targets", ".vb", ".fs", ".py", ".ipynb", ".r", ".rmd", ".qmd", ".jl", ".js",
        ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".vue", ".svelte", ".html", ".htm", ".css", ".scss", ".less", ".ahk", ".ah2",
        ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".sh", ".bash", ".zsh", ".c", ".h", ".cpp", ".cc", ".hpp", ".java", ".kt",
        ".go", ".rs", ".swift", ".m", ".sql", ".lua", ".pl", ".rb", ".php", ".scala", ".dart", ".gradle", ".cmake", ".mk",
        ".yaml", ".yml", ".toml", ".gitignore", ".gitattributes", ".editorconfig", ".unisonoignore", ".dockerfile",
    };

    private static readonly HashSet<string> MachineTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log", ".db", ".sqlite", ".sqlite3", ".db-wal", ".db-shm", ".db-journal", ".ldb", ".lock", ".pid", ".cache", ".tmp",
        ".temp", ".etl", ".dmp", ".trace",
    };

    // Data and settings: shared between programs and computers through the sync, so they keep syncing.
    private static readonly HashSet<string> DataTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".json5", ".ini", ".cfg", ".conf", ".config", ".xml", ".csv", ".tsv", ".txt", ".properties",
        ".plist", ".reg", ".env",
    };

    // What compilers, package managers and the like put out: never edited, rebuilt on every computer.
    private static readonly HashSet<string> BuiltTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".pdb", ".obj", ".o", ".lib", ".a", ".so", ".dylib", ".pyc", ".pyo", ".class", ".jar", ".nupkg",
        ".map", ".bin", ".dat", ".idx", ".pack", ".suo", ".user",
    };

    // Data files people do fill in by hand, although programs write them too: tables and plain text.
    private static readonly HashSet<string> HandDataTypes = new(StringComparer.OrdinalIgnoreCase) { ".csv", ".tsv", ".txt" };

    /// <summary>
    /// Is this a file programs write rather than people: a status, settings or data file (.json, .ini, .xml), a log,
    /// cache or database, a build's output, or something inside a .git folder? When such a file changed on two
    /// computers there are no two edits to choose between, only an older and a newer state, and a conflict copy would
    /// be one more file nobody can judge: the newer one is used (see <see cref="ConflictAsync"/>). Documents, notes,
    /// source code, tables and every type not known here are people's files.
    /// </summary>
    public static bool WrittenByPrograms(string rel)
    {
        rel = rel.Replace('\\', '/').TrimStart('/');
        if (rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/.git/", StringComparison.OrdinalIgnoreCase)) return true;
        var name = PathUtil.NameOf(rel);
        var ext = Path.GetExtension(name);
        if (EditedTypes.Contains(ext) || HandDataTypes.Contains(ext)) return false;
        return MachineTypes.Contains(ext) || BuiltTypes.Contains(ext) || DataTypes.Contains(ext)
               || System.Text.RegularExpressions.Regex.IsMatch(name, @"\.log\.\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    // Words in a file name that mark what a program keeps for itself.
    private static readonly string[] MachineWords =
    {
        "log", "logs", "status", "state", "session", "workspace", "cache", "lock", "heartbeat", "history", "recent", "usage",
        "telemetry", "journal", "progress", "pid",
    };

    // ... and the few of them that do so for a data or settings file (an editor's session, a cache, a lock, a log).
    private static readonly string[] DataMachineWords = { "log", "logs", "session", "workspace", "cache", "lock", "telemetry", "pid" };

    // Folders whose files are a program's leftovers whatever they are called (logs/today.txt, cache/index.json).
    private static readonly string[] MachineFolders = { "log", "logs", "cache", "caches", "tmp", "temp" };

    private readonly Dictionary<string, List<DateTime>> _changeTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _frequentReported = new(StringComparer.OrdinalIgnoreCase);
    // Per file: the start of its content and its size at the last change, and how many changes in a row only appended.
    private readonly Dictionary<string, (byte[] Head, long Size, int Appends)> _shapes = new(StringComparer.OrdinalIgnoreCase);

    private void ChangeTransferred(string rel, string path, CycleStats stats)
    {
        if (DryRun || _pair.FrequentOk.Contains(rel, StringComparer.OrdinalIgnoreCase)) return;
        var appends = NoteShape(rel, path);
        var kind = KindOf(rel, appends);
        if (kind == ChangeKind.Edited) return;
        var limit = kind == ChangeKind.Machine ? FrequentTransfers : OtherFrequentTransfers;
        var now = DateTime.UtcNow;
        lock (_changeTimes)
        {
            if (!_changeTimes.TryGetValue(rel, out var times)) _changeTimes[rel] = times = new();
            times.Add(now);
            times.RemoveAll(t => now - t > FrequentWindow);
            if (times.Count < limit || !_frequentReported.Add(rel)) return;
        }
        var why = kind == ChangeKind.Machine
            ? (appends >= 3 ? "it only grows at its end, like a log" : "a log, status or cache file")
            : $"{limit} times within an hour";
        stats.Frequent.Add(rel);
        stats.Notices.Add($"{PathUtil.NameOf(rel)} in {_pair.Name} changes very often ({why}). Open Unisono to ignore it or keep syncing it.");
        _log.Warn($"[{_pair.Name}] '{rel}' changes very often ({why}); it is probably better ignored");
    }

    /// <summary>How a file's frequent changes are judged: "Edited" (never asked), "Machine" or "Other" (asked after
    /// FrequentTransfers or OtherFrequentTransfers changes within FrequentWindow). For the CLI's frequent-kind.</summary>
    public static string FrequentKind(string rel, int appends = 0) => KindOf(rel.Replace('\\', '/').TrimStart('/'), appends).ToString();

    private static ChangeKind KindOf(string rel, int appends)
    {
        var name = PathUtil.NameOf(rel);
        var ext = Path.GetExtension(name);
        if (MachineTypes.Contains(ext) || System.Text.RegularExpressions.Regex.IsMatch(name, @"\.log\.\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return ChangeKind.Machine;
        if (EditedTypes.Contains(ext)) return ChangeKind.Edited;
        // Word for word, so "catalog.json" or "dialogue.txt" do not count. Only the file's own name, and of the folders
        // only the plain leftovers ones: a "status" or "state" folder holds what programs share as often as not.
        static string[] Words(string s) => System.Text.RegularExpressions.Regex.Split(s.ToLowerInvariant(), "[^a-z0-9]+");
        var nameWords = Words(Path.GetFileNameWithoutExtension(name));
        var inLeftovers = PathUtil.ParentOf(rel).Split('/').Any(f => MachineFolders.Contains(f.ToLowerInvariant()));
        if (DataTypes.Contains(ext))
            return appends >= 3 || inLeftovers || nameWords.Any(w => DataMachineWords.Contains(w)) ? ChangeKind.Machine : ChangeKind.Edited;
        if (inLeftovers || nameWords.Any(w => MachineWords.Contains(w)) || appends >= 3) return ChangeKind.Machine;
        return ChangeKind.Other;
    }

    /// <summary>
    /// Compares the file with how it looked at its last change: grown, with the start unchanged, counts as an append.
    /// Returns how many changes in a row were appends (3 or more: written like a log).
    /// </summary>
    private int NoteShape(string rel, string path)
    {
        byte[] head;
        long size;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            size = fs.Length;
            head = new byte[(int)Math.Min(4096, size)];
            var read = 0;
            while (read < head.Length && fs.Read(head, read, head.Length - read) is var n && n > 0) read += n;
        }
        catch { return 0; } // online-only, gone, locked: no verdict
        lock (_shapes)
        {
            var appends = 0;
            if (_shapes.TryGetValue(rel, out var was) && size > was.Size && head.AsSpan(0, was.Head.Length).SequenceEqual(was.Head))
                appends = was.Appends + 1;
            _shapes[rel] = (head, size, appends);
            return appends;
        }
    }
}
