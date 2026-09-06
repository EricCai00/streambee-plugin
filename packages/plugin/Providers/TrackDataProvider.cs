using System;
using System.Collections.Generic;
using System.Globalization;
using MusicBeePlugin.Providers;
using MusicBeePlugin.Models;
using MusicBeePlugin.Ffi;
using MusicBeePlugin.Utilities;

namespace MusicBeePlugin.Providers
{
    /// <summary>
    ///     Data provider implementation for track and now-playing operations.
    ///     Contains all MusicBee-specific API logic including bulk tag retrieval and query operations.
    /// </summary>
    public class TrackDataProvider : ITrackDataProvider
    {
        private static readonly string[] SearchFields = { "ArtistPeople", "Title" };

        // The now-playing list item field set (read in one bulk Library_GetFileTags
        // per windowed track). The V4 wire codec drops album/album_artist for
        // Android; both carry the full set so V6+ can surface them (#329/#196).
        private static readonly Plugin.MetaDataType[] NowPlayingFields =
        {
            Plugin.MetaDataType.Artist, Plugin.MetaDataType.Album,
            Plugin.MetaDataType.AlbumArtist, Plugin.MetaDataType.TrackTitle,
        };

        private readonly Plugin.MusicBeeApiInterface _api;

        public TrackDataProvider(Plugin.MusicBeeApiInterface api)
        {
            _api = api;
        }

        #region Now Playing Track Info

        public string GetNowPlayingFileUrl()
        {
            return _api.NowPlaying_GetFileUrl();
        }

        public TrackInfo GetNowPlayingTrackInfo()
        {
            // Use bulk API to get basic track info efficiently
            var fields = new[]
            {
                Plugin.MetaDataType.Artist,
                Plugin.MetaDataType.TrackTitle,
                Plugin.MetaDataType.Album,
                Plugin.MetaDataType.Year
            };

            var results = new string[fields.Length];
            var success = _api.NowPlaying_GetFileTags(fields, out results);

            // Raw values only: the V4 empty-field fallbacks (Unknown Artist/Album,
            // title -> file name) live in the Rust V4 wire codec now.
            return new TrackInfo
            {
                artist = SafeGetResult(success, results, 0),
                title = SafeGetResult(success, results, 1),
                album = SafeGetResult(success, results, 2),
                year = SafeGetResult(success, results, 3),
                path = GetNowPlayingFileUrl(),
            };
        }

        public TrackDetails GetNowPlayingTrackDetails()
        {
            return GetTrackDetails(useNowPlaying: true, sourceFileUrl: null);
        }

        public TrackDetails GetTrackDetailsForPath(string sourceFileUrl)
        {
            if (string.IsNullOrWhiteSpace(sourceFileUrl))
                return new TrackDetails();

            return GetTrackDetails(useNowPlaying: false, sourceFileUrl: sourceFileUrl);
        }

