use crate::cache::{parse_byte_range, AudioCache, CachedAudio};
use crate::tidal::{DevicePollResponse, DeviceStartResponse, ResolvedAudio, TidalClient, TidalSession};
use bytes::Bytes;
use serde::Deserialize;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::sync::Arc;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::sync::{oneshot, Mutex};
use url::Url;

pub struct AppState {
    pub token: String,
    pub port: u16,
    pub client: TidalClient,
    pub session: Mutex<Option<TidalSession>>,
    pub pending_client: Mutex<HashMap<String, (String, String)>>,
    pub pending_pkce: Mutex<HashMap<String, oneshot::Receiver<Result<TidalSession, String>>>>,
    pub resolved: Mutex<HashMap<String, ResolvedAudio>>,
    pub audio_cache: Mutex<AudioCache>,
}

impl AppState {
    pub fn new(token: String, port: u16) -> Self {
        Self {
            token,
            port,
            client: TidalClient::new(),
            session: Mutex::new(None),
            pending_client: Mutex::new(HashMap::new()),
            pending_pkce: Mutex::new(HashMap::new()),
            resolved: Mutex::new(HashMap::new()),
            audio_cache: Mutex::new(AudioCache::new(3, 192 * 1024 * 1024)),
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

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DeviceStartReq {
    client_id: Option<String>,
    client_secret: Option<String>,
    redirect_uri: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DevicePollReq {
    device_code: String,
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
                Some(sess) => json!({ "ok": true, "signedIn": true, "user": sess.username, "tier": "hifi" }),
                None => json!({ "ok": true, "signedIn": false, "user": Value::Null, "tier": "unknown" }),
            };
            HttpResp::json(200, "OK", val)
        }
        ("POST", "/auth/device/start") => {
            let parsed: DeviceStartReq = serde_json::from_slice(body).unwrap_or(DeviceStartReq {
                client_id: None,
                client_secret: None,
                redirect_uri: None,
            });
            let (cid, sec) = match TidalClient::resolve_client_creds(
                parsed.client_id.as_deref(),
                parsed.client_secret.as_deref(),
            ) {
                Ok(v) => v,
                Err(msg) => return HttpResp::err(400, "Bad Request", &msg),
            };
            match state.client.start_device_auth(&cid).await {
                Ok(start) => {
                    state
                        .pending_client
                        .lock()
                        .await
                        .insert(start.device_code.clone(), (cid, sec));
                    HttpResp::json(200, "OK", serde_json::to_value(start).unwrap())
                }
                Err(msg) if msg.to_ascii_lowercase().contains("limited input device") => {
                    let ruri = TidalClient::resolve_redirect_uri(parsed.redirect_uri.as_deref());
                    match state.client.start_pkce_auth(&cid, &sec, &ruri).await {
                        Ok(pkce) => {
                            let resp = DeviceStartResponse {
                                mode: "pkce".into(),
                                device_code: pkce.state_id.clone(),
                                user_code: String::new(),
                                verification_uri: pkce.verification_uri,
                                expires_in: 240,
                                interval: 1,
                            };
                            state.pending_pkce.lock().await.insert(pkce.state_id, pkce.rx);
                            HttpResp::json(200, "OK", serde_json::to_value(resp).unwrap())
                        }
                        Err(e) => HttpResp::err(502, "Bad Gateway", &e),
                    }
                }
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("POST", "/auth/device/poll") => {
            let Ok(parsed) = serde_json::from_slice::<DevicePollReq>(body) else {
                return HttpResp::err(400, "Bad Request", "Falta deviceCode.");
            };
            if parsed.device_code.starts_with("pkce:") {
                let mut map = state.pending_pkce.lock().await;
                let Some(rx) = map.get_mut(&parsed.device_code) else {
                    return HttpResp::err(400, "Bad Request", "Sesión PKCE desconocida.");
                };
                match rx.try_recv() {
                    Ok(Ok(sess)) => {
                        map.remove(&parsed.device_code);
                        *state.session.lock().await = Some(sess.clone());
                        let poll = DevicePollResponse {
                            status: "ok".into(),
                            user: Some(sess.username.clone()),
                            session: Some(sess),
                            error: None,
                        };
                        return HttpResp::json(200, "OK", serde_json::to_value(poll).unwrap());
                    }
                    Ok(Err(msg)) => {
                        map.remove(&parsed.device_code);
                        return HttpResp::err(502, "Bad Gateway", &msg);
                    }
                    Err(oneshot::error::TryRecvError::Empty) => {
                        let poll = DevicePollResponse {
                            status: "pending".into(),
                            user: None,
                            session: None,
                            error: None,
                        };
                        return HttpResp::json(200, "OK", serde_json::to_value(poll).unwrap());
                    }
                    Err(oneshot::error::TryRecvError::Closed) => {
                        map.remove(&parsed.device_code);
                        return HttpResp::err(500, "Internal Server Error", "La espera de autorización PKCE terminó.");
                    }
                }
            }
            let creds = state.pending_client.lock().await.get(&parsed.device_code).cloned();
            let Some((cid, sec)) = creds else {
                return HttpResp::err(400, "Bad Request", "deviceCode desconocido.");
            };
            match state.client.poll_device_auth(&cid, &sec, &parsed.device_code).await {
                Ok(poll) => {
                    if let Some(ref sess) = poll.session {
                        *state.session.lock().await = Some(sess.clone());
                        state.pending_client.lock().await.remove(&parsed.device_code);
                    }
                    HttpResp::json(200, "OK", serde_json::to_value(poll).unwrap())
                }
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("POST", "/auth/restore") => {
            let Ok(mut sess) = serde_json::from_slice::<TidalSession>(body) else {
                return HttpResp::err(400, "Bad Request", "Sesión de TIDAL inválida.");
            };
            match state.client.ensure_fresh(&mut sess).await {
                Ok(()) => {
                    let user = sess.username.clone();
                    let updated = sess.clone();
                    *state.session.lock().await = Some(sess);
                    HttpResp::json(200, "OK", json!({ "ok": true, "user": user, "session": updated }))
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
            let q = query.get("q").map(String::as_str).unwrap_or("").trim().to_string();
            if q.is_empty() {
                return HttpResp::err(400, "Bad Request", "Falta q.");
            }
            let kind = query.get("type").map(String::as_str).unwrap_or("tracks").to_string();
            let limit: u32 = query.get("limit").and_then(|v| v.parse().ok()).unwrap_or(25);
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.search(sess, &q, &kind, limit).await?;
                Ok(serde_json::to_value(res).unwrap())
            }))
            .await
        }
        ("GET", "/library/playlists") => {
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.playlists(sess).await?;
                Ok(json!({ "playlists": res }))
            }))
            .await
        }
        ("POST", "/library/playlists") => {
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let name = v.get("name").and_then(Value::as_str).unwrap_or("").trim().to_string();
            let desc = v.get("description").and_then(Value::as_str).map(str::to_string);
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.create_playlist(sess, &name, desc.as_deref()).await?;
                Ok(serde_json::to_value(res).unwrap())
            }))
            .await
        }
        ("GET", "/library/albums") => {
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.liked_albums(sess).await?;
                Ok(json!({ "albums": res }))
            }))
            .await
        }
        ("GET", "/library/artists") => {
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.liked_artists(sess).await?;
                Ok(json!({ "artists": res }))
            }))
            .await
        }
        ("GET", "/library/tracks") => {
            let (offset, limit) = parse_page_params(&query);
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.liked_tracks(sess, offset, limit).await?;
                Ok(serde_json::to_value(res).unwrap())
            }))
            .await
        }
        ("GET", p) if p.starts_with("/playlists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/playlists/").trim_end_matches("/tracks").to_string();
            let (offset, limit) = parse_page_params(&query);
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.playlist_tracks(sess, &id, offset, limit).await?;
                Ok(serde_json::to_value(res).unwrap())
            }))
            .await
        }
        ("POST", p) if p.starts_with("/playlists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/playlists/").trim_end_matches("/tracks").to_string();
            let v: Value = serde_json::from_slice(body).unwrap_or(Value::Null);
            let ids: Vec<String> = v
                .get("trackIds")
                .and_then(Value::as_array)
                .map(|arr| arr.iter().filter_map(Value::as_str).map(str::to_string).collect())
                .unwrap_or_default();
            with_session(state, |client, sess| Box::pin(async move {
                client.add_tracks_to_playlist(sess, &id, &ids).await?;
                Ok(json!({ "ok": true }))
            }))
            .await
        }
        ("GET", p) if p.starts_with("/albums/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/albums/").trim_end_matches("/tracks").to_string();
            let (offset, limit) = parse_page_params(&query);
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.album_tracks(sess, &id, offset, limit).await?;
                Ok(serde_json::to_value(res).unwrap())
            }))
            .await
        }
        ("GET", p) if p.starts_with("/artists/") && p.ends_with("/tracks") => {
            let id = p.trim_start_matches("/artists/").trim_end_matches("/tracks").to_string();
            with_session(state, |client, sess| Box::pin(async move {
                let res = client.artist_tracks(sess, &id).await?;
                Ok(json!({ "tracks": res }))
            }))
            .await
        }
        ("GET", p) if p.starts_with("/lyrics/") => {
            let id = p.trim_start_matches("/lyrics/").to_string();
            let mut guard = state.session.lock().await;
            let Some(sess) = guard.as_mut() else {
                return HttpResp::err(401, "Unauthorized", "TIDAL no está conectado.");
            };
            match state.client.lyrics(sess, &id).await {
                Ok(Some(lrc)) => HttpResp::json(200, "OK", serde_json::to_value(lrc).unwrap()),
                Ok(None) => HttpResp::err(404, "Not Found", "Sin letra en TIDAL."),
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET", p) if p.starts_with("/resolve/") => {
            let id = p.trim_start_matches("/resolve/").to_string();
            let mut guard = state.session.lock().await;
            let Some(sess) = guard.as_mut() else {
                return HttpResp::err(401, "Unauthorized", "TIDAL no está conectado.");
            };
            match state.client.resolve_playback(sess, &id).await {
                Ok(res) => {
                    let stream_url = format!(
                        "http://127.0.0.1:{}/stream/{}?t={}",
                        state.port, id, state.token
                    );
                    let body = json!({
                        "streamUrl": stream_url,
                        "codec": res.codec,
                        "sampleRate": res.sample_rate,
                        "bitDepth": res.bit_depth,
                        "bitrateKbps": res.bitrate_kbps,
                        "durationMs": res.duration_ms,
                        "expiresAt": Value::Null
                    });
                    state.resolved.lock().await.insert(id, res);
                    HttpResp::json(200, "OK", body)
                }
                Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
            }
        }
        ("GET" | "HEAD", p) if p.starts_with("/stream/") => {
            let id = p.trim_start_matches("/stream/").to_string();
            let range_hdr = headers
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case("range"))
                .map(|(_, v)| v.as_str());
            serve_stream(state, &id, range_hdr).await
        }
        _ => HttpResp::err(404, "Not Found", "Ruta no encontrada."),
    }
}

