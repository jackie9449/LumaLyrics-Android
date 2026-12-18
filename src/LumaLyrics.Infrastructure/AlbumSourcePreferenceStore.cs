using LumaLyrics.Core;

namespace LumaLyrics.Infrastructure;

public sealed partial class TranslationRepository
{
    readonly bool albumsAvailable, appliedAvailable;
    const string AlbumSchema = """
        CREATE TABLE IF NOT EXISTS AlbumAppliedTranslations(Fingerprint TEXT NOT NULL,SourceHash TEXT NOT NULL,
            Revision TEXT NOT NULL,AlbumKey TEXT NOT NULL,Source TEXT NOT NULL,AppliedUtc TEXT NOT NULL,PRIMARY KEY(Fingerprint,SourceHash));
        CREATE TABLE IF NOT EXISTS AlbumSourcePreferences(AlbumKey TEXT PRIMARY KEY,PreferenceId TEXT NOT NULL,
            Album TEXT NOT NULL,Artist TEXT NOT NULL,AppleAlbumId INTEGER NULL,LyricsSource TEXT NULL,
            LyricsGeneration INTEGER NOT NULL DEFAULT 0,TranslationSource TEXT NULL,TranslationGeneration INTEGER NOT NULL DEFAULT 0,UpdatedUtc TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS AlbumSourceKnownTracks(AlbumKey TEXT NOT NULL,Fingerprint TEXT NOT NULL,
            DurationBucket INTEGER NOT NULL,DurationMs REAL NULL,PRIMARY KEY(AlbumKey,Fingerprint,DurationBucket));
        CREATE TABLE IF NOT EXISTS AlbumSourceAttempts(AlbumKey TEXT NOT NULL,PreferenceId TEXT NOT NULL,
            Fingerprint TEXT NOT NULL,DurationBucket INTEGER NOT NULL,DurationMs REAL NULL,Slot TEXT NOT NULL,
            OriginalHash TEXT NOT NULL,Generation INTEGER NOT NULL,PRIMARY KEY(AlbumKey,Fingerprint,DurationBucket,Slot,OriginalHash));
        CREATE INDEX IF NOT EXISTS AlbumKnownFingerprint ON AlbumSourceKnownTracks(Fingerprint);
        """;

    void RemoveAlbumTranslation(Track track, string hash) =>
        Execute("DELETE FROM AlbumAppliedTranslations WHERE Fingerprint=$f AND SourceHash=$h",
            ("$f", TrackMetadata.FromAppleSession(track).Fingerprint), ("$h", hash));

    public bool IsAlbumAppliedTranslation(Track track, LyricsDocument original, string? revision)
    {
        if (!appliedAvailable || string.IsNullOrEmpty(revision)) return false;
        using var q = Command("""
            SELECT 1 FROM AlbumAppliedTranslations a JOIN Translations t USING(Fingerprint,SourceHash,Revision)
            WHERE Fingerprint=$f AND SourceHash=$h AND Revision=$r AND Manual=1
            """, ("$f", TrackMetadata.FromAppleSession(track).Fingerprint), ("$h", TranslationAlignment.Hash(original.Raw)), ("$r", revision));
        return q.ExecuteScalar() != null;
    }

