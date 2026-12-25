Change Log
---------
# Versions

## Unreleased

## 2.5.0-dev1 - 2026/12/25

### Added
- Added a versioned HTTP API for playlist folders, creation, membership, ordering and track tags. Writes check library membership and the caller's starting values. LAN access to this API requires a separately configured token.

## 2.4.1 - 2026/12/14

### Fixed
- Lets StreamBee read and save the MusicBee star rating of the exact track streamed to the phone. ([#2](https://github.com/EricCai00/streambee/issues/2))

## 2.4.0 - 2026/10/23

### Added
- Includes MusicBee Language metadata in library track responses for StreamBee's optional Language library view.
- Includes MusicBee's Sort Album Artist value as `sort_album_artist` for optional artist grouping, preserving the original artist, album artist and album fields.

### Changed
- Refreshes persisted track and album-track metadata caches after upgrading so unchanged music files receive the new fields, while preserving compatibility with existing clients.
- Supports the configured local .NET SDK in the release build script and documents local packaging and publishing.

## 2.3.0 - 2026/09/03
### Added
- Adds the `playlistaddtrack` command so StreamBee can append a selected track to a MusicBee playlist.

### Changed
- Keeps playlist additions and player loved-state changes synchronized with MusicBee through the plugin command service.

## 2.2.0 - 2026/09/02
### Added
- Adds MusicBee `RatingLove` metadata to browsed and album track payloads for read-only list markers.
- Serves locally available MusicBee artist thumbnails and pictures to StreamBee from the companion HTTP service.
- Expands track-details responses with conductor, original-release fields, BPM, tempo, mood, language, location, custom fields, ReplayGain, and other MusicBee metadata.
- Accepts an exact MusicBee file path in track-details requests so StreamBee phone playback receives metadata for the requested library item.

### Changed
- Includes genre and year metadata in album-track responses and versions the affected track caches so existing libraries refresh the new fields.
- Updates the documented protocol and generated native bridge types for the expanded track-details payload.

## 2.1.0 - 2026/08/30
### Added
- Adds MusicBee Genre Category metadata to genre browsing responses.
- Adds access to synchronized, unsynchronized, cached, and supported provider-supplied lyrics for StreamBee phone playback.
- Adds completed-play reporting so StreamBee can update MusicBee Play Count and Last Played, with an explicit optional Last.fm scrobble flag.
- Allows the audio server to expose local files referenced by MusicBee playlists even when they are outside the main library.

### Changed
- Renames the user-facing plugin, settings, installer, and release branding to StreamBee Plugin while retaining compatible file and protocol identifiers.
- Refreshes and validates the library/playlist stream allow-list without letting malformed paths block the remaining collection.
- Versions the cached genre payload and requires all browse lists before treating the browse cache as warm.
- Improves byte-range streaming and detects MP4/M4A containers hidden behind a leading ID3 tag.
- De-duplicates asynchronous lyrics-provider lookups and asks the Android client to retry while a provider result is pending.

### Fixed
- Prevents a missing or partially written MusicBee Genre Category mapping from breaking genre browsing.
- Avoids opening a Last.fm login flow when app playback reporting is requested without a configured MusicBee Last.fm account.

## 2.0.0 - 2026/08/16
### Added
- Adds the streaming data path used by StreamBee to play MusicBee library tracks on the Android device.
- Adds track year metadata to library responses so clients can sort albums and tracks by year.
- Adds on-demand track lyrics and favorite-state operations for local playback.

### Changed
- Extends the library and cover services to support the on-device playback workflow while preserving MusicBee remote-control behavior for other clients.
- Updates the generated native bridge DTOs and protocol track payload with the optional `year` field.

## 1.4.1 - 2021/06/12
### Changed
- Introduces state persistence for the cover caching mechanism to improve performance.

### Added
- Adds a button in the control panel to allow for easy cache invalidation.

## 1.4.0
### Changed
- Fixes status displaying as stopped when range filtering is active.
- Adds pagination to the radio station api
- Adds support for different behavior on different client platforms (Android/iOS)
- Fixes repeat one functionality.
- Fixes issue with lyrics initialization on direct request.
- Fixes off by one now playing play on Android clients
- Adds Album Artist info to `nowplayinglist` and `libraryalbumtracks` commands.

### Added
- Adds support for requesting list of Album Artists instead of Artists.
- Adds support for shuffle/non-shuffle play all command. 
- Adds support for Album covers.

## 1.3.0-ios
### Changed
- Adds disk number to `libraryalbumtracks`.

### Added
- Introduces tag manipulation command.

## 1.2.1-ios
### Changed
- Introduces ordering into the now playing list and a limit of 100 entries.

## 1.2.0-ios
### Changed
- Allows the reset of a track's rating by sending an empty string.

### Added
- Introduces support for playing track details.

## 1.1.0
- Adds a check to avoid a case where invalid characters in the tags would result in a sync failure.
- Adds a proper socket checker to update the status.
- Fixes an issue with the rating when using specific locales (like German)
- Fixes an issue with the favorite state not updating properly when changing tracks
- Adds protocol support for switching audio outputs
- Adds protocol support for getting Radio Stations

## 1.0.0
- Adds new API for playlist retrieval.
- Adds new API for now playing that works with pagination.
- Removed settings for now playing. The old call is now hard limited to 5000 (will be deprecated).
- Adds debug checkbox on the Plugin settings options menu.
- Adds settings button to easily open the log.
- Makes the discovery listen to all available interfaces.
- Adds new paginated API to enable library browsing.
- Fixes an issue where the last.fm love status was the opposite of the expected.
