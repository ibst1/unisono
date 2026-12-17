namespace Unisono;

/// <summary>
/// A synced Word, Excel or PowerPoint file that is open on this computer when a new version comes in from the other side.
/// Without this it waits until it is closed (replacing it under Office would let Office's next save undo the new version),
/// and once both sides have saved it is a conflict. With the tray app's <see cref="IOpenDocuments"/>:
/// <list type="number">
/// <item>Not changed here: the document is closed, the new version put in its place and the document opened again where
/// it was (<see cref="IntoOpenDocumentAsync"/>).</item>
/// <item>Changed here too: what the other computer changed is made in the open document itself, when it can be made exactly
/// and does not touch what was changed here (<see cref="OfficeMerge"/>), and the result is saved and uploaded
/// (<see cref="MergeIntoOpenAsync"/>). Otherwise it is left as before: sorted out once the document is closed.</item>
/// </list>
/// Both earlier versions are kept among the previous versions first. Off with Settings > Office documents (<see cref="AppOptions.UpdateOpenOffice"/>).
/// </summary>
public sealed partial class SyncEngine
{
    /// <summary>The open Office documents, from the tray app; null on the command line (an open file then waits, as before).</summary>
    public IOpenDocuments? OpenDocuments { get; init; }

    /// <summary>What was last tried for an open document and did not go through: not tried again for the same versions.</summary>
    private readonly Dictionary<string, (string Versions, DateTime Until)> _openTried = new(StringComparer.OrdinalIgnoreCase);

    private bool OpenOfficeHandles(string rel) => OpenDocuments != null && _options.UpdateOpenOffice && !DryRun && OfficeMerge.Handles(rel);

