namespace LumaLyrics.Infrastructure;

public sealed record LibraryWorkspaceFilter(string Search="",int Quick=0,LibraryOriginalState? Original=null,LibraryChineseState? Chinese=null,
    LibraryCoverState? Cover=null,bool? Cooling=null)
{
    public bool Matches(LibraryManagedSong row)
    {
        var s=row.Status;
        if(Original is {} original && s.Original!=original || Chinese is {} chinese && s.Chinese!=chinese ||
            Cover is {} cover && s.Cover!=cover || Cooling is {} cooling && s.IsCoolingDown!=cooling)return false;
        if(!(Quick switch
        {
            1=>s.Original is not (LibraryOriginalState.Ready or LibraryOriginalState.Instrumental),
            2=>s.Chinese==LibraryChineseState.Missing,3=>s.Chinese==LibraryChineseState.Partial,
            4=>s.Chinese==LibraryChineseState.Outdated,5=>s.Chinese is LibraryChineseState.Complete or LibraryChineseState.Partial,
            6=>s.HasOnlyStaticLyrics,_=>true
        }))return false;
        var metadata=row.Track.Title+" "+row.Track.Artist+" "+row.Track.Album;
        return Search.Split((char[]?)null,StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
            .All(term=>metadata.Contains(term,StringComparison.CurrentCultureIgnoreCase));
    }
}
