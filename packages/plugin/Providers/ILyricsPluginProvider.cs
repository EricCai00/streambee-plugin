namespace MusicBeePlugin.Providers
{
    /// <summary>
    ///     Retrieves lyrics by calling enabled MusicBee lyrics-retrieval plugins directly.
    /// </summary>
    public interface ILyricsPluginProvider
    {
        LyricsPluginLookup GetLyricsForTrack(string trackPath);
    }

    /// <summary>
    ///     Snapshot of an asynchronous lyrics-plugin lookup.
    /// </summary>
    public sealed class LyricsPluginLookup
    {
        public static readonly LyricsPluginLookup NotFound = new LyricsPluginLookup(string.Empty, false);
        public static readonly LyricsPluginLookup Pending = new LyricsPluginLookup(string.Empty, true);

        public LyricsPluginLookup(string lyrics, bool isPending)
        {
            Lyrics = lyrics ?? string.Empty;
            IsPending = isPending;
        }

        public string Lyrics { get; }
        public bool IsPending { get; }
    }
}
