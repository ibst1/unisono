namespace Unisono;

// Suggestions of what to ignore (see IgnoreAdvisor): worked out on local scans, at most every SuggestInterval unless
// asked for afresh. What Unisono is sure of is left out on its own; the rest waits quietly on the pair's card.
public sealed partial class SyncEngine
{
    public static readonly TimeSpan SuggestInterval = TimeSpan.FromMinutes(15);
    private readonly IgnoreAdvisor _advisor = new();
    private DateTime _lastSuggestUtc = DateTime.MinValue;

    /// <summary>The latest suggestions; replaced (never changed) when worked out again, which bumps <see cref="SuggestionsVersion"/>.</summary>
    public List<IgnoreSuggestion> Suggestions { get; private set; } = new();
    public int SuggestionsVersion { get; private set; }

    /// <summary>Work the suggestions out again on the next local scan, whatever the interval says.</summary>
    public void SuggestAgain() => _lastSuggestUtc = DateTime.MinValue;

    private void Advise(Dictionary<string, LocalItem> local)
    {
        if (DryRun) return;
        if (DateTime.UtcNow - _lastSuggestUtc < SuggestInterval) return;
        _lastSuggestUtc = DateTime.UtcNow;
        List<IgnoreSuggestion> found;
        try { found = _advisor.Suggest(_root, local, _pair.SuggestOk, _log); }
        catch (Exception ex) { _log.Warn($"[{_pair.Name}] could not work out what to suggest ignoring: {Log.Text(ex)}"); return; }
        // Asking every quarter of an hour about build output and caches was a chore (2026-10-29): what is ticked in
        // advance goes into .unisonoignore without asking, except log files, which may be an instrument's record.
        var sure = found.SelectMany(s => s.Patterns).Where(p => p.Recommended && !IgnoreAdvisor.AskFirst(p.Pattern)).Select(p => p.Pattern).ToList();
        if (sure.Count > 0)
        {
            try
            {
                var added = IgnoreFile.AddPatterns(_root, sure, $"left out by Unisono {DateTime.Now:yyyy-MM-dd} (rebuildable or temporary)");
                if (added.Count > 0) _log.Info($"[{_pair.Name}] now ignored (rebuildable or temporary): {string.Join(", ", added)}");
                found = found.Select(s => s with { Patterns = s.Patterns.Where(p => !sure.Contains(p.Pattern)).ToList() })
                    .Where(s => s.Patterns.Count > 0).ToList();
            }
            catch (Exception ex) { _log.Warn($"[{_pair.Name}] could not add to {IgnoreRules.FileName}: {Log.Text(ex)}"); }
        }
        Suggestions = found;
        SuggestionsVersion++;
    }
}
