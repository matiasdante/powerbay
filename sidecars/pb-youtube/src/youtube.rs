use bytes::Bytes;
use reqwest::header::{HeaderMap, HeaderValue, AUTHORIZATION, COOKIE, ORIGIN, REFERER, USER_AGENT};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha1::{Digest, Sha1};
use std::collections::HashMap;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

const YTM_ORIGIN: &str = "https://music.youtube.com";
const YTM_API: &str = "https://music.youtube.com/youtubei/v1";
const WEB_UA: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
const VISIONOS_UA: &str = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.1 Safari/605.1.15";
const FFMPEG_UA: &str = "Lavf/61.7.100";

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct YouTubeSession {
    pub cookies: HashMap<String, String>,
    pub user: String,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TrackDto {
    pub id: String,
    pub title: String,
    pub artist: String,
    pub album: Option<String>,
    pub duration_ms: u64,
    pub isrc: Option<String>,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AlbumDto {
    pub id: String,
    pub title: String,
    pub artist: String,
    pub year: Option<i32>,
    pub track_count: u32,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ArtistDto {
    pub id: String,
    pub name: String,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaylistDto {
    pub id: String,
    pub name: String,
    pub owner: Option<String>,
    pub track_count: u32,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SearchDto {
    pub tracks: Vec<TrackDto>,
    pub albums: Vec<AlbumDto>,
    pub artists: Vec<ArtistDto>,
    pub playlists: Vec<PlaylistDto>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TrackPageDto {
    pub tracks: Vec<TrackDto>,
    pub total: usize,
    pub offset: usize,
    pub limit: usize,
    pub has_more: bool,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LyricsDto {
    pub synced_lrc: Option<String>,
    pub plain: Option<String>,
    pub source: String,
}

#[derive(Clone, Debug)]
pub struct ResolvedAudio {
    pub url: String,
    pub user_agent: String,
    pub content_type: String,
    pub codec: String,
    pub sample_rate: Option<u32>,
    pub bitrate_kbps: Option<f64>,
    pub duration_ms: u64,
    pub expires_at: Option<u64>,
}

pub struct YouTubeClient {
    http: reqwest::Client,
    visitor_data: tokio::sync::Mutex<Option<String>>,
}

impl YouTubeClient {
    pub fn new() -> Self {
        #[allow(deprecated)]
        let _ = rustls::crypto::ring::default_provider().install_default();
        let http = reqwest::Client::builder()
            .timeout(Duration::from_secs(25))
            .build()
            .expect("reqwest client");
        Self {
            http,
            visitor_data: tokio::sync::Mutex::new(None),
        }
    }

    fn web_remix_context() -> Value {
        json!({
            "client": {
                "clientName": "WEB_REMIX",
                "clientVersion": "1.20250401.01.00",
                "hl": "en",
                "gl": "US"
            }
        })
    }

    fn build_headers(&self, session: Option<&YouTubeSession>) -> HeaderMap {
        let mut h = HeaderMap::new();
        h.insert(USER_AGENT, HeaderValue::from_static(WEB_UA));
        h.insert(ORIGIN, HeaderValue::from_static(YTM_ORIGIN));
        h.insert(REFERER, HeaderValue::from_static("https://music.youtube.com/"));
        h.insert("X-Origin", HeaderValue::from_static(YTM_ORIGIN));
        h.insert("X-YouTube-Client-Name", HeaderValue::from_static("67"));
        h.insert("X-YouTube-Client-Version", HeaderValue::from_static("1.20250401.01.00"));
        if let Some(sess) = session {
            let cookie_str = format_cookie_header(&sess.cookies);
            if let Ok(v) = HeaderValue::from_str(&cookie_str) {
                h.insert(COOKIE, v);
            }
            if let Some(sapisid) = extract_sapisid(&sess.cookies) {
                let now = SystemTime::now()
                    .duration_since(UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_secs();
                let auth = sapisidhash(&sapisid, YTM_ORIGIN, now);
                if let Ok(v) = HeaderValue::from_str(&auth) {
                    h.insert(AUTHORIZATION, v);
                }
            }
        }
        h
    }

    async fn post_innertube(
        &self,
        endpoint: &str,
        mut body: Value,
        session: Option<&YouTubeSession>,
    ) -> Result<Value, String> {
        if let Some(obj) = body.as_object_mut() {
            obj.entry("context").or_insert_with(Self::web_remix_context);
        }
        let res = self
            .http
            .post(format!("{YTM_API}/{endpoint}?prettyPrint=false"))
            .headers(self.build_headers(session))
            .json(&body)
            .send()
            .await
            .map_err(|e| format!("Error de red con YouTube Music: {e}"))?;
        let status = res.status();
        let text = res
            .text()
            .await
            .map_err(|e| format!("Respuesta inválida de YouTube Music: {e}"))?;
        let val: Value = serde_json::from_str(&text).unwrap_or_else(|_| json!({ "error": text }));
        if !status.is_success() {
            return Err(extract_error(&val, status.as_u16()));
        }
        Ok(val)
    }

    pub async fn verify_account(&self, cookies: HashMap<String, String>) -> Result<YouTubeSession, String> {
        if extract_sapisid(&cookies).is_none() {
            return Err("Las cookies no contienen una sesión activa de Google (falta SAPISID).".into());
        }
        let temp = YouTubeSession {
            cookies: cookies.clone(),
            user: "YouTube Music".into(),
        };
        let val = self.post_innertube("account/account_menu", json!({}), Some(&temp)).await?;
        let user = find_account_name(&val).unwrap_or_else(|| "YouTube Music".into());
        Ok(YouTubeSession { cookies, user })
    }

    pub async fn search(
        &self,
        session: Option<&YouTubeSession>,
        query: &str,
        kind: &str,
        limit: usize,
    ) -> Result<SearchDto, String> {
        let params = match kind {
            "tracks" => Some("EgWKAQIIAWoKEAkQBRAKEAMQBA%3D%3D"),
            "albums" => Some("EgWKAQIYAWoKEAkQBRAKEAMQBA%3D%3D"),
            "artists" => Some("EgWKAQIgAWoKEAkQBRAKEAMQBA%3D%3D"),
            "playlists" => Some("EgeKAQQoAEABagoQAxAEEAkQBRAK"),
            _ => None,
        };
        let mut body = json!({ "query": query });
        if let Some(p) = params {
            body["params"] = json!(p);
        }
        let val = self.post_innertube("search", body, session).await?;
        let mut dto = parse_search_response(&val);
        let lim = limit.clamp(1, 50);
        dto.tracks.truncate(lim);
        dto.albums.truncate(lim);
        dto.artists.truncate(lim);
        dto.playlists.truncate(lim);
        Ok(dto)
    }

    pub async fn playlists(&self, session: &YouTubeSession) -> Result<Vec<PlaylistDto>, String> {
        let mut list = vec![PlaylistDto {
            id: "LM".into(),
            name: "Música que te gusta".into(),
            owner: Some(session.user.clone()),
            track_count: 0,
            cover_url: None,
        }];
        let val = self
            .post_innertube("browse", json!({ "browseId": "FEmusic_liked_playlists" }), Some(session))
            .await?;
        for pl in parse_library_playlists(&val) {
            if pl.id != "LM" && !list.iter().any(|x| x.id == pl.id) {
                list.push(pl);
            }
        }
        Ok(list)
    }

    pub async fn liked_albums(&self, session: &YouTubeSession) -> Result<Vec<AlbumDto>, String> {
        let val = self
            .post_innertube("browse", json!({ "browseId": "FEmusic_liked_albums" }), Some(session))
            .await?;
        Ok(parse_library_albums(&val))
    }

    pub async fn liked_artists(&self, session: &YouTubeSession) -> Result<Vec<ArtistDto>, String> {
        let val = self
            .post_innertube("browse", json!({ "browseId": "FEmusic_library_corpus_track_artists" }), Some(session))
            .await?;
        Ok(parse_library_artists(&val))
    }

    pub async fn playlist_tracks(
        &self,
        session: Option<&YouTubeSession>,
        id: &str,
        offset: usize,
        limit: usize,
    ) -> Result<TrackPageDto, String> {
        let browse_id = if id == "liked" || id == "LM" {
            "VLLM".to_string()
        } else if id.starts_with("VL") || id.starts_with("FE") || id.starts_with("MPREb_") {
            id.to_string()
        } else {
            format!("VL{id}")
        };
        let val = self.post_innertube("browse", json!({ "browseId": browse_id }), session).await?;
        let mut all = Vec::new();
        collect_tracks(&val, &mut all);

        let mut next = find_continuation(&val);
        let want = offset.saturating_add(limit.clamp(1, 50));
        let mut pages = 0;
        while all.len() < want && pages < 4 {
            let Some(token) = next.take() else { break };
            let cval = self
                .post_innertube("browse", json!({ "continuation": token }), session)
                .await?;
            let before = all.len();
            collect_tracks(&cval, &mut all);
            if all.len() == before {
                break;
            }
            next = find_continuation(&cval);
            pages += 1;
        }

        let lim = limit.clamp(1, 50);
        let total = all.len();
        let slice: Vec<TrackDto> = all.into_iter().skip(offset).take(lim).collect();
        let has_more = offset + slice.len() < total || next.is_some();
        Ok(TrackPageDto {
            tracks: slice,
            total,
            offset,
            limit: lim,
            has_more,
        })
    }

    pub async fn album_tracks(
        &self,
        session: Option<&YouTubeSession>,
        id: &str,
        offset: usize,
        limit: usize,
    ) -> Result<TrackPageDto, String> {
        let val = self.post_innertube("browse", json!({ "browseId": id }), session).await?;
        let mut all = Vec::new();
        collect_tracks(&val, &mut all);
        let lim = limit.clamp(1, 50);
        let total = all.len();
        let slice: Vec<TrackDto> = all.into_iter().skip(offset).take(lim).collect();
        Ok(TrackPageDto {
            tracks: slice,
            total,
            offset,
            limit: lim,
            has_more: offset + lim < total,
        })
    }

    pub async fn artist_tracks(
        &self,
        session: Option<&YouTubeSession>,
        id: &str,
    ) -> Result<Vec<TrackDto>, String> {
        let val = self.post_innertube("browse", json!({ "browseId": id }), session).await?;
        let mut all = Vec::new();
        collect_tracks(&val, &mut all);
        all.truncate(50);
        Ok(all)
    }

    pub async fn create_playlist(
        &self,
        session: &YouTubeSession,
        name: &str,
        description: Option<&str>,
    ) -> Result<PlaylistDto, String> {
        let name = name.trim();
        if name.is_empty() {
            return Err("El nombre de la lista no puede estar vacío.".into());
        }
        let body = json!({
            "title": name,
            "description": description.unwrap_or(""),
            "privacyStatus": "PRIVATE"
        });
        let val = self.post_innertube("playlist/create", body, Some(session)).await?;
        let id = val
            .get("playlistId")
            .and_then(Value::as_str)
            .ok_or_else(|| "YouTube Music no devolvió el ID de la lista creada.".to_string())?
            .to_string();
        Ok(PlaylistDto {
            id,
            name: name.to_string(),
            owner: Some(session.user.clone()),
            track_count: 0,
            cover_url: None,
        })
    }

    pub async fn add_tracks_to_playlist(
        &self,
        session: &YouTubeSession,
        playlist_id: &str,
        track_ids: &[String],
    ) -> Result<(), String> {
        let clean_pl = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);
        let actions: Vec<Value> = track_ids
            .iter()
            .map(|s| s.trim())
            .filter(|s| !s.is_empty())
            .map(|vid| {
                json!({
                    "action": "ACTION_ADD_VIDEO",
                    "addedVideoId": vid
                })
            })
            .collect();
        if actions.is_empty() {
            return Ok(());
        }
        let body = json!({
            "playlistId": clean_pl,
            "actions": actions
        });
        let _ = self.post_innertube("browse/edit_playlist", body, Some(session)).await?;
        Ok(())
    }

    pub async fn lyrics(
        &self,
        session: Option<&YouTubeSession>,
        video_id: &str,
    ) -> Result<Option<LyricsDto>, String> {
        let next = self
            .post_innertube(
                "next",
                json!({ "videoId": video_id, "isAudioOnly": true }),
                session,
            )
            .await?;
        let Some(lyrics_id) = find_lyrics_browse_id(&next) else {
            return Ok(None);
        };
        let browse = self
            .post_innertube("browse", json!({ "browseId": lyrics_id }), session)
            .await?;
        if let Some(plain) = extract_lyrics_text(&browse) {
            return Ok(Some(LyricsDto {
                synced_lrc: None,
                plain: Some(plain),
                source: "YouTube Music".into(),
            }));
        }
        Ok(None)
    }

    async fn ensure_visitor_data(&self) -> Option<String> {
        if let Some(cached) = self.visitor_data.lock().await.clone() {
            return Some(cached);
        }
        let body = json!({
            "context": {
                "client": {
                    "clientName": "WEB",
                    "clientVersion": "2.20250401.01.00"
                }
            }
        });
        let res = self
            .http
            .post("https://youtubei.googleapis.com/youtubei/v1/visitor_id?prettyPrint=false")
            .header(USER_AGENT, WEB_UA)
            .json(&body)
            .send()
            .await
            .ok()?;
        let val: Value = res.json().await.ok()?;
        let vd = val.pointer("/responseContext/visitorData")?.as_str()?.to_string();
        if vd.is_empty() {
            return None;
        }
        *self.visitor_data.lock().await = Some(vd.clone());
        Some(vd)
    }

    pub async fn resolve_playback(
        &self,
        session: Option<&YouTubeSession>,
        video_id: &str,
    ) -> Result<ResolvedAudio, String> {
        // 1) Cliente VISIONOS + visitorData: URLs directas Opus/AAC completas, sin cipher ni PO-token.
        //    Si el visitorData cacheado falla, se renueva una vez y se reintenta.
        for attempt in 0..2 {
            if attempt == 1 {
                *self.visitor_data.lock().await = None;
            }
            if let Some(vd) = self.ensure_visitor_data().await {
                let vision_ctx = json!({
                    "clientName": "VISIONOS",
                    "clientVersion": "0.1",
                    "visitorData": vd,
                    "hl": "en",
                    "gl": "US"
                });
                if let Ok(cands) = self
                    .resolve_with_client(video_id, vision_ctx, "101", "0.1", VISIONOS_UA, Some(&vd), None)
                    .await
                {
                    for cand in cands {
                        if self.probe_stream_for_ffmpeg(&cand).await {
                            return Ok(cand);
                        }
                    }
                }
            }
        }
        // 2) Fallback WEB_REMIX autenticado (pistas restringidas por edad / cuenta),
        //    solo si FFmpeg (sin cookies) puede leer la URL resultante.
        if let Some(sess) = session {
            let web_ctx = json!({
                "clientName": "WEB_REMIX",
                "clientVersion": "1.20250401.01.00",
                "hl": "en",
                "gl": "US"
            });
            if let Ok(cands) = self
                .resolve_with_client(video_id, web_ctx, "67", "1.20250401.01.00", WEB_UA, None, Some(sess))
                .await
            {
                for cand in cands {
                    if self.probe_stream_for_ffmpeg(&cand).await {
                        return Ok(cand);
                    }
                }
            }
        }
        Err("No se pudo obtener un stream directo de audio desde YouTube Music.".into())
    }

    /// Verifica con el mismo User-Agent que usa FFmpeg (y sin cookies) que googlevideo
    /// realmente sirve el audio completo y no devuelve 403 ni un preview truncado.
    async fn probe_stream_for_ffmpeg(&self, resolved: &ResolvedAudio) -> bool {
        let Ok(res) = self
            .http
            .get(&resolved.url)
            .header(USER_AGENT, FFMPEG_UA)
            .header("Range", "bytes=0-4095")
            .send()
            .await
        else {
            return false;
        };
        if !res.status().is_success() {
            return false;
        }
        // Si Content-Range indica archivo > 600 KB, también verificamos un byte pasado los 512 KB
        // para descartar URLs de preview que devuelven 403 más allá de los primeros 512 KB.
        let total_len = res
            .headers()
            .get("content-range")
            .and_then(|v| v.to_str().ok())
            .and_then(|s| s.rsplit('/').next())
            .and_then(|n| n.parse::<u64>().ok())
            .unwrap_or(0);
        if total_len > 600_000 {
            let Ok(mid) = self
                .http
                .get(&resolved.url)
                .header(USER_AGENT, FFMPEG_UA)
                .header("Range", "bytes=524288-524288")
                .send()
                .await
            else {
                return false;
            };
            if !mid.status().is_success() {
                return false;
            }
        }
        true
    }

    async fn resolve_with_client(
        &self,
        video_id: &str,
        client_ctx: Value,
        client_id_header: &str,
        client_version: &str,
        ua: &str,
        visitor_data: Option<&str>,
        session: Option<&YouTubeSession>,
    ) -> Result<Vec<ResolvedAudio>, String> {
        let body = json!({
            "videoId": video_id,
            "contentCheckOk": true,
            "racyCheckOk": true,
            "context": {
                "client": client_ctx
            }
        });
        let mut h = HeaderMap::new();
        h.insert(USER_AGENT, HeaderValue::from_str(ua).unwrap_or(HeaderValue::from_static(WEB_UA)));
        h.insert("X-YouTube-Client-Name", HeaderValue::from_str(client_id_header).unwrap());
        h.insert("X-YouTube-Client-Version", HeaderValue::from_str(client_version).unwrap());
        if let Some(vd) = visitor_data {
            if let Ok(v) = HeaderValue::from_str(vd) {
                h.insert("X-Goog-Visitor-Id", v);
            }
        }
        if let Some(sess) = session {
            if let Ok(v) = HeaderValue::from_str(&format_cookie_header(&sess.cookies)) {
                h.insert(COOKIE, v);
            }
            if let Some(sapisid) = extract_sapisid(&sess.cookies) {
                let now = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_secs();
                if let Ok(v) = HeaderValue::from_str(&sapisidhash(&sapisid, YTM_ORIGIN, now)) {
                    h.insert(AUTHORIZATION, v);
                }
            }
        }
        let res = self
            .http
            .post("https://youtubei.googleapis.com/youtubei/v1/player?prettyPrint=false")
            .headers(h)
            .json(&body)
            .send()
            .await
            .map_err(|e| e.to_string())?;
        if !res.status().is_success() {
            return Err(format!("HTTP {}", res.status().as_u16()));
        }
        let val: Value = res.json().await.map_err(|e| e.to_string())?;
        let ranked = pick_audio_formats_ranked(&val, ua);
        if ranked.is_empty() {
            return Err("Sin formato de audio directo en la respuesta.".into());
        }
        Ok(ranked)
    }

    pub async fn download_audio(&self, resolved: &ResolvedAudio) -> Result<Bytes, String> {
        let res = self
            .http
            .get(&resolved.url)
            .header(USER_AGENT, &resolved.user_agent)
            .send()
            .await
            .map_err(|e| format!("Error descargando stream de YouTube Music: {e}"))?;
        if !res.status().is_success() {
            return Err(format!("googlevideo devolvió HTTP {}", res.status().as_u16()));
        }
        res.bytes()
            .await
            .map_err(|e| format!("Error leyendo audio de YouTube Music: {e}"))
    }
}

pub fn extract_sapisid(cookies: &HashMap<String, String>) -> Option<String> {
    cookies
        .get("SAPISID")
        .or_else(|| cookies.get("__Secure-3PAPISID"))
        .or_else(|| cookies.get("__Secure-1PAPISID"))
        .filter(|s| !s.trim().is_empty())
        .cloned()
}

pub fn format_cookie_header(cookies: &HashMap<String, String>) -> String {
    cookies
        .iter()
        .map(|(k, v)| format!("{k}={v}"))
        .collect::<Vec<_>>()
        .join("; ")
}

pub fn sapisidhash(sapisid: &str, origin: &str, now_secs: u64) -> String {
    let mut hasher = Sha1::new();
    hasher.update(format!("{now_secs} {sapisid} {origin}").as_bytes());
    let digest = hex::encode(hasher.finalize());
    format!("SAPISIDHASH {now_secs}_{digest}")
}

/// Parsea un archivo `cookies.txt` (formato Netscape) o un string `k=v; k2=v2`.
pub fn parse_cookies_input(raw: &str) -> HashMap<String, String> {
    let mut map = HashMap::new();
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return map;
    }
    let is_netscape = trimmed.lines().any(|l| {
        let l = l.trim();
        !l.is_empty() && !l.starts_with('#') && l.split('\t').count() >= 7
    });
    if is_netscape {
        for line in trimmed.lines() {
            let line = line.trim();
            if line.is_empty() || (line.starts_with('#') && !line.starts_with("#HttpOnly_")) {
                continue;
            }
            let clean = line.strip_prefix("#HttpOnly_").unwrap_or(line);
            let cols: Vec<&str> = clean.split('\t').collect();
            if cols.len() >= 7 {
                let domain = cols[0].to_ascii_lowercase();
                if domain.contains("youtube.com") || domain.contains("google.com") {
                    map.insert(cols[5].to_string(), cols[6].to_string());
                }
            }
        }
        return map;
    }
    for part in trimmed.split(';') {
        if let Some((k, v)) = part.trim().split_once('=') {
            let k = k.trim();
            let v = v.trim();
            if !k.is_empty() {
                map.insert(k.to_string(), v.to_string());
            }
        }
    }
    map
}

#[cfg(test)]
fn pick_best_audio_format(val: &Value, ua: &str) -> Option<ResolvedAudio> {
    pick_audio_formats_ranked(val, ua).into_iter().next()
}

fn pick_audio_formats_ranked(val: &Value, ua: &str) -> Vec<ResolvedAudio> {
    let Some(formats) = val
        .get("streamingData")
        .and_then(|s| s.get("adaptiveFormats"))
        .and_then(Value::as_array)
    else {
        return Vec::new();
    };
    let mut scored: Vec<(u32, ResolvedAudio)> = Vec::new();
    for f in formats {
        let Some(url) = f.get("url").and_then(Value::as_str) else { continue };
        let mime = f.get("mimeType").and_then(Value::as_str).unwrap_or("");
        if !mime.starts_with("audio/") {
            continue;
        }
        let bitrate = f.get("bitrate").and_then(Value::as_u64).unwrap_or(0) as u32;
        let is_opus = mime.contains("opus");
        let score = bitrate + if is_opus { 40_000 } else { 0 };
        let codec = if is_opus { "opus" } else { "aac" }.to_string();
        let content_type = mime.split(';').next().unwrap_or("audio/mp4").trim().to_string();
        let sample_rate = f
            .get("audioSampleRate")
            .and_then(|v| v.as_str().and_then(|s| s.parse().ok()).or_else(|| v.as_u64().map(|n| n as u32)));
        let duration_ms = f
            .get("approxDurationMs")
            .and_then(|v| v.as_str().and_then(|s| s.parse().ok()).or_else(|| v.as_u64()))
            .unwrap_or(0);
        let expires_at = url::Url::parse(url)
            .ok()
            .and_then(|u| {
                u.query_pairs()
                    .find(|(k, _)| k == "expire")
                    .and_then(|(_, v)| v.parse::<u64>().ok())
            });
        scored.push((
            score,
            ResolvedAudio {
                url: url.to_string(),
                user_agent: ua.to_string(),
                content_type,
                codec,
                sample_rate,
                bitrate_kbps: if bitrate > 0 { Some(bitrate as f64 / 1000.0) } else { None },
                duration_ms,
                expires_at,
            },
        ));
    }
    scored.sort_by(|a, b| b.0.cmp(&a.0));
    scored.into_iter().map(|(_, r)| r).collect()
}

fn extract_error(val: &Value, status: u16) -> String {
    if let Some(msg) = val
        .get("error")
        .and_then(|e| e.get("message").and_then(Value::as_str).or_else(|| e.as_str()))
    {
        return msg.to_string();
    }
    format!("YouTube Music devolvió HTTP {status}.")
}

fn runs_text(val: &Value) -> String {
    if let Some(s) = val.get("simpleText").and_then(Value::as_str) {
        return s.to_string();
    }
    val.get("runs")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .filter_map(|r| r.get("text").and_then(Value::as_str))
                .collect::<String>()
        })
        .unwrap_or_default()
}

fn last_thumb(val: &Value) -> Option<String> {
    let arr = val
        .pointer("/thumbnail/musicThumbnailRenderer/thumbnail/thumbnails")
        .or_else(|| val.pointer("/thumbnailRenderer/musicThumbnailRenderer/thumbnail/thumbnails"))
        .or_else(|| val.pointer("/thumbnails"))
        .and_then(Value::as_array)?;
    arr.last()
        .and_then(|t| t.get("url").and_then(Value::as_str))
        .map(str::to_string)
}

fn parse_duration_ms(text: &str) -> u64 {
    let parts: Vec<u64> = text
        .trim()
        .split(':')
        .filter_map(|p| p.parse::<u64>().ok())
        .collect();
    match parts.as_slice() {
        [m, s] => (m * 60 + s) * 1000,
        [h, m, s] => (h * 3600 + m * 60 + s) * 1000,
        _ => 0,
    }
}

fn find_account_name(val: &Value) -> Option<String> {
    if let Some(obj) = val.as_object() {
        if let Some(hdr) = obj.get("activeAccountHeaderRenderer") {
            let name = runs_text(hdr.get("accountName").unwrap_or(&Value::Null));
            if !name.trim().is_empty() {
                return Some(name.trim().to_string());
            }
        }
        for v in obj.values() {
            if let Some(n) = find_account_name(v) {
                return Some(n);
            }
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            if let Some(n) = find_account_name(v) {
                return Some(n);
            }
        }
    }
    None
}

fn find_continuation(val: &Value) -> Option<String> {
    if let Some(obj) = val.as_object() {
        if let Some(tok) = val
            .pointer("/nextContinuationData/continuation")
            .and_then(Value::as_str)
        {
            return Some(tok.to_string());
        }
        for v in obj.values() {
            if let Some(t) = find_continuation(v) {
                return Some(t);
            }
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            if let Some(t) = find_continuation(v) {
                return Some(t);
            }
        }
    }
    None
}

fn parse_track_from_mrlir(item: &Value) -> Option<TrackDto> {
    let video_id = item
        .pointer("/playlistItemData/videoId")
        .or_else(|| item.pointer("/overlay/musicItemThumbnailOverlayRenderer/content/musicPlayButtonRenderer/playNavigationEndpoint/watchEndpoint/videoId"))
        .and_then(Value::as_str)?;
    let cols = item.get("flexColumns").and_then(Value::as_array)?;
    let title = cols
        .first()
        .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
        .map(runs_text)
        .unwrap_or_default();
    if title.is_empty() {
        return None;
    }

    let mut artist = String::new();
    let mut album: Option<String> = None;
    let mut duration_ms = 0u64;

    if let Some(c1) = cols.get(1).and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text/runs")).and_then(Value::as_array) {
        let mut parts = Vec::new();
        for run in c1 {
            let txt = run.get("text").and_then(Value::as_str).unwrap_or("").trim();
            if txt.is_empty() || txt == "•" || txt == "·" || txt == "Song" || txt == "Video" {
                continue;
            }
            let d = parse_duration_ms(txt);
            if d > 0 {
                duration_ms = d;
                continue;
            }
            let page_type = run
                .pointer("/navigationEndpoint/browseEndpoint/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
                .and_then(Value::as_str)
                .unwrap_or("");
            if page_type == "MUSIC_PAGE_TYPE_ALBUM" {
                album = Some(txt.to_string());
            } else {
                parts.push(txt.to_string());
            }
        }
        if !parts.is_empty() {
            artist = parts[0].clone();
            if album.is_none() && parts.len() > 1 && !parts[1].contains("plays") && !parts[1].contains("views") {
                album = Some(parts[1].clone());
            }
        }
    }

    if duration_ms == 0 {
        if let Some(fixed) = item.get("fixedColumns").and_then(Value::as_array) {
            for fc in fixed {
                let txt = runs_text(
                    fc.pointer("/musicResponsiveListItemFixedColumnRenderer/text")
                        .unwrap_or(&Value::Null),
                );
                let d = parse_duration_ms(&txt);
                if d > 0 {
                    duration_ms = d;
                    break;
                }
            }
        }
    }

    let cover_url = last_thumb(item).or_else(|| Some(format!("https://i.ytimg.com/vi/{video_id}/hqdefault.jpg")));
    Some(TrackDto {
        id: video_id.to_string(),
        title,
        artist,
        album,
        duration_ms,
        isrc: None,
        cover_url,
    })
}

fn collect_tracks(val: &Value, out: &mut Vec<TrackDto>) {
    if let Some(obj) = val.as_object() {
        if let Some(m) = obj.get("musicResponsiveListItemRenderer") {
            if let Some(t) = parse_track_from_mrlir(m) {
                out.push(t);
            }
            return;
        }
        for v in obj.values() {
            collect_tracks(v, out);
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            collect_tracks(v, out);
        }
    }
}

pub fn parse_search_response(val: &Value) -> SearchDto {
    let mut dto = SearchDto {
        tracks: Vec::new(),
        albums: Vec::new(),
        artists: Vec::new(),
        playlists: Vec::new(),
    };
    collect_search_items(val, &mut dto);
    dto
}

fn collect_search_items(val: &Value, out: &mut SearchDto) {
    if let Some(obj) = val.as_object() {
        if let Some(m) = obj.get("musicResponsiveListItemRenderer") {
            let browse_id = m
                .pointer("/navigationEndpoint/browseEndpoint/browseId")
                .and_then(Value::as_str)
                .unwrap_or("");
            let page_type = m
                .pointer("/navigationEndpoint/browseEndpoint/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
                .and_then(Value::as_str)
                .unwrap_or("");
            let cols = m.get("flexColumns").and_then(Value::as_array);
            let title = cols
                .and_then(|c| c.first())
                .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
                .map(runs_text)
                .unwrap_or_default();
            let sub = cols
                .and_then(|c| c.get(1))
                .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
                .map(runs_text)
                .unwrap_or_default();

            if page_type == "MUSIC_PAGE_TYPE_ALBUM" || browse_id.starts_with("MPREb_") {
                if !browse_id.is_empty() && !title.is_empty() {
                    let parts: Vec<&str> = sub.split('•').map(str::trim).collect();
                    let artist = parts.get(1).copied().unwrap_or("").to_string();
                    let year = parts.last().and_then(|s| s.parse::<i32>().ok());
                    out.albums.push(AlbumDto {
                        id: browse_id.to_string(),
                        title,
                        artist,
                        year,
                        track_count: 0,
                        cover_url: last_thumb(m),
                    });
                }
            } else if page_type == "MUSIC_PAGE_TYPE_ARTIST" || browse_id.starts_with("UC") {
                if !browse_id.is_empty() && !title.is_empty() {
                    out.artists.push(ArtistDto {
                        id: browse_id.to_string(),
                        name: title,
                        cover_url: last_thumb(m),
                    });
                }
            } else if page_type == "MUSIC_PAGE_TYPE_PLAYLIST" || browse_id.starts_with("VL") {
                if !browse_id.is_empty() && !title.is_empty() {
                    out.playlists.push(PlaylistDto {
                        id: browse_id.strip_prefix("VL").unwrap_or(browse_id).to_string(),
                        name: title,
                        owner: None,
                        track_count: 0,
                        cover_url: last_thumb(m),
                    });
                }
            } else if let Some(t) = parse_track_from_mrlir(m) {
                out.tracks.push(t);
            }
            return;
        }
        for v in obj.values() {
            collect_search_items(v, out);
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            collect_search_items(v, out);
        }
    }
}

fn parse_library_playlists(val: &Value) -> Vec<PlaylistDto> {
    let mut out = Vec::new();
    collect_two_row_playlists(val, &mut out);
    out
}

fn collect_two_row_playlists(val: &Value, out: &mut Vec<PlaylistDto>) {
    if let Some(obj) = val.as_object() {
        if let Some(t) = obj.get("musicTwoRowItemRenderer") {
            let browse_id = t
                .pointer("/navigationEndpoint/browseEndpoint/browseId")
                .and_then(Value::as_str)
                .unwrap_or("");
            let name = runs_text(t.get("title").unwrap_or(&Value::Null));
            if !browse_id.is_empty() && !name.is_empty() && browse_id != "SE" {
                let id = browse_id.strip_prefix("VL").unwrap_or(browse_id).to_string();
                out.push(PlaylistDto {
                    id,
                    name,
                    owner: None,
                    track_count: 0,
                    cover_url: last_thumb(t),
                });
            }
            return;
        }
        for v in obj.values() {
            collect_two_row_playlists(v, out);
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            collect_two_row_playlists(v, out);
        }
    }
}

fn parse_library_albums(val: &Value) -> Vec<AlbumDto> {
    let mut out = Vec::new();
    collect_two_row_albums(val, &mut out);
    out
}

fn collect_two_row_albums(val: &Value, out: &mut Vec<AlbumDto>) {
    if let Some(obj) = val.as_object() {
        if let Some(t) = obj.get("musicTwoRowItemRenderer") {
            let browse_id = t
                .pointer("/navigationEndpoint/browseEndpoint/browseId")
                .and_then(Value::as_str)
                .unwrap_or("");
            let title = runs_text(t.get("title").unwrap_or(&Value::Null));
            let sub = runs_text(t.get("subtitle").unwrap_or(&Value::Null));
            if browse_id.starts_with("MPREb_") && !title.is_empty() {
                let parts: Vec<&str> = sub.split('•').map(str::trim).collect();
                let artist = parts.get(1).copied().unwrap_or("").to_string();
                let year = parts.last().and_then(|s| s.parse::<i32>().ok());
                out.push(AlbumDto {
                    id: browse_id.to_string(),
                    title,
                    artist,
                    year,
                    track_count: 0,
                    cover_url: last_thumb(t),
                });
            }
            return;
        }
        for v in obj.values() {
            collect_two_row_albums(v, out);
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            collect_two_row_albums(v, out);
        }
    }
}

fn parse_library_artists(val: &Value) -> Vec<ArtistDto> {
    let mut out = Vec::new();
    collect_mrlir_artists(val, &mut out);
    out
}

fn collect_mrlir_artists(val: &Value, out: &mut Vec<ArtistDto>) {
    if let Some(obj) = val.as_object() {
        if let Some(m) = obj.get("musicResponsiveListItemRenderer") {
            let browse_id = m
                .pointer("/navigationEndpoint/browseEndpoint/browseId")
                .and_then(Value::as_str)
                .unwrap_or("");
            let name = m
                .pointer("/flexColumns/0/musicResponsiveListItemFlexColumnRenderer/text")
                .map(runs_text)
                .unwrap_or_default();
            if !browse_id.is_empty() && !name.is_empty() {
                out.push(ArtistDto {
                    id: browse_id.to_string(),
                    name,
                    cover_url: last_thumb(m),
                });
            }
            return;
        }
        for v in obj.values() {
            collect_mrlir_artists(v, out);
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            collect_mrlir_artists(v, out);
        }
    }
}

fn find_lyrics_browse_id(val: &Value) -> Option<String> {
    if let Some(obj) = val.as_object() {
        if let Some(ep) = obj.get("browseEndpoint") {
            let pt = ep
                .pointer("/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
                .and_then(Value::as_str);
            if pt == Some("MUSIC_PAGE_TYPE_TRACK_LYRICS") {
                return ep.get("browseId").and_then(Value::as_str).map(str::to_string);
            }
        }
        for v in obj.values() {
            if let Some(id) = find_lyrics_browse_id(v) {
                return Some(id);
            }
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            if let Some(id) = find_lyrics_browse_id(v) {
                return Some(id);
            }
        }
    }
    None
}

fn extract_lyrics_text(val: &Value) -> Option<String> {
    if let Some(obj) = val.as_object() {
        if let Some(r) = obj.get("musicDescriptionShelfRenderer") {
            let text = runs_text(r.get("description").unwrap_or(&Value::Null));
            if !text.trim().is_empty() {
                return Some(text);
            }
        }
        for v in obj.values() {
            if let Some(t) = extract_lyrics_text(v) {
                return Some(t);
            }
        }
    } else if let Some(arr) = val.as_array() {
        for v in arr {
            if let Some(t) = extract_lyrics_text(v) {
                return Some(t);
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn computes_sapisidhash_rfc_format() {
        let h = sapisidhash("test_sapisid", "https://music.youtube.com", 1700000000);
        assert!(h.starts_with("SAPISIDHASH 1700000000_"));
        assert_eq!(h.len(), "SAPISIDHASH 1700000000_".len() + 40);
    }

    #[test]
    fn parses_netscape_and_header_cookies() {
        let netscape = "# Netscape HTTP Cookie File\n.youtube.com\tTRUE\t/\tTRUE\t0\tSAPISID\tabc123\n#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t0\tSID\txyz789\n";
        let m = parse_cookies_input(netscape);
        assert_eq!(m.get("SAPISID").map(String::as_str), Some("abc123"));
        assert_eq!(m.get("SID").map(String::as_str), Some("xyz789"));

        let hdr = parse_cookies_input("SAPISID=foo; HSID=bar");
        assert_eq!(hdr.get("SAPISID").map(String::as_str), Some("foo"));
        assert_eq!(hdr.get("HSID").map(String::as_str), Some("bar"));
    }

    #[test]
    fn parses_innertube_search_track_and_duration() {
        let sample = json!({
            "contents": {
                "musicResponsiveListItemRenderer": {
                    "playlistItemData": { "videoId": "dQw4w9WgXcQ" },
                    "flexColumns": [
                        { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "Never Gonna Give You Up" }] } } },
                        { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [
                            { "text": "Rick Astley" },
                            { "text": " • " },
                            { "text": "3:33" }
                        ] } } }
                    ]
                }
            }
        });
        let res = parse_search_response(&sample);
        assert_eq!(res.tracks.len(), 1);
        assert_eq!(res.tracks[0].id, "dQw4w9WgXcQ");
        assert_eq!(res.tracks[0].artist, "Rick Astley");
        assert_eq!(res.tracks[0].duration_ms, 213_000);
    }

    #[test]
    fn picks_opus_over_aac_when_available() {
        let player = json!({
            "streamingData": {
                "adaptiveFormats": [
                    { "url": "https://gv/aac", "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"", "bitrate": 130000, "audioSampleRate": "44100", "approxDurationMs": "180000" },
                    { "url": "https://gv/opus", "mimeType": "audio/webm; codecs=\"opus\"", "bitrate": 140000, "audioSampleRate": "48000", "approxDurationMs": "180000" }
                ]
            }
        });
        let picked = pick_best_audio_format(&player, "ua").unwrap();
        assert_eq!(picked.codec, "opus");
        assert_eq!(picked.sample_rate, Some(48000));
        assert_eq!(picked.duration_ms, 180000);
    }
}
