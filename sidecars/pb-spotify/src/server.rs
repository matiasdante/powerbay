use crate::cache::{parse_byte_range, AudioCache, CachedAudio};
use crate::spotify::{ResolveError, ResolvedAudio, SpotifyBackend, SpotifySession};
use bytes::Bytes;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::sync::Arc;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::sync::Mutex;
use url::Url;

pub struct AppState {
    pub token: String,
    pub port: u16,
    pub backend: Arc<SpotifyBackend>,
    pub resolved: Mutex<HashMap<String, ResolvedAudio>>,
    pub audio_cache: Mutex<AudioCache>,
}

impl AppState {
    pub fn new(token: String, port: u16) -> Self {
        Self {
            token,
            port,
            backend: Arc::new(SpotifyBackend::new()),
            resolved: Mutex::new(HashMap::new()),
            // 3 pistas Ogg Vorbis en RAM máx. (~96 MB)
            audio_cache: Mutex::new(AudioCache::new(3, 96 * 1024 * 1024)),
        }
    }

    pub fn authorized(&self, headers: &[(String, String)], query: &HashMap<String, String>) -> bool {
        if let Some((_, v)) = headers.iter().find(|(k, _)| k.eq_ignore_ascii_case("x-pb-token")) {
            return ct_eq(v.trim(), &self.token);
        }
        if let Some(q) = query.get("t") {
            return ct_eq(q, &self.token);
        }
        false
    }
}

pub fn ct_eq(a: &str, b: &str) -> bool {
    let ab = a.as_bytes();
    let bb = b.as_bytes();
    if ab.len() != bb.len() {
        return false;
    }
    let mut diff = 0u8;
    for (x, y) in ab.iter().zip(bb.iter()) {
        diff |= x ^ y;
    }
    diff == 0
}

pub struct HttpResp {
    pub status: u16,
    pub reason: &'static str,
    pub headers: Vec<(String, String)>,
    pub body: Bytes,
}

impl HttpResp {
    pub fn json(status: u16, reason: &'static str, val: Value) -> Self {
        let body = Bytes::from(serde_json::to_vec(&val).unwrap());
        Self {
            status,
            reason,
            headers: vec![("Content-Type".into(), "application/json; charset=utf-8".into())],
            body,
        }
    }

    pub fn err(status: u16, reason: &'static str, msg: &str) -> Self {
        Self::json(status, reason, json!({ "error": msg }))
    }
}

pub async fn serve_connection(mut stream: TcpStream, state: Arc<AppState>) {
    let mut buf = Vec::with_capacity(8192);
    let mut tmp = [0u8; 4096];
    let header_end;
    loop {
        match stream.read(&mut tmp).await {
            Ok(0) | Err(_) => return,
            Ok(n) => {
                buf.extend_from_slice(&tmp[..n]);
                if let Some(pos) = find_header_end(&buf) {
                    header_end = pos;
                    break;
                }
                if buf.len() > 64 * 1024 {
                    return;
                }
            }
        }
    }

    let mut parsed_headers = [httparse::EMPTY_HEADER; 64];
    let mut req = httparse::Request::new(&mut parsed_headers);
    let Ok(httparse::Status::Complete(_)) = req.parse(&buf[..header_end]) else {
        return;
    };

    let method = req.method.unwrap_or("GET").to_string();
    let target = req.path.unwrap_or("/");
    let (path, raw_query) = match target.split_once('?') {
        Some((p, q)) => (p.to_string(), Some(q.to_string())),
        None => (target.to_string(), None),
    };
    let headers: Vec<(String, String)> = req
        .headers
        .iter()
        .map(|h| (h.name.to_string(), String::from_utf8_lossy(h.value).into_owned()))
        .collect();

    let content_len: usize = headers
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case("content-length"))
        .and_then(|(_, v)| v.trim().parse().ok())
        .unwrap_or(0)
        .min(2 * 1024 * 1024);

    let mut body = buf[header_end..].to_vec();
    while body.len() < content_len {
        match stream.read(&mut tmp).await {
            Ok(0) | Err(_) => break,
            Ok(n) => body.extend_from_slice(&tmp[..n]),
        }
    }
    body.truncate(content_len);

    let resp = dispatch(&method, &path, raw_query.as_deref(), &headers, &body, &state).await;

    let mut head = format!(
        "HTTP/1.1 {} {}\r\nContent-Length: {}\r\nConnection: close\r\n",
        resp.status,
        resp.reason,
        resp.body.len()
    );
    for (k, v) in &resp.headers {
        head.push_str(&format!("{k}: {v}\r\n"));
    }
    head.push_str("\r\n");

    let _ = stream.write_all(head.as_bytes()).await;
    if method != "HEAD" && !resp.body.is_empty() {
        let _ = stream.write_all(&resp.body).await;
    }
    let _ = stream.flush().await;
}