        private TrackDetails GetTrackDetails(bool useNowPlaying, string sourceFileUrl)
        {
            // Use bulk API to get comprehensive track details efficiently
            var metadataFields = new[]
            {
                Plugin.MetaDataType.AlbumArtist,
                Plugin.MetaDataType.Genre,
                Plugin.MetaDataType.TrackNo,
                Plugin.MetaDataType.TrackCount,
                Plugin.MetaDataType.DiscNo,
                Plugin.MetaDataType.DiscCount,
                Plugin.MetaDataType.Grouping,
                Plugin.MetaDataType.Publisher,
                Plugin.MetaDataType.RatingAlbum,
                Plugin.MetaDataType.Composer,
                Plugin.MetaDataType.Conductor,
                Plugin.MetaDataType.Comment,
                Plugin.MetaDataType.Encoder,
                Plugin.MetaDataType.OriginalArtist,
                // MusicBee exposes the Properties/Tags (2) "original album"
                // field through its OriginalTitle metadata type.
                Plugin.MetaDataType.OriginalTitle,
                Plugin.MetaDataType.OriginalYear,
                Plugin.MetaDataType.BeatsPerMin,
                Plugin.MetaDataType.Tempo,
                Plugin.MetaDataType.Mood,
                Plugin.MetaDataType.Occasion,
                Plugin.MetaDataType.Keywords,
                Plugin.MetaDataType.Language,
                Plugin.MetaDataType.Origin,
                // Custom 1/2 are user-labelled in MusicBee; StreamBee exposes
                // the labels used by the Properties/Tags (2) view.
                Plugin.MetaDataType.Custom1,
                Plugin.MetaDataType.Custom2,
                Plugin.MetaDataType.Custom3,
                Plugin.MetaDataType.Custom4,
                Plugin.MetaDataType.Custom5,
                Plugin.MetaDataType.Custom6,
                Plugin.MetaDataType.Custom7,
                Plugin.MetaDataType.Custom8
            };

            var metadataResults = new string[metadataFields.Length];
            var metadataSuccess = useNowPlaying
                ? _api.NowPlaying_GetFileTags(metadataFields, out metadataResults)
                : _api.Library_GetFileTags(sourceFileUrl, metadataFields, out metadataResults);

            // Raw values only; the empty-albumArtist -> "Unknown Artist" fallback
            // lives in the Rust V4 wire codec now.
            var details = new TrackDetails
            {
                albumArtist = string.Empty,
                genre = string.Empty,
                trackNo = string.Empty,
                trackCount = string.Empty,
                discNo = string.Empty,
                discCount = string.Empty,
                grouping = string.Empty,
                publisher = string.Empty,
                ratingAlbum = string.Empty,
                composer = string.Empty,
                conductor = string.Empty,
                comment = string.Empty,
                encoder = string.Empty,
                originalArtist = string.Empty,
                originalAlbum = string.Empty,
                originalYear = string.Empty,
                bpm = string.Empty,
                tempo = string.Empty,
                mood = string.Empty,
                occasion = string.Empty,
                keywords = string.Empty,
                language = string.Empty,
                origin = string.Empty,
                region = string.Empty,
                continent = string.Empty,
                custom3 = string.Empty,
                custom4 = string.Empty,
                custom5 = string.Empty,
                custom6 = string.Empty,
                custom7 = string.Empty,
                custom8 = string.Empty,
                volumeLeveling = string.Empty,
            };

            if (metadataSuccess && metadataResults.Length >= metadataFields.Length)
            {
                details.albumArtist = metadataResults[0].Cleanup();
                details.genre = metadataResults[1].Cleanup();
                details.trackNo = metadataResults[2].Cleanup();
                details.trackCount = metadataResults[3].Cleanup();
                details.discNo = metadataResults[4].Cleanup();
                details.discCount = metadataResults[5].Cleanup();
                details.grouping = metadataResults[6].Cleanup();
                details.publisher = metadataResults[7].Cleanup();
                details.ratingAlbum = metadataResults[8].Cleanup();
                details.composer = metadataResults[9].Cleanup();
                details.conductor = metadataResults[10].Cleanup();
                details.comment = metadataResults[11].Cleanup();
                details.encoder = metadataResults[12].Cleanup();
                details.originalArtist = metadataResults[13].Cleanup();
                details.originalAlbum = metadataResults[14].Cleanup();
                details.originalYear = metadataResults[15].Cleanup();
                details.bpm = metadataResults[16].Cleanup();
                details.tempo = metadataResults[17].Cleanup();
                details.mood = metadataResults[18].Cleanup();
                details.occasion = metadataResults[19].Cleanup();
                details.keywords = metadataResults[20].Cleanup();
                details.language = metadataResults[21].Cleanup();
                details.origin = metadataResults[22].Cleanup();
                details.region = metadataResults[23].Cleanup();
                details.continent = metadataResults[24].Cleanup();
                details.custom3 = metadataResults[25].Cleanup();
                details.custom4 = metadataResults[26].Cleanup();
                details.custom5 = metadataResults[27].Cleanup();
                details.custom6 = metadataResults[28].Cleanup();
                details.custom7 = metadataResults[29].Cleanup();
                details.custom8 = metadataResults[30].Cleanup();
            }

            // Get file properties (these use different API methods). Use the
            // library overload for an explicit path so local Android playback
            // does not accidentally read MusicBee's current file.
            Func<Plugin.FilePropertyType, string> getFileProperty = type => useNowPlaying
                ? _api.NowPlaying_GetFileProperty(type)
                : _api.Library_GetFileProperty(sourceFileUrl, type);
            details.kind = getFileProperty(Plugin.FilePropertyType.Kind).Cleanup();
            details.format = getFileProperty(Plugin.FilePropertyType.Format).Cleanup();
            details.size = getFileProperty(Plugin.FilePropertyType.Size).Cleanup();
            details.channels = getFileProperty(Plugin.FilePropertyType.Channels).Cleanup();
            details.sampleRate = getFileProperty(Plugin.FilePropertyType.SampleRate).Cleanup();
            details.bitrate = getFileProperty(Plugin.FilePropertyType.Bitrate).Cleanup();
            details.dateModified = getFileProperty(Plugin.FilePropertyType.DateModified).Cleanup();
            details.dateAdded = getFileProperty(Plugin.FilePropertyType.DateAdded).Cleanup();
            details.lastPlayed = getFileProperty(Plugin.FilePropertyType.LastPlayed).Cleanup();
            details.playCount = getFileProperty(Plugin.FilePropertyType.PlayCount).Cleanup();
            details.skipCount = getFileProperty(Plugin.FilePropertyType.SkipCount).Cleanup();
            details.duration = getFileProperty(Plugin.FilePropertyType.Duration).Cleanup();
            details.volumeLeveling = getFileProperty(Plugin.FilePropertyType.ReplayGainTrack).Cleanup();

            return details;
        }