async fn with_session<F>(state: &Arc<AppState>, f: F) -> HttpResp
where
    F: for<'a> FnOnce(
        &'a TidalClient,
        &'a mut TidalSession,
    ) -> std::pin::Pin<Box<dyn std::future::Future<Output = Result<Value, String>> + Send + 'a>>,
{
    let mut guard = state.session.lock().await;
    let Some(sess) = guard.as_mut() else {
        return HttpResp::err(401, "Unauthorized", "TIDAL no está conectado.");
    };
    match f(&state.client, sess).await {
        Ok(val) => HttpResp::json(200, "OK", val),
        Err(msg) => HttpResp::err(502, "Bad Gateway", &msg),
    }
}

async fn serve_stream(state: &Arc<AppState>, id: &str, range_hdr: Option<&str>) -> HttpResp {
    let cached = { state.audio_cache.lock().await.get(id) };
    let audio = match cached {
        Some(hit) => hit,
        None => {
            let source = { state.resolved.lock().await.get(id).map(|r| r.source.clone()) };
            let source = match source {
                Some(s) => s,
                None => {
                    let mut guard = state.session.lock().await;
                    let Some(sess) = guard.as_mut() else {
                        return HttpResp::err(401, "Unauthorized", "TIDAL no está conectado.");
                    };
                    match state.client.resolve_playback(sess, id).await {
                        Ok(r) => {
                            let src = r.source.clone();
                            state.resolved.lock().await.insert(id.to_string(), r);
                            src
                        }
                        Err(msg) => return HttpResp::err(502, "Bad Gateway", &msg),
                    }
                }
            };
            let fetched = match state.client.fetch_audio_bytes(&source).await {
                Ok(v) => Ok(v),
                Err(first_err) => {
                    eprintln!("[pb-tidal] /stream/{id} primer intento falló ({first_err}); probando LOSSLESS/HIGH…");
                    let fallback_src = {
                        let mut guard = state.session.lock().await;
                        if let Some(sess) = guard.as_mut() {
                            state.client.resolve_playback_qualities(sess, id, &["LOSSLESS", "HIGH"]).await.ok()
                        } else {
                            None
                        }
                    };
                    if let Some(fb) = fallback_src {
                        let src = fb.source.clone();
                        state.resolved.lock().await.insert(id.to_string(), fb);
                        state.client.fetch_audio_bytes(&src).await
                    } else {
                        Err(first_err)
                    }
                }
            };
            match fetched {
                Ok((data, content_type)) => {
                    let entry = CachedAudio { data, content_type };
                    state.audio_cache.lock().await.insert(id.to_string(), entry.clone());
                    entry
                }
                Err(msg) => {
                    eprintln!("[pb-tidal] /stream/{id} 502: {msg}");
                    return HttpResp::err(502, "Bad Gateway", &msg);
                }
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
    fn validates_token_via_header_or_query() {
        let state = AppState::new("secret123".into(), 5000);
        assert!(state.authorized(&[("X-PB-Token".into(), "secret123".into())], &HashMap::new()));
        let mut q = HashMap::new();
        q.insert("t".into(), "secret123".into());
        assert!(state.authorized(&[], &q));
        assert!(!state.authorized(&[], &HashMap::new()));
        assert!(!state.authorized(&[("X-PB-Token".into(), "wrong".into())], &HashMap::new()));
    }

    #[test]
    fn parses_query_params() {
        let q = parse_query(Some("q=daft+punk&type=albums&t=secret%20tok"));
        assert_eq!(q.get("q").map(String::as_str), Some("daft punk"));
        assert_eq!(q.get("type").map(String::as_str), Some("albums"));
        assert_eq!(q.get("t").map(String::as_str), Some("secret tok"));
    }
}
