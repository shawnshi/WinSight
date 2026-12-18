namespace WinSight.Infrastructure.Search;

public sealed class SearchStageTrace
{
    public double LifecycleWaitMs { get; set; }
    public double ReadGateWaitMs { get; set; }
    public double SnapshotMs { get; set; }
    public string HeaderSource { get; set; } = "none";
    public double HeaderLoadMs { get; set; }
    public double VectorLoadMs { get; set; }
    public bool WordCacheHit { get; set; }
    public bool LexicalChannelCacheHit { get; set; }
    public double FindWordsMs { get; set; }
    public string FindWordsBranch { get; set; } = "none";
    public bool LexBinPresent { get; set; }
    public bool LexBinSingleGateBlocked { get; set; }
    public int TermCount { get; set; }
    public double CoverageMs { get; set; }
    public double AnchorHydrateMs { get; set; }
    public double EmbedMs { get; set; }
    public double AnnMs { get; set; }
    public double Hydrate1Ms { get; set; }
    public double Hydrate2Ms { get; set; }
    public int HydrateSegCount { get; set; }
    public double RerankMs { get; set; }
    public double TotalMs { get; set; }
}

public static class SearchDiagnosticsContext
{
    private static readonly AsyncLocal<SearchStageTrace?> CurrentTrace = new();

    public static SearchStageTrace? Current => CurrentTrace.Value;

    public static Scope BeginScope(out SearchStageTrace trace)
    {
        var previous = CurrentTrace.Value;
        trace = new SearchStageTrace();
        CurrentTrace.Value = trace;
        return new Scope(previous);
    }

    public readonly struct Scope : IDisposable
    {
        private readonly SearchStageTrace? previous;

        internal Scope(SearchStageTrace? previous)
        {
            this.previous = previous;
        }

        public void Dispose()
        {
            CurrentTrace.Value = previous;
        }
    }
}