    /// <summary>The two versions, as far as an attempt depends on them.</summary>
    private static string VersionsOf(RemoteNode node, string path)
    {
        var info = new FileInfo(path);
        return $"{node.Md5 ?? node.Sha1 ?? node.ModifiedUtc.Ticks.ToString()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    private bool TriedAlready(string rel, string versions) =>
        _openTried.TryGetValue(rel, out var t) && t.Versions == versions && DateTime.UtcNow < t.Until;

    /// <summary>Not again for these versions: for a minute when it was "not now", until either version changes otherwise.</summary>
    private void Tried(string rel, string versions, bool later) =>
        _openTried[rel] = (versions, later ? DateTime.UtcNow.AddMinutes(1) : DateTime.MaxValue);

    /// <summary>
    /// The other side changed a file that is open here and unchanged here: the new version goes into the open document
    /// (closed, replaced, opened again). False when that is not for this file or did not happen; the caller then waits
    /// as before.
    /// </summary>
    private async Task<bool> IntoOpenDocumentAsync(RemoteNode node, string path, CycleStats stats, string why, CancellationToken ct)
    {
        var rel = node.RelPath;
        if (!OpenOfficeHandles(rel) || !_state.Entries.TryGetValue(rel, out var s) || s.Kind != EntryKind.File || s.Md5 == null) return false;
        var versions = VersionsOf(node, path);
        if (TriedAlready(rel, versions)) return false;
        var scratchDir = Path.Combine(AppPaths.DataDir, "merge");
        Directory.CreateDirectory(scratchDir);
        var tmp = Path.Combine(scratchDir, Guid.NewGuid().ToString("N") + Path.GetExtension(rel));
        try
        {
            await Tracked(SyncActivity.Direction.Down, rel, node.Size, () => _store.DownloadAsync(node, tmp, ct));
            var result = await OpenDocuments!.ReplaceAsync(Path.GetFullPath(path), () =>
            {
                // While the document is closed: only when the file is still what was last synced (no edit lost).
                if (!File.Exists(path) || !string.Equals(PathUtil.Md5Of(path), s.Md5, StringComparison.OrdinalIgnoreCase)) return false;
                try { VersionStore.Save(_pair, rel, path, _options); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { _log.Warn($"[{_pair.Name}] could not keep a copy of {rel} before replacing it: {ex.Message}"); }
                File.Move(tmp, path, overwrite: true);
                return true;
            }, ct);
            if (result.State != OpenDocState.Done)
            {
                if (result.State != OpenDocState.NotOpen) _log.Debug($"[{_pair.Name}] {rel}: the open document was not updated ({result.Why ?? result.State.ToString()})");
                Tried(rel, versions, result.State == OpenDocState.Later);
                return false;
            }
            if (result.Why != null) _log.Warn($"[{_pair.Name}] {rel}: the new version is in place, but {result.Why}");
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
        _openTried.Remove(rel);
        _doneThisCycle.Add(rel);
        stats.Downloaded++;
        ChangeTransferred(rel, path, stats);
        var pin = OnDemand && (InAppDir(path) || ParentPinned(path) || CloudFiles.IsPinned(File.GetAttributes(path)));
        Adopt(path, node.Id, pin);
        RecordFile(rel, node, path);
        _log.Info($"[{_pair.Name}] downloaded ({why}) into the open document: {rel} ({node.Size:N0} bytes)");
        Journal("downloaded", rel, node.Size, $"{why}; the open document was opened again with the new version (this computer's is among the previous versions)");
        return true;
    }

    /// <summary>
    /// Both sides changed a file that is open here: the other side's changes are made in the open document and the result
    /// uploaded. True when that was done, or is to be tried again shortly; false when it cannot be done for this file (the
    /// caller then leaves it until the document is closed, as before).
    /// </summary>
    private async Task<bool> MergeIntoOpenAsync(RemoteNode node, string rel, string path, Dictionary<string, RemoteNode> remote, CycleStats stats, CancellationToken ct)
    {
        if (!OpenOfficeHandles(rel) || node.Size > OfficeMerge.MaxBytes || !_state.Entries.TryGetValue(rel, out var s) || s.Kind != EntryKind.File || s.Md5 == null) return false;
        var full = Path.GetFullPath(path);
        var versions = VersionsOf(node, path);
        if (TriedAlready(rel, versions)) return false;

        // What the document shows must be in the file before it is compared.
        var saved = await OpenDocuments!.SaveAsync(full, ct);
        if (saved.State == OpenDocState.NotOpen)
        {
            if (OpenElsewhere(path)) return false; // in another program
            NeedsFollowUp = true;                  // closed meanwhile: the next cycle sees a closed file
            return true;
        }
        if (saved.State != OpenDocState.Done)
        {
            _log.Debug($"[{_pair.Name}] {rel}: changed on both sides and open; not merged now ({saved.Why})");
            Tried(rel, versions, later: true);
            return false;
        }

        var ancestor = await FindAncestorAsync(node, rel, s, remote, ct);
        if (ancestor == null)
        {
            _log.Info($"[{_pair.Name}] '{rel}' changed on both sides while open; its last synced version is unknown, so the other side's changes cannot be put into the open document");
            Tried(rel, versions, later: false);
            return false;
        }

        var scratchDir = Path.Combine(AppPaths.DataDir, "merge");
        Directory.CreateDirectory(scratchDir);
        var theirsPath = Path.Combine(scratchDir, Guid.NewGuid().ToString("N") + Path.GetExtension(rel));
        try
        {
            await Tracked(SyncActivity.Direction.Down, rel, node.Size, () => _store.DownloadAsync(node, theirsPath, ct));
            var ours = ReadShared(path);
            var oursMd5 = TextMerge.Md5Hex(ours);
            var plan = OfficeMerge.Plan(ancestor, ours, File.ReadAllBytes(theirsPath), rel);
            if (plan.Why != null)
            {
                _log.Info($"[{_pair.Name}] '{rel}' changed on both sides while open; the other side's changes are not put into the open document: {plan.Why}");
                Tried(rel, VersionsOf(node, path), later: false);
                return false;
            }
            // About to overwrite remotely: the remote must still be the version compared.
            var current = await _store.RefreshAsync(node, ct);
            if (current == null || !SameVersion(current, node)) { NeedsFollowUp = true; return true; }

            VersionStore.Save(_pair, rel, path, _options);       // this computer's version
            VersionStore.Save(_pair, rel, theirsPath, _options); // the other side's
            if (plan.Changes > 0)
            {
                var applied = await OpenDocuments.ApplyAsync(full, plan, theirsPath, oursMd5, ct);
                switch (applied.State)
                {
                    case OpenDocState.NotOpen:
                        NeedsFollowUp = true;
                        return true;
                    case OpenDocState.Later:
                        _log.Debug($"[{_pair.Name}] {rel}: the other side's changes wait ({applied.Why})");
                        Tried(rel, VersionsOf(node, path), later: true);
                        return false;
                    case OpenDocState.Failed:
                        _log.Warn($"[{_pair.Name}] {rel}: the other side's changes could not be put into the open document: {applied.Why}");
                        Tried(rel, VersionsOf(node, path), later: false);
                        return false;
                }
            }
            _openTried.Remove(rel);
            NoteUpload(rel, path);
            var fresh = await Tracked(SyncActivity.Direction.Up, rel, new FileInfo(path).Length, () => _store.UploadUpdateAsync(path, current, ct));
            remote[rel] = fresh;
            Uploaded(path, fresh.Id);
            RecordFile(rel, fresh, path);
            stats.Merged++;
            _log.Info($"[{_pair.Name}] merged into the open document (changed on both sides): {rel} ({plan})");
            Journal("merged", rel, new FileInfo(path).Length, $"changed here and on the other side; the other side's changes ({plan}) were made in the open document (the two earlier versions are among the previous versions)");
            return true;
        }
        finally
        {
            try { File.Delete(theirsPath); } catch { }
        }
    }

    /// <summary>
    /// The file's last synced content (md5 in the state): kept here (<see cref="MergeBase"/>), or from the remote's version
    /// history, also that of a file the remote one replaced. Null when none of them has it.
    /// </summary>
    private async Task<byte[]?> FindAncestorAsync(RemoteNode node, string rel, StateEntry s, Dictionary<string, RemoteNode> remote, CancellationToken ct)
    {
        var ancestor = MergeBase.Read(_pair, rel, s.Md5!);
        if (ancestor != null) return ancestor;
        try
        {
            ancestor = await _store.EarlierContentAsync(node, s.Md5!, ct);
            if (ancestor != null && string.Equals(TextMerge.Md5Hex(ancestor), s.Md5, StringComparison.OrdinalIgnoreCase)) return ancestor;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.Debug($"[{_pair.Name}] {rel}: no earlier version from the remote: {ex.Message}"); }
        // The remote file by this name is another one than the one last synced (the old one was moved away, e.g. into
        // a backup folder, and a new one written in its place): its own history starts afresh, but the old file may
        // still be around and hold the version looked for.
        if (!string.Equals(node.Id, s.DriveId, StringComparison.Ordinal)
            && remote.Values.FirstOrDefault(n => !n.IsFolder && string.Equals(n.Id, s.DriveId, StringComparison.Ordinal)) is { } replaced)
        {
            try
            {
                ancestor = await _store.EarlierContentAsync(replaced, s.Md5!, ct);
                if (ancestor != null && string.Equals(TextMerge.Md5Hex(ancestor), s.Md5, StringComparison.OrdinalIgnoreCase)) return ancestor;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.Debug($"[{_pair.Name}] {rel}: no earlier version from '{replaced.RelPath}': {ex.Message}"); }
        }
        return null;
    }
}
