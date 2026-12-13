use crate::cache::{parse_byte_range, AudioCache, CachedAudio};
use crate::login::launch_login_subprocess;
use crate::youtube::{parse_cookies_input, ResolvedAudio, YouTubeClient, YouTubeSession};
use bytes::Bytes;
use serde::Serialize;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::sync::Arc;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::sync::Mutex;
use url::Url;

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AuthStatus {
    pub status: String,
    pub user: Option<String>,
    pub session: Option<YouTubeSession>,
    pub error: Option<String>,
}

pub struct AppState {
    pub token: String,
    #[allow(dead_code)]
    pub port: u16,
    pub client: Arc<YouTubeClient>,
    pub session: Mutex<Option<YouTubeSession>>,
    pub auth_status: Mutex<AuthStatus>,
    pub resolved: Mutex<HashMap<String, ResolvedAudio>>,
    pub audio_cache: Mutex<AudioCache>,
}

impl AppState {
    pub fn new(token: String, port: u16) -> Self {
        Self {
            token,
            port,
            client: Arc::new(YouTubeClient::new()),
            session: Mutex::new(None),
            auth_status: Mutex::new(AuthStatus {
                status: "idle".into(),
                user: None,
                session: None,
                error: None,
            }),
            resolved: Mutex::new(HashMap::new()),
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
        .min(1024 * 1024);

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
            let s = state.session.lock().await;
            let val = match &*s {
                Some(sess) => json!({ "ok": true, "signedIn": true, "user": sess.user, "tier": "ytm" }),
                None => json!({ "ok": true, "signedIn": false, "user": Value::Null, "tier": "unknown" }),
            };
            HttpResp::json(200, "OK", val)
        }
        ("POST", "/auth/start") => {
            *state.auth_status.lock().await = AuthStatus {
                status: "pending".into(),
                user: None,
                session: None,
                error: None,
            };
            let st = state.clone();
            tokio::spawn(async move {
                match launch_login_subprocess().await {
                    Ok(cookies) => match st.client.verify_account(cookies).await {
                        Ok(sess) => {
                            *st.session.lock().await = Some(sess.clone());
                            *st.auth_status.lock().await = AuthStatus {
                                status: "ok".into(),
                                user: Some(sess.user.clone()),
                                session: Some(sess),
                                error: None,
                            };
                        }
                        Err(msg) => {
                            *st.auth_status.lock().await = AuthStatus {
                                status: "error".into(),
                                user: None,
                                session: None,
                                error: Some(msg),
                            };
                        }
                    },
                    Err(msg) => {
                        *st.auth_status.lock().await = AuthStatus {
                            status: "error".into(),
                            user: None,
                            session: None,
                            error: Some(msg),
                        };
                    }
                }
            });
            HttpResp::json(200, "OK", json!({ "pending": true }))
        }
        ("GET", "/auth/status") => {
            let st = state.auth_status.lock().await.clone();
            HttpResp::json(200, "OK", serde_json::to_value(st).unwrap())
        }
        ("POST", "/auth/cookies") => {
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let raw = v.get("cookies").and_then(Value::as_str).unwrap_or("");
            let map = parse_cookies_input(raw);
            if map.is_empty() {
                return HttpResp::err(400, "Bad Request", "No se encontraron cookies válidas de YouTube.");
            }
            match state.client.verify_account(map).await {
                Ok(sess) => {
                    *state.session.lock().await = Some(sess.clone());
                    HttpResp::json(200, "OK", json!({ "ok": true, "user": sess.user, "session": sess }))
                }
                Err(msg) => HttpResp::err(401, "Unauthorized", &msg),
            }
        }
        ("POST", "/auth/restore") => {
            let Ok(sess) = serde_json::from_slice::<YouTubeSession>(body) else {
                return HttpResp::err(400, "Bad Request", "Sesión de YouTube Music inválida.");
            };
            match state.client.verify_account(sess.cookies).await {
                Ok(updated) => {
                    *state.session.lock().await = Some(updated.clone());
                    HttpResp::json(200, "OK", json!({ "ok": true, "user": updated.user, "session": updated }))
                }
                Err(msg) => HttpResp::err(401, "Unauthorized", &msg),
            }
        }
        ("POST", "/auth/logout") => {
            *state.session.lock().await = None;
            state.resolved.lock().await.clear();
            HttpResp::json(200, "OK", json!({ "ok": true }))
        }
        ("GET", "/search") => {
            let q = query.get("q").map(String::as_str).unwrap_or("").trim();
            if q.is_empty() {
                return HttpResp::err(400, "Bad Request", "Falta q.");
            }
            let kind = query.get("type").map(String::as_str).unwrap_or("tracks");
            let limit: usize = query.get("limit").and_then(|v| v.parse().ok()).unwrap_or(25);
            let sess = state.session.lock().await.clone();
            match state.client.search(sess.as_ref(), q, kind, limit).await {
                Ok(res) => HttpResp::json(200, "OK", serde_json::to_value(res).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", "/library/playlists") => {
            let Some(sess) = state.session.lock().await.clone() else {
                return HttpResp::err(401, "Unauthorized", "YouTube Music no está conectado.");
            };
            match state.client.playlists(&sess).await {
                Ok(list) => HttpResp::json(200, "OK", json!({ "playlists": list })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("POST", "/library/playlists") => {
            let Some(sess) = state.session.lock().await.clone() else {
                return HttpResp::err(401, "Unauthorized", "YouTube Music no está conectado.");
            };
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let name = v.get("name").and_then(Value::as_str).unwrap_or("");
            let desc = v.get("description").and_then(Value::as_str);
            match state.client.create_playlist(&sess, name, desc).await {
                Ok(pl) => HttpResp::json(200, "OK", serde_json::to_value(pl).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", "/library/albums") => {
            let Some(sess) = state.session.lock().await.clone() else {
                return HttpResp::err(401, "Unauthorized", "YouTube Music no está conectado.");
            };
            match state.client.liked_albums(&sess).await {
                Ok(list) => HttpResp::json(200, "OK", json!({ "albums": list })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", "/library/artists") => {
            let Some(sess) = state.session.lock().await.clone() else {
                return HttpResp::err(401, "Unauthorized", "YouTube Music no está conectado.");
            };
            match state.client.liked_artists(&sess).await {
                Ok(list) => HttpResp::json(200, "OK", json!({ "artists": list })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", "/library/tracks") => {
            let (offset, limit) = parse_page_params(&query);
            let sess = state.session.lock().await.clone();
            match state.client.playlist_tracks(sess.as_ref(), "LM", offset, limit).await {
                Ok(page) => HttpResp::json(200, "OK", serde_json::to_value(page).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/playlists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/playlists/").trim_end_matches("/tracks");
            let (offset, limit) = parse_page_params(&query);
            let sess = state.session.lock().await.clone();
            match state.client.playlist_tracks(sess.as_ref(), id, offset, limit).await {
                Ok(page) => HttpResp::json(200, "OK", serde_json::to_value(page).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("POST", p) if p.starts_with("/playlists/") && p.ends_with("/tracks") => {
            let Some(sess) = state.session.lock().await.clone() else {
                return HttpResp::err(401, "Unauthorized", "YouTube Music no está conectado.");
            };
            let id = p.trim_start_matches("/playlists/").trim_end_matches("/tracks");
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let ids: Vec<String> = v
                .get("trackIds")
                .and_then(Value::as_array)
                .map(|arr| arr.iter().filter_map(Value::as_str).map(str::to_string).collect())
                .unwrap_or_default();
            match state.client.add_tracks_to_playlist(&sess, id, &ids).await {
                Ok(()) => HttpResp::json(200, "OK", json!({ "ok": true })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/albums/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/albums/").trim_end_matches("/tracks");
            let (offset, limit) = parse_page_params(&query);
            let sess = state.session.lock().await.clone();
            match state.client.album_tracks(sess.as_ref(), id, offset, limit).await {
                Ok(page) => HttpResp::json(200, "OK", serde_json::to_value(page).unwrap()),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/artists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/artists/").trim_end_matches("/tracks");
            let sess = state.session.lock().await.clone();
            match state.client.artist_tracks(sess.as_ref(), id).await {
                Ok(list) => HttpResp::json(200, "OK", json!({ "tracks": list })),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/lyrics/") => {
            let id = p.trim_start_matches("/lyrics/");
            let sess = state.session.lock().await.clone();
            match state.client.lyrics(sess.as_ref(), id).await {
                Ok(Some(lrc)) => HttpResp::json(200, "OK", serde_json::to_value(lrc).unwrap()),
                Ok(None) => HttpResp::err(404, "Not Found", "Sin letra en YouTube Music."),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/resolve/") => {
            let id = p.trim_start_matches("/resolve/").to_string();
            let sess = state.session.lock().await.clone();
            match state.client.resolve_playback(sess.as_ref(), &id).await {
                Ok(res) => {
                    // Devolvemos la URL directa de googlevideo para que FFmpeg haga streaming
                    // progresivo con Range (inicio en ~50 ms y seek instantáneo, sin descargar todo).
                    let body = json!({
                        "streamUrl": res.url,
                        "codec": res.codec,
                        "sampleRate": res.sample_rate,
                        "bitDepth": Value::Null,
                        "bitrateKbps": res.bitrate_kbps,
                        "durationMs": res.duration_ms,
                        "expiresAt": res.expires_at
                    });
                    state.resolved.lock().await.insert(id, res);
                    HttpResp::json(200, "OK", body)
                }
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET" | "HEAD", p) if p.starts_with("/stream/") => {
            let id = p.trim_start_matches("/stream/").to_string();
            serve_stream(&id, headers, state).await
        }
        _ => HttpResp::err(404, "Not Found", "ruta desconocida"),
    }
}

async fn serve_stream(id: &str, headers: &[(String, String)], state: &Arc<AppState>) -> HttpResp {
    let cached = state.audio_cache.lock().await.get(id);
    let audio = match cached {
        Some(a) => a,
        None => {
            let resolved = match state.resolved.lock().await.get(id).cloned() {
                Some(r) => r,
                None => {
                    let sess = state.session.lock().await.clone();
                    match state.client.resolve_playback(sess.as_ref(), id).await {
                        Ok(r) => {
                            state.resolved.lock().await.insert(id.to_string(), r.clone());
                            r
                        }
                        Err(msg) => return HttpResp::err(502, "Bad Gateway", &msg),
                    }
                }
            };
            match state.client.download_audio(&resolved).await {
                Ok(data) => {
                    let entry = CachedAudio {
                        data,
                        content_type: resolved.content_type.clone(),
                    };
                    state.audio_cache.lock().await.insert(id.to_string(), entry.clone());
                    entry
                }
                Err(msg) => return HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
    };

    let total = audio.data.len();
    if let Some((_, range_val)) = headers.iter().find(|(k, _)| k.eq_ignore_ascii_case("range")) {
        if let Some((start, end)) = parse_byte_range(range_val, total) {
            return HttpResp {
                status: 206,
                reason: "Partial Content",
                headers: vec![
                    ("Content-Type".into(), audio.content_type),
                    ("Accept-Ranges".into(), "bytes".into()),
                    ("Content-Range".into(), format!("bytes {start}-{end}/{total}")),
                ],
                body: audio.data.slice(start..=end),
            };
        }
        return HttpResp {
            status: 416,
            reason: "Range Not Satisfiable",
            headers: vec![("Content-Range".into(), format!("bytes */{total}"))],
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

fn parse_query(raw: Option<&str>) -> HashMap<String, String> {
    let mut map = HashMap::new();
    let Some(q) = raw else { return map };
    if let Ok(u) = Url::parse(&format!("http://localhost/?{q}")) {
        for (k, v) in u.query_pairs() {
            map.insert(k.into_owned(), v.into_owned());
        }
    }
    map
}

fn parse_page_params(query: &HashMap<String, String>) -> (usize, usize) {
    let offset = query.get("offset").and_then(|v| v.parse().ok()).unwrap_or(0);
    let limit = query.get("limit").and_then(|v| v.parse().ok()).unwrap_or(50);
    (offset, limit)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_token_via_header_or_query() {
        let st = AppState::new("secret123".into(), 9999);
        assert!(st.authorized(&[("X-PB-Token".into(), "secret123".into())], &HashMap::new()));
        let mut q = HashMap::new();
        q.insert("t".into(), "secret123".into());
        assert!(st.authorized(&[], &q));
        assert!(!st.authorized(&[("X-PB-Token".into(), "wrong".into())], &HashMap::new()));
    }
}
