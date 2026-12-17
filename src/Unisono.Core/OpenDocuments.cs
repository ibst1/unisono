namespace Unisono;

public enum OpenDocState
{
    /// <summary>Not open in Word, Excel or PowerPoint (perhaps in another program, or closed meanwhile).</summary>
    NotOpen,
    Done,
    /// <summary>Not now (unsaved changes, a slide show, Office busy with a dialog): tried again in a later cycle.</summary>
    Later,
    /// <summary>Cannot be done in the open document; the document is as it was.</summary>
    Failed,
}

public sealed record OpenDocResult(OpenDocState State, string? Why = null)
{
    public static readonly OpenDocResult NotOpen = new(OpenDocState.NotOpen);
    public static readonly OpenDocResult Done = new(OpenDocState.Done);
    public static OpenDocResult Later(string why) => new(OpenDocState.Later, why);
    public static OpenDocResult Failed(string why) => new(OpenDocState.Failed, why);
}

/// <summary>
/// Word, Excel and PowerPoint documents open on this computer, reached by the tray app (through Office's own object
/// model). The sync engine uses it for a synced file that is open while a new version comes in (see
/// SyncEngine.OpenOffice.cs). Paths are full paths. Every call is answered on Office's terms: it never saves or closes
/// a document with changes nobody saved, and leaves a document as it was when something does not go through.
/// </summary>
public interface IOpenDocuments
{
    /// <summary>
    /// The document has no unsaved changes: it is closed, <paramref name="swap"/> puts the new version in its place
    /// (false: it did not, the file was changed meanwhile), and it is opened again where it was (slide, sheet, cell, place
    /// in the text). Later while it has unsaved changes or a slide show of it runs.
    /// </summary>
    Task<OpenDocResult> ReplaceAsync(string path, Func<bool> swap, CancellationToken ct);

    /// <summary>Saves the document's unsaved changes, so that the file is what the document shows.</summary>
    Task<OpenDocResult> SaveAsync(string path, CancellationToken ct);

    /// <summary>
    /// Makes <paramref name="plan"/>'s changes in the open document and saves it, when the file is still the one with
    /// md5 <paramref name="md5"/> and nothing is unsaved; <paramref name="otherVersion"/> is the other computer's file
    /// (slides are taken from it). When a change does not go through, the document is opened again as it was saved.
    /// </summary>
    Task<OpenDocResult> ApplyAsync(string path, OfficePlan plan, string otherVersion, string md5, CancellationToken ct);
}