fn find_header_end(buf: &[u8]) -> Option<usize> {
    buf.windows(4).position(|w| w == b"\r\n\r\n").map(|i| i + 4)
}

async fn dispatch(
    method: &str,
    path: &str,
    raw_query: Option<&str>,
    headers: &[(String, String)],
    body: &[u8],
    state: &Arc<AppState>,
) -> HttpResp {
    let query = parse_query(raw_query);
    if !state.authorized(headers, &query) {
        return HttpResp::err(401, "Unauthorized", "unauthorized");
    }

    match (method, path) {
        ("GET", "/health") => {
            let s = state.backend.saved.lock().await.clone();
            let val = match s {
                Some(sess) => json!({ "ok": true, "signedIn": true, "user": sess.user, "tier": sess.tier }),
                None => json!({ "ok": true, "signedIn": false, "user": Value::Null, "tier": "unknown" }),
            };
            HttpResp::json(200, "OK", val)
        }
        ("POST", "/auth/start") => match state.backend.start_oauth().await {
            Ok(auth_url) => HttpResp::json(200, "OK", json!({ "authUrl": auth_url, "pending": true })),
            Err(msg) => HttpResp::err(500, "Internal Server Error", &msg),
        },
        ("POST", "/auth/web/start") => {
            let cid = serde_json::from_slice::<Value>(body)
                .ok()
                .and_then(|v| v.get("clientId").and_then(Value::as_str).map(str::to_string))
                .or_else(|| std::env::var("PB_SPOTIFY_CLIENT_ID").ok())
                .unwrap_or_default();
            match state.backend.start_web_oauth(&cid).await {
                Ok(auth_url) => HttpResp::json(200, "OK", json!({ "authUrl": auth_url, "pending": true })),
                Err(msg) => HttpResp::err(400, "Bad Request", &msg),
            }
        }
        ("GET", "/auth/status") => {
            let st = state.backend.auth_state.lock().await.clone();
            HttpResp::json(200, "OK", serde_json::to_value(st).unwrap())
        }
        ("POST", "/auth/restore") => {
            let Ok(sess) = serde_json::from_slice::<SpotifySession>(body) else {
                return HttpResp::err(400, "Bad Request", "Sesión de Spotify inválida.");
            };
            match state.backend.restore(sess).await {
                Ok(updated) => HttpResp::json(
                    200,
                    "OK",
                    json!({ "ok": true, "user": updated.user, "tier": updated.tier, "session": updated }),
                ),
                Err(msg) => HttpResp::err(401, "Unauthorized", &msg),
            }
        }
        ("POST", "/auth/logout") => {
            *state.backend.saved.lock().await = None;
            state.backend.connect.shutdown().await;
            if let Some(s) = state.backend.live.lock().await.take() {
                s.shutdown();
            }
            state.resolved.lock().await.clear();
            HttpResp::json(200, "OK", json!({ "ok": true }))
        }
        ("POST", "/connect/sync") => {
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let action = v.get("action").and_then(Value::as_str).unwrap_or("");
            let track_id = v.get("trackId").and_then(Value::as_str);
            let position_ms = v.get("positionMs").and_then(Value::as_u64).unwrap_or(0) as u32;
            match state.backend.connect.sync(action, track_id, position_ms).await {
                Ok(()) => HttpResp::json(200, "OK", json!({ "ok": true })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", "/connect/events") => {
            let events = state.backend.connect.drain_events().await;
            HttpResp::json(200, "OK", json!({ "events": events }))
        }
        ("GET", "/search") => {
            let q = query.get("q").map(String::as_str).unwrap_or("").trim();
            if q.is_empty() {
                return HttpResp::err(400, "Bad Request", "Falta q.");
            }
            let kind = query.get("type").map(String::as_str).unwrap_or("tracks");
            let limit: u32 = query.get("limit").and_then(|v| v.parse().ok()).unwrap_or(25);
            match state.backend.search(q, kind, limit).await {
                Ok(res) => HttpResp::json(200, "OK", serde_json::to_value(res).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", "/library/playlists") => match state.backend.playlists().await {
            Ok(list) => HttpResp::json(200, "OK", json!({ "playlists": list })),
            Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
        },
        ("POST", "/library/playlists") => {
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let name = v.get("name").and_then(Value::as_str).unwrap_or("").trim();
            let desc = v.get("description").and_then(Value::as_str);
            let public = v.get("public").and_then(Value::as_bool).unwrap_or(false);
            match state.backend.create_playlist(name, desc, public).await {
                Ok(pl) => HttpResp::json(200, "OK", serde_json::to_value(pl).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", "/library/albums") => match state.backend.liked_albums().await {
            Ok(list) => HttpResp::json(200, "OK", json!({ "albums": list })),
            Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
        },
        ("GET", "/library/artists") => match state.backend.liked_artists().await {
            Ok(list) => HttpResp::json(200, "OK", json!({ "artists": list })),
            Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
        },
        ("GET", "/library/tracks") => {
            let (offset, limit) = parse_page_params(&query);
            match state.backend.liked_tracks(offset, limit).await {
                Ok(page) => HttpResp::json(200, "OK", serde_json::to_value(page).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/playlists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/playlists/").trim_end_matches("/tracks");
            let (offset, limit) = parse_page_params(&query);
            match state.backend.playlist_tracks(id, offset, limit).await {
                Ok(page) => HttpResp::json(200, "OK", serde_json::to_value(page).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("POST", p) if p.starts_with("/playlists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/playlists/").trim_end_matches("/tracks");
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let ids: Vec<String> = v
                .get("trackIds")
                .and_then(Value::as_array)
                .map(|arr| arr.iter().filter_map(Value::as_str).map(str::to_string).collect())
                .unwrap_or_default();
            match state.backend.add_tracks_to_playlist(id, &ids).await {
                Ok(()) => HttpResp::json(200, "OK", json!({ "ok": true })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/albums/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/albums/").trim_end_matches("/tracks");
            let (offset, limit) = parse_page_params(&query);
            match state.backend.album_tracks(id, offset, limit).await {
                Ok(page) => HttpResp::json(200, "OK", serde_json::to_value(page).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/artists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/artists/").trim_end_matches("/tracks");
            match state.backend.artist_tracks(id).await {
                Ok(list) => HttpResp::json(200, "OK", json!({ "tracks": list })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/lyrics/") => {
            let id = p.trim_start_matches("/lyrics/");
            match state.backend.lyrics(id).await {
                Ok(Some(lrc)) => HttpResp::json(200, "OK", serde_json::to_value(lrc).unwrap()),
                Ok(None) => HttpResp::err(404, "Not Found", "Sin letra en Spotify."),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/resolve/") => {
            let id = p.trim_start_matches("/resolve/").to_string();
            match state.backend.resolve_audio(&id).await {
                Ok(res) => {
                    let stream_url = format!(
                        "http://127.0.0.1:{}/stream/{}?t={}",
                        state.port, id, state.token
                    );
                    let body = json!({
                        "streamUrl": stream_url,
                        "codec": res.codec,
                        "sampleRate": 44100,
                        "bitDepth": Value::Null,
                        "bitrateKbps": res.bitrate_kbps,
                        "durationMs": res.duration_ms,
                        "expiresAt": Value::Null
                    });
                    state.resolved.lock().await.insert(id, res);
                    HttpResp::json(200, "OK", body)
                }
                Err(ResolveError::PremiumRequired(msg)) => HttpResp::json(
                    403,
                    "Forbidden",
                    json!({ "error": msg, "code": "premium_required" }),
                ),
                Err(ResolveError::Failed(msg)) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET" | "HEAD", p) if p.starts_with("/stream/") => {
            let id = p.trim_start_matches("/stream/");
            let range_hdr = headers
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case("range"))
                .map(|(_, v)| v.as_str());
            serve_stream(state, id, range_hdr).await
        }
        _ => HttpResp::err(404, "Not Found", "Ruta no encontrada."),
    }
}

async fn serve_stream(state: &Arc<AppState>, id: &str, range_hdr: Option<&str>) -> HttpResp {
    let cached = { state.audio_cache.lock().await.get(id) };
    let audio = match cached {
        Some(hit) => hit,
        None => {
            let res = { state.resolved.lock().await.get(id).cloned() };
            let res = match res {
                Some(r) => r,
                None => match state.backend.resolve_audio(id).await {
                    Ok(r) => {
                        state.resolved.lock().await.insert(id.to_string(), r.clone());
                        r
                    }
                    Err(ResolveError::PremiumRequired(msg)) => {
                        return HttpResp::err(403, "Forbidden", &msg);
                    }
                    Err(ResolveError::Failed(msg)) => {
                        return HttpResp::err(502, "Bad Gateway", &msg);
                    }
                },
            };
            match state.backend.fetch_decrypted_audio(&res).await {
                Ok((data, content_type)) => {
                    let entry = CachedAudio { data, content_type };
                    state.audio_cache.lock().await.insert(id.to_string(), entry.clone());
                    entry
                }
                Err(ResolveError::PremiumRequired(msg)) => return HttpResp::err(403, "Forbidden", &msg),
                Err(ResolveError::Failed(msg)) => return HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
    };

    let len = audio.data.len();
    if let Some(rh) = range_hdr {
        if let Some((start, end)) = parse_byte_range(rh, len) {
            let slice = audio.data.slice(start..=end);
            return HttpResp {
                status: 206,
                reason: "Partial Content",
                headers: vec![
                    ("Content-Type".into(), audio.content_type),
                    ("Accept-Ranges".into(), "bytes".into()),
                    ("Content-Range".into(), format!("bytes {start}-{end}/{len}")),
                ],
                body: slice,
            };
        }
        return HttpResp {
            status: 416,
            reason: "Range Not Satisfiable",
            headers: vec![("Content-Range".into(), format!("bytes */{len}"))],
            body: Bytes::new(),
        };
    }

    HttpResp {
        status: 200,
        reason: "OK",
        headers: vec![
            ("Content-Type".into(), audio.content_type),
            ("Accept-Ranges".into(), "bytes".into()),
        ],
        body: audio.data,
    }
}

pub fn parse_page_params(query: &HashMap<String, String>) -> (usize, usize) {
    let offset = query.get("offset").and_then(|v| v.parse::<usize>().ok()).unwrap_or(0);
    let limit = query.get("limit").and_then(|v| v.parse::<usize>().ok()).unwrap_or(50).clamp(1, 50);
    (offset, limit)
}

pub fn parse_query(raw: Option<&str>) -> HashMap<String, String> {
    let mut map = HashMap::new();
    let Some(q) = raw else { return map };
    if let Ok(u) = Url::parse(&format!("http://localhost/?{q}")) {
        for (k, v) in u.query_pairs() {
            map.insert(k.into_owned(), v.into_owned());
        }
    }
    map
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_token_auth() {
        let st = AppState::new("tok99".into(), 5000);
        assert!(st.authorized(&[("x-pb-token".into(), "tok99".into())], &HashMap::new()));
        let mut q = HashMap::new();
        q.insert("t".into(), "tok99".into());
        assert!(st.authorized(&[], &q));
        assert!(!st.authorized(&[], &HashMap::new()));
        assert!(!st.authorized(&[("x-pb-token".into(), "bad".into())], &HashMap::new()));
    }
}