    public IReadOnlyList<AlbumSourcePreference> GetAllPreferences()
    {
        List<AlbumSourcePreference> list = [];
        if (!albumsAvailable) return list;
        using var q = Command("""
            SELECT AlbumKey,PreferenceId,Album,Artist,AppleAlbumId,LyricsSource,LyricsGeneration,
                TranslationSource,TranslationGeneration,UpdatedUtc FROM AlbumSourcePreferences ORDER BY UpdatedUtc DESC
            """);
        using var r = q.ExecuteReader();
        AlbumLyricSource? Source(int i) => r.IsDBNull(i) ? null : Enum.Parse<AlbumLyricSource>(r.GetString(i));
        while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.IsDBNull(4) ? null : r.GetInt64(4), Source(5), r.GetInt64(6), Source(7), r.GetInt64(8),
            DateTimeOffset.Parse(r.GetString(9))));
        return list;
    }

    internal static bool ArtistMatch(string artist, string actual)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(actual)) return false;
        var main = NetEaseReleaseCreditEvidence.WithoutFeaturing(artist);
        return MatchRules.Normalize(artist) == MatchRules.Normalize(actual) ||
            MatchRules.ArtistCreditsCover(artist, actual, 2) || MatchRules.ArtistCreditsCover(main, actual, 2);
    }

    public AlbumSourcePreference? FindForTrack(Track raw) => Resolve(TrackMetadata.FromAppleSession(raw), null, out _);

    AlbumSourcePreference? Resolve(Track t, long? appleId, out bool ambiguous)
    {
        ambiguous = false;
        if (!albumsAvailable || string.IsNullOrWhiteSpace(t.Album)) return null;
        var all = GetAllPreferences();
        if (appleId is > 0 && all.FirstOrDefault(p => p.AppleAlbumId == appleId) is {} exact) return exact;
        var possible = all.Where(p => (appleId == null || p.AppleAlbumId == null) &&
            MatchRules.CatalogAlbumMatches(p.Album, t.Album)).ToArray();
        var known = new Dictionary<string,List<double?>>();
        using var q = Command("SELECT AlbumKey,DurationMs FROM AlbumSourceKnownTracks WHERE Fingerprint=$f", ("$f", t.Fingerprint));
        using (var r = q.ExecuteReader())
            while (r.Read())
            {
                var key = r.GetString(0);
                if (!known.ContainsKey(key)) known[key] = [];
                known[key].Add(r.IsDBNull(1) ? null : r.GetDouble(1));
            }
        List<AlbumSourcePreference> hits = [], fallback = [];
        foreach (var p in possible)
        {
            if (!known.TryGetValue(p.AlbumKey, out var times))
            {
                if (ArtistMatch(p.Artist,t.Artist)) fallback.Add(p);
                continue;
            }
            var matches = times.Where(d => AlbumSourceInfo.Compatible(d,t.DurationMs)).ToArray();
            if (matches.Length > 1 && (t.DurationMs is not > 0 || matches.Any(d => d == null) ||
                matches.Max() - matches.Min() > 5000)) { ambiguous = true; return null; }
            if (matches.Length > 0) hits.Add(p);
        }
        if (hits.Count == 0) hits = fallback;
        ambiguous = hits.Count > 1;
        return hits.Count == 1 ? hits[0] : null;
    }

    public AlbumSourcePreference UpsertPreference(Track seedTrack, AlbumCatalogResult? appleAlbum,
        AlbumLyricSource? lyricsSource, AlbumLyricSource? translationSource, bool updateLyrics, bool updateTranslation)
    {
        using var tx = db.BeginTransaction(deferred:false);
        var p = UpsertCore(seedTrack, appleAlbum, lyricsSource, translationSource, updateLyrics, updateTranslation);
        tx.Commit();
        return p;
    }

    AlbumSourcePreference UpsertCore(Track seed, AlbumCatalogResult? catalog, AlbumLyricSource? lyrics,
        AlbumLyricSource? translation, bool setLyrics, bool setTranslation)
    {
        seed = TrackMetadata.FromAppleSession(seed);
        if (string.IsNullOrWhiteSpace(seed.Album) || setTranslation && translation == AlbumLyricSource.Lrclib)
            throw new ArgumentException(nameof(seed));
        long? id = catalog?.AlbumId is > 0 ? catalog.AlbumId : null;
        var previous = Resolve(seed, id, out var ambiguous);
        if (ambiguous) throw new InvalidDataException("专辑匹配不唯一。");
        var artist = string.IsNullOrWhiteSpace(catalog?.Artist) ? seed.Artist : catalog.Artist;
        var key = previous?.AlbumKey ?? (id != null ? $"apple:{id}" :
            $"local:{MatchRules.Normalize(artist)}|{MatchRules.Normalize(seed.Album)}");
        if (previous == null && GetAllPreferences().Any(p => p.AlbumKey == key))
            key += ":" + Guid.NewGuid().ToString("N");
        var p = new AlbumSourcePreference(key, previous?.PreferenceId ?? Guid.NewGuid().ToString("N"),
            previous?.Album ?? seed.Album, catalog == null ? previous?.Artist ?? artist : artist, id ?? previous?.AppleAlbumId,
            setLyrics ? lyrics : previous?.LyricsSource, (previous?.LyricsGeneration ?? 0) + (setLyrics ? 1 : 0),
            setTranslation ? translation : previous?.TranslationSource, (previous?.TranslationGeneration ?? 0) + (setTranslation ? 1 : 0),
            DateTimeOffset.UtcNow);
        Execute("INSERT OR REPLACE INTO AlbumSourcePreferences VALUES($k,$i,$a,$r,$id,$l,$lg,$t,$tg,$u)",
            ("$k",key),("$i",p.PreferenceId),("$a",p.Album),("$r",p.Artist),("$id",p.AppleAlbumId),
            ("$l",p.LyricsSource?.ToString()),("$lg",p.LyricsGeneration),("$t",p.TranslationSource?.ToString()),
            ("$tg",p.TranslationGeneration),("$u",p.UpdatedUtc.ToString("O")));
        foreach (var raw in (catalog?.Tracks ?? []).Prepend(seed))
        {
            var t = TrackMetadata.FromAppleSession(raw);
            Execute("INSERT OR REPLACE INTO AlbumSourceKnownTracks VALUES($k,$f,$b,$d)",
                ("$k",key),("$f",t.Fingerprint),("$b",AlbumSourceInfo.DurationBucket(t.DurationMs)),("$d",t.DurationMs));
        }
        return p;
    }

    internal void RegisterDirectory(AlbumSourcePreference p, AlbumCatalogResult album)
    {
        using var tx = db.BeginTransaction(deferred:false);
        if (!GetAllPreferences().Contains(p)) return;
        Execute("UPDATE AlbumSourcePreferences SET AppleAlbumId=$id WHERE PreferenceId=$i",
            ("$id",album.AlbumId),("$i",p.PreferenceId));
        foreach (var raw in album.Tracks)
        {
            var t = TrackMetadata.FromAppleSession(raw);
            Execute("INSERT OR REPLACE INTO AlbumSourceKnownTracks VALUES($k,$f,$b,$d)",
                ("$k",p.AlbumKey),("$f",t.Fingerprint),("$b",AlbumSourceInfo.DurationBucket(t.DurationMs)),("$d",t.DurationMs));
        }
        tx.Commit();
    }

    public void ClearPreference(string albumKey)
    {
        using var tx = db.BeginTransaction(deferred:false);
        Execute("""
            DELETE FROM AlbumSourceKnownTracks WHERE AlbumKey=$k;
            DELETE FROM AlbumSourceAttempts WHERE AlbumKey=$k;
            DELETE FROM AlbumSourcePreferences WHERE AlbumKey=$k;
            """, ("$k",albumKey));
        tx.Commit();
    }

    public void RecordIndividualOverride(Track track, bool lyricsSlot, string? translationOriginalHash)
    {
        using var tx = db.BeginTransaction(deferred:false);
        if (FindForTrack(track) is {} p)
        {
            if (lyricsSlot) MarkAttempt(p,track,null);
            if (!string.IsNullOrEmpty(translationOriginalHash)) MarkAttempt(p,track,translationOriginalHash);
        }
        tx.Commit();
    }

    // A null hash identifies the lyrics slot. Translation attempts belong to one exact original.
    public bool HasAttempt(AlbumSourcePreference p, Track track, string? originalHash)
    {
        if (!albumsAvailable) return false;
        track = TrackMetadata.FromAppleSession(track);
        using var q = Command("""
            SELECT 1 FROM AlbumSourceAttempts WHERE AlbumKey=$k AND PreferenceId=$i AND Fingerprint=$f
            AND Slot=$s AND OriginalHash=$h AND Generation=$g AND DurationBucket=$b
            """, ("$k",p.AlbumKey),("$i",p.PreferenceId),("$f",track.Fingerprint),
            ("$s",originalHash == null ? "Lyrics":"Translation"),("$h",originalHash ?? ""),
            ("$g",originalHash == null ? p.LyricsGeneration:p.TranslationGeneration),
            ("$b",AlbumSourceInfo.DurationBucket(track.DurationMs)));
        return q.ExecuteScalar() != null;
    }

    public void MarkAttempt(AlbumSourcePreference p, Track track, string? originalHash)
    {
        track = TrackMetadata.FromAppleSession(track);
        Execute("""
            INSERT OR REPLACE INTO AlbumSourceAttempts SELECT $k,$i,$f,$b,$d,$s,$h,$g
            WHERE EXISTS(SELECT 1 FROM AlbumSourcePreferences WHERE AlbumKey=$k AND PreferenceId=$i
            AND (CASE WHEN $s='Lyrics' THEN LyricsGeneration ELSE TranslationGeneration END)=$g)
            """, ("$k",p.AlbumKey),("$i",p.PreferenceId),("$f",track.Fingerprint),
            ("$s",originalHash == null ? "Lyrics":"Translation"),("$h",originalHash ?? ""),
            ("$g",originalHash == null ? p.LyricsGeneration:p.TranslationGeneration),
            ("$b",AlbumSourceInfo.DurationBucket(track.DurationMs)),("$d",track.DurationMs));
    }
}