        public PlaybackPositionResponse GetPlaybackPosition()
        {
            var current = _api.Player_GetPosition();
            var total = _api.NowPlaying_GetDuration();
            return new PlaybackPositionResponse { current = current, total = total };
        }

        #endregion

        #region Media Content

        public string GetNowPlayingArtwork()
        {
            return _api.NowPlaying_GetArtwork();
        }

        public string GetNowPlayingDownloadedArtwork()
        {
            return _api.ApiRevision >= 17 ? _api.NowPlaying_GetDownloadedArtwork() : string.Empty;
        }

        public string GetNowPlayingLyrics()
        {
            var lyrics = _api.NowPlaying_GetLyrics();

            if (!string.IsNullOrEmpty(lyrics))
                return lyrics;

            return _api.ApiRevision >= 17 ? _api.NowPlaying_GetDownloadedLyrics() : string.Empty;
        }

        #endregion

        #region Now Playing List Operations

        public string SearchNowPlayingList(string query, SearchSource searchSource)
        {
            var filter = XmlFilterHelper.CreateFilter(SearchFields, query, false, searchSource);
            if (!_api.NowPlayingList_QueryFiles(filter))
                return string.Empty;

            while (true)
            {
                var currentTrack = _api.NowPlayingList_QueryGetNextFile();
                if (string.IsNullOrEmpty(currentTrack))
                    break;

                // Use bulk API for efficiency - get both artist and title in one call
                var fields = new[] { Plugin.MetaDataType.Artist, Plugin.MetaDataType.TrackTitle };
                var results = new string[2];
                var success = _api.Library_GetFileTags(currentTrack, fields, out results);

                if (!success || results.Length < 2)
                    continue;

                var artist = results[0] ?? string.Empty;
                var title = results[1] ?? string.Empty;

                if (title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    artist.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    return currentTrack;
            }

            return null;
        }

        public IEnumerable<NowPlayingListTrack> GetNowPlayingListOrdered(int offset, int limit)
        {
            if (!_api.NowPlayingList_QueryFiles(null))
                yield break;

            // Walk the ordered sequence (current track forward) exactly as before,
            // but read tags ONLY inside the window [offset, offset+limit). Items
            // before the window advance the index cursor without a tag read, so a
            // page costs O(limit) tag reads, not O(list).
            var windowEnd = limit > 0 ? (long)offset + limit : long.MaxValue;
            var position = 1;
            var itemIndex = _api.NowPlayingList_GetCurrentIndex();
            while (position <= windowEnd)
            {
                var trackPath = _api.NowPlayingList_GetListFileUrl(itemIndex);
                if (string.IsNullOrEmpty(trackPath))
                    break;

                if (position > offset)
                {
                    var success = _api.Library_GetFileTags(trackPath, NowPlayingFields, out var results);
                    // Raw values; the empty title -> file name fallback lives in the
                    // Rust V4 wire codec now. position is the actual list index.
                    yield return new NowPlayingListTrack
                    {
                        artist = SafeGetResult(success, results, 0),
                        album = SafeGetResult(success, results, 1),
                        album_artist = SafeGetResult(success, results, 2),
                        title = SafeGetResult(success, results, 3),
                        position = itemIndex,
                        path = trackPath
                    };
                }

                itemIndex = _api.NowPlayingList_GetNextIndex(position);
                position++;
            }
        }

        public IEnumerable<NowPlayingListTrack> GetNowPlayingListPage(int offset, int limit)
        {
            if (!_api.NowPlayingList_QueryFiles(null))
                yield break;

            // Advance the list cursor sequentially, but read tags ONLY inside the
            // window [offset, offset+limit). Skipped items still pull the (cheap)
            // path string to move the cursor; the expensive tag read is bounded to
            // the page. Ordering is sequential (Android variant).
            var windowEnd = limit > 0 ? (long)offset + limit : long.MaxValue;
            var position = 1;
            while (position <= windowEnd)
            {
                var trackPath = _api.NowPlayingList_QueryGetNextFile();
                if (string.IsNullOrEmpty(trackPath))
                    break;

                if (position > offset)
                {
                    var success = _api.Library_GetFileTags(trackPath, NowPlayingFields, out var results);
                    // Raw values; the V4 empty-artist -> "Unknown Artist" and empty
                    // title -> file name fallbacks live in the Rust V4 wire codec.
                    yield return new NowPlayingListTrack
                    {
                        artist = SafeGetResult(success, results, 0),
                        album = SafeGetResult(success, results, 1),
                        album_artist = SafeGetResult(success, results, 2),
                        title = SafeGetResult(success, results, 3),
                        position = position,
                        path = trackPath
                    };
                }

                position++;
            }
        }

        public int GetNowPlayingListCount()
        {
            // Paths-only enumeration - the whole list's URLs in one call, no tag
            // reads - just for the page's reported total.
            return _api.NowPlayingList_QueryFilesEx(null, out var files) && files != null
                ? files.Length
                : 0;
        }

        #endregion

        #region Rating Operations

        public string GetNowPlayingRating()
        {
            var currentTrack = _api.NowPlaying_GetFileUrl();
            if (string.IsNullOrEmpty(currentTrack))
                return string.Empty;

            var rating = _api.Library_GetFileTag(currentTrack, Plugin.MetaDataType.Rating);

            // Convert decimal separator to dots for consistency
            var decimalSeparator = Convert.ToChar(CultureInfo.CurrentCulture.NumberFormat
                .NumberDecimalSeparator, CultureInfo.InvariantCulture);
            return rating.Replace(decimalSeparator, '.');
        }

        public bool SetNowPlayingRating(string rating)
        {
            var currentTrack = _api.NowPlaying_GetFileUrl();
            if (string.IsNullOrEmpty(currentTrack))
                return false;

            try
            {
                var decimalSeparator = Convert.ToChar(CultureInfo.CurrentCulture
                    .NumberFormat.NumberDecimalSeparator, CultureInfo.InvariantCulture);
                rating = rating.Replace('.', decimalSeparator);

                if (!float.TryParse(rating, out var fRating))
                    fRating = -1;

                // Only set rating if it's valid (0-5) or empty string
                if ((fRating >= 0 && fRating <= 5) || rating == "")
                {
                    var value = rating == ""
                        ? rating.ToString(CultureInfo.CurrentCulture)
                        : fRating.ToString(CultureInfo.CurrentCulture);

                    var success = _api.Library_SetFileTag(currentTrack, Plugin.MetaDataType.Rating, value);
                    if (!success) return false;

                    var commitSuccess = _api.Library_CommitTagsToFile(currentTrack);
                    _api.Player_GetShowRatingTrack(); // Returns void - refresh UI
                    _api.MB_RefreshPanels(); // Returns void - refresh UI
                    return commitSuccess;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region Last.fm Operations

        public LastfmStatus GetNowPlayingLastfmStatus()
        {
            var apiReply = _api.NowPlaying_GetFileTag(Plugin.MetaDataType.RatingLove);
            if (apiReply.Equals("L", StringComparison.Ordinal) ||
                apiReply.Equals("lfm", StringComparison.Ordinal) ||
                apiReply.Equals("Llfm", StringComparison.Ordinal))
                return LastfmStatus.Love;
            if (apiReply.Equals("B", StringComparison.Ordinal) ||
                apiReply.Equals("Blfm", StringComparison.Ordinal))
                return LastfmStatus.Ban;
            return LastfmStatus.Normal;
        }

        public bool SetNowPlayingLastfmStatus(LastfmStatus status)
        {
            var fileUrl = _api.NowPlaying_GetFileUrl();
            string tagValue;

            switch (status)
            {
                case LastfmStatus.Love:
                    tagValue = "L";
                    break;
                case LastfmStatus.Ban:
                    tagValue = "B";
                    break;
                case LastfmStatus.Normal:
                    tagValue = string.Empty;
                    break;
                default:
                    return false;
            }

            if (!_api.Library_SetFileTag(fileUrl, Plugin.MetaDataType.RatingLove, tagValue))
                return false;

            var committed = _api.Library_CommitTagsToFile(fileUrl);
            if (committed)
                _api.MB_RefreshPanels();
            return committed;
        }

        #endregion

        #region Tag Operations

        public bool SetTrackTag(string fileUrl, string tagName, string value)
        {
            var metadataType = GetMetaDataTypeFromTagName(tagName);
            if (metadataType == null)
                return false;

            return _api.Library_SetFileTag(fileUrl, metadataType.Value, value);
        }

        public bool CommitTrackTags(string fileUrl)
        {
            return _api.Library_CommitTagsToFile(fileUrl);
        }

        #endregion

        #region Helper Methods

        /// <summary>
        ///     Safely retrieves a result from a string array with bounds checking.
        /// </summary>
        private static string SafeGetResult(bool success, string[] results, int index)
        {
            return success && results != null && results.Length > index
                ? results[index]
                : string.Empty;
        }

        private static Plugin.MetaDataType? GetMetaDataTypeFromTagName(string tagName)
        {
            switch (tagName)
            {
                case "TrackTitle":
                    return Plugin.MetaDataType.TrackTitle;
                case "Artist":
                    return Plugin.MetaDataType.Artist;
                case "Album":
                    return Plugin.MetaDataType.Album;
                case "AlbumArtist":
                    return Plugin.MetaDataType.AlbumArtist;
                case "Genre":
                    return Plugin.MetaDataType.Genre;
                case "Year":
                    return Plugin.MetaDataType.Year;
                case "Composer":
                    return Plugin.MetaDataType.Composer;
                case "Comment":
                    return Plugin.MetaDataType.Comment;
                case "Lyrics":
                    return Plugin.MetaDataType.Lyrics;
                default:
                    return null;
            }
        }

        #endregion
    }
}
