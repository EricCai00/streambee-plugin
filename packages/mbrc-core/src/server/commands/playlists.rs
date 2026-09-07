//! Playlist handlers: list (paginated), play by URL, and track insertion.

use serde::Deserialize;
use serde_json::{json, Value};

use super::{pagination, reply_dto, HandlerResult};
use crate::providers::Providers;

pub fn list(data: &Value, p: &dyn Providers) -> HandlerResult {
    let (offset, limit) = pagination(data);
    reply_dto("playlistlist", &p.playlists(offset, limit)?)
}

pub fn play(data: &Value, p: &dyn Providers) -> HandlerResult {
    p.play_playlist(data.as_str().unwrap_or(""))?;
    Ok(vec![("playlistplay".to_string(), json!(true))])
}

#[derive(Debug, Deserialize)]
struct AddTrackRequest {
    playlist_url: String,
    track_path: String,
}

pub fn add_track(data: &Value, p: &dyn Providers) -> HandlerResult {
    let request: AddTrackRequest = serde_json::from_value(data.clone())
        .map_err(|error| format!("invalid playlistaddtrack request: {error}"))?;
    if request.playlist_url.is_empty() || request.track_path.is_empty() {
        return Err("playlist URL and track path are required".to_string());
    }

    p.add_track_to_playlist(&request.playlist_url, &request.track_path)?;
    Ok(vec![("playlistaddtrack".to_string(), json!(true))])
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::messages::{Page, Playlist};
    use crate::providers::MockProviders;

    #[test]
    fn list_replies_page_of_playlists() {
        let m = MockProviders {
            playlists: Page {
                total: 1,
                data: vec![Playlist {
                    url: "playlist://x".into(),
                    name: "X".into(),
                    tracks: Vec::new(),
                }],
                ..Default::default()
            },
            ..Default::default()
        };
        let out = list(&json!({"offset":0,"limit":100}), &m).unwrap();
        assert_eq!(out[0].0, "playlistlist");
        assert_eq!(out[0].1["data"][0]["name"], json!("X"));
    }

    #[test]
    fn play_acks_and_calls_provider() {
        let m = MockProviders::default();
        assert_eq!(
            play(&json!("playlist://x"), &m).unwrap()[0],
            ("playlistplay".into(), json!(true))
        );
        assert!(m
            .recorded()
            .contains(&"play_playlist(playlist://x)".to_string()));
    }

    #[test]
    fn add_track_acks_and_calls_provider() {
        let m = MockProviders::default();
        let out = add_track(
            &json!({
                "playlist_url": "playlist://x",
                "track_path": "D:\\Music\\track.mp3"
            }),
            &m,
        )
        .unwrap();
        assert_eq!(out[0], ("playlistaddtrack".into(), json!(true)));
        assert!(m
            .recorded()
            .contains(&"add_track_to_playlist(playlist://x,D:\\Music\\track.mp3)".to_string()));
    }

    #[test]
    fn add_track_rejects_missing_values() {
        let m = MockProviders::default();
        assert!(add_track(&json!({"playlist_url": "", "track_path": "track.mp3"}), &m).is_err());
        assert!(m.recorded().is_empty());
    }
}
