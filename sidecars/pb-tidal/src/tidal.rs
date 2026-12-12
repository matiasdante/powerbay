use base64::{engine::general_purpose::{STANDARD as B64, URL_SAFE_NO_PAD}, Engine as _};
use bytes::{Bytes, BytesMut};
use quick_xml::events::Event;
use quick_xml::Reader;
use rand::RngCore;
use reqwest::Client;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::fmt::Write as _;
use std::path::PathBuf;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;
use url::Url;

const AUTH_BASE: &str = "https://auth.tidal.com/v1/oauth2";
const LOGIN_BASE: &str = "https://login.tidal.com/authorize";
const API_BASE: &str = "https://api.tidal.com/v1";
const DEVICE_SCOPE: &str = "r_usr w_usr w_sub";
const PKCE_SCOPE: &str = "user.read collection.read playlists.read playlists.write search.read playback";
const DEFAULT_REDIRECT_URI: &str = "http://localhost:8899/callback";
// Credenciales Device Code integradas por defecto en bjarneo/cliamp (external/tidal/creds.go)
// y cliente Android de TIDAL usado por sonora-tui para conservar FLAC Hi-Res/Lossless.
const DEFAULT_CLIENT_ID: &str = "fX2JxdmntZWK0ixT";
const DEFAULT_CLIENT_SECRET: &str = "1Nn9AfDAjxrgJFJbKNWLeAyKGVGmINuXPPLHVXAvxAg=";
const APP_CLIENT_ID: &str = "6BDSRdpK9hqEBTgU";
const APP_CLIENT_SECRET: &str = "xeuPmY7nbpZ9IIbLAcQ93shka1VNheUAqN6IcszjTG8=";

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TidalSession {
    pub access_token: String,
    #[serde(default)]
    pub refresh_token: Option<String>,
    #[serde(default)]
    pub expires_at: u64,
    #[serde(default)]
    pub user_id: Option<u64>,
    #[serde(default)]
    pub username: String,
    #[serde(default = "default_country")]
    pub country_code: String,
    #[serde(default)]
    pub client_id: String,
    #[serde(default)]
    pub client_secret: String,
}

fn default_country() -> String {
    "US".to_string()
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DeviceStartResponse {
    pub mode: String,
    pub device_code: String,
    pub user_code: String,
    pub verification_uri: String,
    pub expires_in: u64,
    pub interval: u64,
}

pub struct PkcePending {
    pub state_id: String,
    pub verification_uri: String,
    pub rx: tokio::sync::oneshot::Receiver<Result<TidalSession, String>>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DevicePollResponse {
    pub status: String,
    pub user: Option<String>,
    pub session: Option<TidalSession>,
    pub error: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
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

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AlbumDto {
    pub id: String,
    pub title: String,
    pub artist: String,
    pub year: Option<i32>,
    pub track_count: u32,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ArtistDto {
    pub id: String,
    pub name: String,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaylistDto {
    pub id: String,
    pub name: String,
    pub owner: Option<String>,
    pub track_count: u32,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TrackPageDto {
    pub tracks: Vec<TrackDto>,
    pub total: usize,
    pub offset: usize,
    pub limit: usize,
    pub has_more: bool,
}

#[derive(Clone, Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SearchDto {
    pub tracks: Vec<TrackDto>,
    pub albums: Vec<AlbumDto>,
    pub artists: Vec<ArtistDto>,
    pub playlists: Vec<PlaylistDto>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LyricsDto {
    pub synced_lrc: Option<String>,
    pub plain: Option<String>,
    pub source: String,
}

#[derive(Clone, Debug)]
pub enum StreamSource {
    DirectUrl { url: String, content_type: String },
    DashSegments { urls: Vec<String>, content_type: String },
}

#[derive(Clone, Debug)]
pub struct ResolvedAudio {
    pub codec: String,
    pub sample_rate: Option<u32>,
    pub bit_depth: Option<u32>,
    pub bitrate_kbps: Option<f64>,
    pub duration_ms: u64,
    pub source: StreamSource,
}

pub struct TidalClient {
    http: Client,
}

impl TidalClient {
    pub fn new() -> Self {
        static INIT: std::sync::Once = std::sync::Once::new();
        INIT.call_once(|| {
            let _ = rustls::crypto::ring::default_provider().install_default();
        });
        let http = Client::builder()
            .user_agent("PowerBay/0.3 pb-tidal")
            .build()
            .expect("reqwest client");
        Self { http }
    }

    pub fn now_unix() -> u64 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0)
    }

    /// Resuelve client_id / client_secret desde argumento explícito, entorno, cliamp local o el par integrado de cliamp.
    pub fn resolve_client_creds(
        explicit_id: Option<&str>,
        explicit_secret: Option<&str>,
    ) -> Result<(String, String), String> {
        let id = explicit_id.map(str::trim).filter(|s| !s.is_empty()).map(str::to_string);
        let secret = explicit_secret.map(str::trim).unwrap_or("").to_string();
        if let Some(cid) = id {
            return Ok((cid, secret));
        }
        if let Ok(cid) = std::env::var("PB_TIDAL_CLIENT_ID") {
            let cid = cid.trim().to_string();
            if !cid.is_empty() {
                let sec = std::env::var("PB_TIDAL_CLIENT_SECRET").unwrap_or_default();
                return Ok((cid, sec.trim().to_string()));
            }
        }
        if let Some(creds) = read_cliamp_tidal_creds() {
            return Ok(creds);
        }
        Ok((DEFAULT_CLIENT_ID.to_string(), DEFAULT_CLIENT_SECRET.to_string()))
    }

    pub fn resolve_redirect_uri(explicit_uri: Option<&str>) -> String {
        if let Some(u) = explicit_uri.map(str::trim).filter(|s| !s.is_empty()) {
            return u.to_string();
        }
        if let Ok(u) = std::env::var("PB_TIDAL_REDIRECT_URI") {
            let u = u.trim().to_string();
            if !u.is_empty() {
                return u;
            }
        }
        DEFAULT_REDIRECT_URI.to_string()
    }

    pub async fn start_pkce_auth(
        &self,
        client_id: &str,
        client_secret: &str,
        redirect_uri: &str,
    ) -> Result<PkcePending, String> {
        let parsed = Url::parse(redirect_uri)
            .map_err(|_| format!("Redirect URI inválida para TIDAL: {redirect_uri}"))?;
        let port = parsed.port_or_known_default().unwrap_or(8899);
        let expected_path = parsed.path().to_string();
        let listener = TcpListener::bind(("127.0.0.1", port))
            .await
            .map_err(|e| format!("No se pudo escuchar en el puerto {port} para el login PKCE de TIDAL: {e}"))?;

        let mut verifier_bytes = [0u8; 32];
        rand::rng().fill_bytes(&mut verifier_bytes);
        let verifier = URL_SAFE_NO_PAD.encode(verifier_bytes);
        let challenge = URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.as_bytes()));

        let mut state_bytes = [0u8; 16];
        rand::rng().fill_bytes(&mut state_bytes);
        let csrf = URL_SAFE_NO_PAD.encode(state_bytes);

        let scope = std::env::var("PB_TIDAL_SCOPE")
            .ok()
            .filter(|s| !s.trim().is_empty())
            .unwrap_or_else(|| PKCE_SCOPE.to_string());

        let mut url = Url::parse(LOGIN_BASE).unwrap();
        url.query_pairs_mut()
            .append_pair("response_type", "code")
            .append_pair("client_id", client_id)
            .append_pair("redirect_uri", redirect_uri)
            .append_pair("scope", &scope)
            .append_pair("code_challenge_method", "S256")
            .append_pair("code_challenge", &challenge)
            .append_pair("state", &csrf);

        let verification_uri = url.to_string();
        let state_id = format!("pkce:{csrf}");
        let (tx, rx) = tokio::sync::oneshot::channel();
        let http = self.http.clone();
        let cid = client_id.to_string();
        let sec = client_secret.to_string();
        let ruri = redirect_uri.to_string();
        let csrf_expected = csrf.clone();

        tokio::spawn(async move {
            let res = finish_pkce_auth(&http, listener, &expected_path, &csrf_expected, &cid, &sec, &ruri, &verifier).await;
            let _ = tx.send(res);
        });

        Ok(PkcePending {
            state_id,
            verification_uri,
            rx,
        })
    }

    pub async fn start_device_auth(
        &self,
        client_id: &str,
    ) -> Result<DeviceStartResponse, String> {
        let res = self
            .http
            .post(format!("{AUTH_BASE}/device_authorization"))
            .form(&[("client_id", client_id), ("scope", DEVICE_SCOPE)])
            .send()
            .await
            .map_err(|e| format!("No se pudo conectar con TIDAL: {e}"))?;

        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("Respuesta inválida de TIDAL: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&body, status.as_u16()));
        }

        let device_code = str_field(&body, "deviceCode").ok_or("TIDAL no devolvió deviceCode.")?;
        let user_code = str_field(&body, "userCode").ok_or("TIDAL no devolvió userCode.")?;
        let raw_uri = str_field(&body, "verificationUriComplete")
            .or_else(|| str_field(&body, "verificationUri"))
            .unwrap_or_else(|| format!("https://link.tidal.com/{user_code}"));
        let verification_uri = if raw_uri.starts_with("http") {
            raw_uri
        } else {
            format!("https://{raw_uri}")
        };
        let expires_in = body.get("expiresIn").and_then(Value::as_u64).unwrap_or(300);
        let interval = body.get("interval").and_then(Value::as_u64).unwrap_or(5);

        Ok(DeviceStartResponse {
            mode: "device".into(),
            device_code,
            user_code,
            verification_uri,
            expires_in,
            interval,
        })
    }

    pub async fn poll_device_auth(
        &self,
        client_id: &str,
        client_secret: &str,
        device_code: &str,
    ) -> Result<DevicePollResponse, String> {
        let mut form = vec![
            ("client_id", client_id),
            ("device_code", device_code),
            ("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
            ("scope", DEVICE_SCOPE),
        ];
        if !client_secret.is_empty() {
            form.push(("client_secret", client_secret));
        }

        let res = self
            .http
            .post(format!("{AUTH_BASE}/token"))
            .form(&form)
            .send()
            .await
            .map_err(|e| format!("Error al consultar TIDAL: {e}"))?;

        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("Respuesta inválida de TIDAL: {e}"))?;
        if !status.is_success() {
            let err = body.get("error").and_then(Value::as_str).unwrap_or("");
            return match err {
                "authorization_pending" | "slow_down" => Ok(DevicePollResponse {
                    status: "pending".into(),
                    user: None,
                    session: None,
                    error: None,
                }),
                "expired_token" => Ok(DevicePollResponse {
                    status: "expired".into(),
                    user: None,
                    session: None,
                    error: Some("El código venció; volvé a intentar.".into()),
                }),
                _ => Err(extract_error(&body, status.as_u16())),
            };
        }

        let access = str_field(&body, "access_token").ok_or("TIDAL no devolvió access_token.")?;
        let refresh = str_field(&body, "refresh_token");
        let expires_in = body.get("expires_in").and_then(Value::as_u64).unwrap_or(86400);

        let user_val = body.get("user");
        let user_id = user_val
            .and_then(|u| u.get("userId"))
            .and_then(Value::as_u64);
        let country_code = user_val
            .and_then(|u| u.get("countryCode"))
            .and_then(Value::as_str)
            .unwrap_or("US")
            .to_string();
        let username = user_val
            .and_then(|u| {
                u.get("username")
                    .or_else(|| u.get("fullName"))
                    .or_else(|| u.get("email"))
            })
            .and_then(Value::as_str)
            .unwrap_or("usuario de TIDAL")
            .to_string();

        let mut session = TidalSession {
            access_token: access,
            refresh_token: refresh,
            expires_at: Self::now_unix() + expires_in,
            user_id,
            username,
            country_code,
            client_id: client_id.to_string(),
            client_secret: client_secret.to_string(),
        };
        if client_id == DEFAULT_CLIENT_ID {
            let _ = self.upgrade_to_app_client(&mut session).await;
        }
        if session.user_id.is_none() || session.username == "usuario de TIDAL" {
            let _ = self.populate_user(&mut session).await;
        }

        Ok(DevicePollResponse {
            status: "ok".into(),
            user: Some(session.username.clone()),
            session: Some(session),
            error: None,
        })
    }

    async fn upgrade_to_app_client(&self, session: &mut TidalSession) -> Result<(), String> {
        let mut upgraded = session.clone();
        self.try_refresh_with(&mut upgraded, APP_CLIENT_ID, APP_CLIENT_SECRET).await?;
        *session = upgraded;
        Ok(())
    }

    async fn try_refresh_with(
        &self,
        session: &mut TidalSession,
        client_id: &str,
        client_secret: &str,
    ) -> Result<(), String> {
        let refresh = session
            .refresh_token
            .clone()
            .ok_or_else(|| "La sesión de TIDAL venció; volvé a conectar.".to_string())?;
        let mut form = vec![
            ("grant_type", "refresh_token"),
            ("refresh_token", refresh.as_str()),
            ("client_id", client_id),
            ("scope", DEVICE_SCOPE),
        ];
        if !client_secret.is_empty() {
            form.push(("client_secret", client_secret));
        }
        let res = self
            .http
            .post(format!("{AUTH_BASE}/token"))
            .form(&form)
            .send()
            .await
            .map_err(|e| format!("Error al refrescar TIDAL: {e}"))?;
        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("Respuesta inválida al refrescar TIDAL: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&body, status.as_u16()));
        }
        session.access_token = str_field(&body, "access_token").ok_or("TIDAL no devolvió access_token.")?;
        if let Some(rt) = str_field(&body, "refresh_token") {
            session.refresh_token = Some(rt);
        }
        let expires_in = body.get("expires_in").and_then(Value::as_u64).unwrap_or(86400);
        session.expires_at = Self::now_unix() + expires_in;
        session.client_id = client_id.to_string();
        session.client_secret = client_secret.to_string();
        Ok(())
    }

    pub async fn ensure_fresh(&self, session: &mut TidalSession) -> Result<(), String> {
        if !session.access_token.is_empty() && session.expires_at > Self::now_unix() + 60 {
            return Ok(());
        }
        let cid = session.client_id.clone();
        let sec = session.client_secret.clone();
        if cid == DEFAULT_CLIENT_ID {
            if self.try_refresh_with(session, APP_CLIENT_ID, APP_CLIENT_SECRET).await.is_err() {
                self.try_refresh_with(session, &cid, &sec).await?;
            }
        } else if cid == APP_CLIENT_ID {
            if self.try_refresh_with(session, APP_CLIENT_ID, APP_CLIENT_SECRET).await.is_err() {
                self.try_refresh_with(session, DEFAULT_CLIENT_ID, DEFAULT_CLIENT_SECRET).await?;
            }
        } else {
            self.try_refresh_with(session, &cid, &sec).await?;
        }
        if session.user_id.is_none() {
            let _ = self.populate_user(session).await;
        }
        Ok(())
    }

    pub async fn populate_user(&self, session: &mut TidalSession) -> Result<(), String> {
        if let Ok(val) = self.get_json(session, "/sessions", &[]).await {
            if let Some(uid) = val.get("userId").and_then(Value::as_u64) {
                session.user_id = Some(uid);
            }
            if let Some(cc) = val.get("countryCode").and_then(Value::as_str) {
                session.country_code = cc.to_string();
            }
        }
        if session.user_id.is_none() {
            session.user_id = jwt_user_id(&session.access_token);
        }
        if let Some(uid) = session.user_id {
            if let Ok(u) = self.get_json(session, &format!("/users/{uid}"), &[]).await {
                if let Some(name) = str_field(&u, "username")
                    .or_else(|| str_field(&u, "fullName"))
                    .or_else(|| str_field(&u, "firstName"))
                {
                    session.username = name;
                }
            }
        }
        Ok(())
    }

    async fn get_json(&self, session: &TidalSession, path: &str, query: &[(&str, &str)]) -> Result<Value, String> {
        let mut req = self
            .http
            .get(format!("{API_BASE}{path}"))
            .bearer_auth(&session.access_token)
            .query(&[("countryCode", session.country_code.as_str())]);
        if !query.is_empty() {
            req = req.query(query);
        }
        let res = req.send().await.map_err(|e| format!("Error de red con TIDAL: {e}"))?;
        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("JSON inválido de TIDAL: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&body, status.as_u16()));
        }
        Ok(body)
    }

    pub async fn search(
        &self,
        session: &mut TidalSession,
        query: &str,
        kind: &str,
        limit: u32,
    ) -> Result<SearchDto, String> {
        self.ensure_fresh(session).await?;
        let lim = limit.clamp(1, 50).to_string();
        let types = match kind {
            "tracks" => "TRACKS",
            "albums" => "ALBUMS",
            "artists" => "ARTISTS",
            "playlists" => "PLAYLISTS",
            _ => "TRACKS,ALBUMS,ARTISTS,PLAYLISTS",
        };
        let val = self
            .get_json(session, "/search", &[("query", query), ("types", types), ("limit", &lim)])
            .await?;
        Ok(parse_search_response(&val))
    }

    pub async fn playlists(&self, session: &mut TidalSession) -> Result<Vec<PlaylistDto>, String> {
        self.ensure_fresh(session).await?;
        let uid = session.user_id.ok_or("No se conoce el userId de TIDAL.")?;
        let mut list = vec![PlaylistDto {
            id: "liked".into(),
            name: "Canciones que me gustan".into(),
            owner: Some(session.username.clone()),
            track_count: 0,
            cover_url: None,
        }];
        let val = self
            .get_json(session, &format!("/users/{uid}/playlists"), &[("limit", "100")])
            .await?;
        if let Some(items) = val.get("items").and_then(Value::as_array) {
            for p in items {
                if let Some(dto) = parse_playlist(p) {
                    list.push(dto);
                }
            }
        }
        Ok(list)
    }

    pub async fn create_playlist(
        &self,
        session: &mut TidalSession,
        name: &str,
        description: Option<&str>,
    ) -> Result<PlaylistDto, String> {
        let name = name.trim();
        if name.is_empty() {
            return Err("El nombre de la lista no puede estar vacío.".into());
        }
        self.ensure_fresh(session).await?;
        let uid = session.user_id.ok_or("No se conoce el userId de TIDAL.")?;
        let res = self
            .http
            .post(format!("{API_BASE}/users/{uid}/playlists"))
            .bearer_auth(&session.access_token)
            .query(&[("countryCode", session.country_code.as_str())])
            .form(&[("title", name), ("description", description.unwrap_or(""))])
            .send()
            .await
            .map_err(|e| format!("Error de red con TIDAL: {e}"))?;
        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("JSON inválido de TIDAL: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&body, status.as_u16()));
        }
        let id = body
            .get("uuid")
            .or_else(|| body.get("id"))
            .and_then(Value::as_str)
            .ok_or_else(|| "TIDAL no devolvió el ID de la lista creada.".to_string())?
            .to_string();
        let returned_name = body
            .get("title")
            .and_then(Value::as_str)
            .unwrap_or(name)
            .to_string();
        Ok(PlaylistDto {
            id,
            name: returned_name,
            owner: Some(session.username.clone()),
            track_count: 0,
            cover_url: None,
        })
    }

    pub async fn add_tracks_to_playlist(
        &self,
        session: &mut TidalSession,
        id: &str,
        track_ids: &[String],
    ) -> Result<(), String> {
        let ids: Vec<&str> = track_ids.iter().map(String::as_str).filter(|s| !s.trim().is_empty()).collect();
        if ids.is_empty() {
            return Ok(());
        }
        self.ensure_fresh(session).await?;
        let meta = self
            .http
            .get(format!("{API_BASE}/playlists/{id}"))
            .bearer_auth(&session.access_token)
            .query(&[("countryCode", session.country_code.as_str())])
            .send()
            .await
            .map_err(|e| format!("Error de red con TIDAL: {e}"))?;
        let etag = meta
            .headers()
            .get("etag")
            .and_then(|v| v.to_str().ok())
            .unwrap_or("*")
            .to_string();
        let joined = ids.join(",");
        let res = self
            .http
            .post(format!("{API_BASE}/playlists/{id}/items"))
            .bearer_auth(&session.access_token)
            .header("If-None-Match", etag)
            .query(&[("countryCode", session.country_code.as_str())])
            .form(&[
                ("onArtifactNotFound", "FAIL"),
                ("onDupes", "ADD"),
                ("trackIds", joined.as_str()),
            ])
            .send()
            .await
            .map_err(|e| format!("Error de red con TIDAL: {e}"))?;
        let status = res.status();
        if !status.is_success() {
            let body: Value = res.json().await.unwrap_or(Value::Null);
            return Err(extract_error(&body, status.as_u16()));
        }
        Ok(())
    }

    pub async fn liked_albums(&self, session: &mut TidalSession) -> Result<Vec<AlbumDto>, String> {
        self.ensure_fresh(session).await?;
        let uid = session.user_id.ok_or("No se conoce el userId de TIDAL.")?;
        let val = self
            .get_json(session, &format!("/users/{uid}/favorites/albums"), &[("limit", "50")])
            .await?;
        let mut list = Vec::new();
        if let Some(items) = val.get("items").and_then(Value::as_array) {
            for e in items {
                let obj = e.get("item").filter(|i| i.is_object()).unwrap_or(e);
                if let Some(dto) = parse_album(obj) {
                    list.push(dto);
                }
            }
        }
        Ok(list)
    }

    pub async fn liked_artists(&self, session: &mut TidalSession) -> Result<Vec<ArtistDto>, String> {
        self.ensure_fresh(session).await?;
        let uid = session.user_id.ok_or("No se conoce el userId de TIDAL.")?;
        let val = self
            .get_json(session, &format!("/users/{uid}/favorites/artists"), &[("limit", "50")])
            .await?;
        let mut list = Vec::new();
        if let Some(items) = val.get("items").and_then(Value::as_array) {
            for e in items {
                let obj = e.get("item").filter(|i| i.is_object()).unwrap_or(e);
                if let Some(dto) = parse_artist(obj) {
                    list.push(dto);
                }
            }
        }
        Ok(list)
    }

    pub async fn liked_tracks(&self, session: &mut TidalSession, offset: usize, limit: usize) -> Result<TrackPageDto, String> {
        self.ensure_fresh(session).await?;
        let uid = session.user_id.ok_or("No se conoce el userId de TIDAL.")?;
        let lim = limit.clamp(1, 50);
        let (lim_s, off_s) = (lim.to_string(), offset.to_string());
        let val = self
            .get_json(session, &format!("/users/{uid}/favorites/tracks"), &[("limit", &lim_s), ("offset", &off_s)])
            .await?;
        Ok(parse_track_page(&val, offset, lim))
    }

    pub async fn playlist_tracks(&self, session: &mut TidalSession, id: &str, offset: usize, limit: usize) -> Result<TrackPageDto, String> {
        if id == "liked" {
            return self.liked_tracks(session, offset, limit).await;
        }
        self.ensure_fresh(session).await?;
        let lim = limit.clamp(1, 50);
        let (lim_s, off_s) = (lim.to_string(), offset.to_string());
        let val = self
            .get_json(session, &format!("/playlists/{id}/items"), &[("limit", &lim_s), ("offset", &off_s)])
            .await?;
        Ok(parse_track_page(&val, offset, lim))
    }

    pub async fn album_tracks(&self, session: &mut TidalSession, id: &str, offset: usize, limit: usize) -> Result<TrackPageDto, String> {
        self.ensure_fresh(session).await?;
        let lim = limit.clamp(1, 50);
        let (lim_s, off_s) = (lim.to_string(), offset.to_string());
        let val = self
            .get_json(session, &format!("/albums/{id}/items"), &[("limit", &lim_s), ("offset", &off_s)])
            .await?;
        Ok(parse_track_page(&val, offset, lim))
    }

    pub async fn artist_tracks(&self, session: &mut TidalSession, id: &str) -> Result<Vec<TrackDto>, String> {
        self.ensure_fresh(session).await?;
        let val = self
            .get_json(session, &format!("/artists/{id}/toptracks"), &[("limit", "50")])
            .await?;
        Ok(parse_wrapped_tracks(&val))
    }

    pub async fn lyrics(&self, session: &mut TidalSession, track_id: &str) -> Result<Option<LyricsDto>, String> {
        self.ensure_fresh(session).await?;
        let res = self
            .http
            .get(format!("{API_BASE}/tracks/{track_id}/lyrics"))
            .bearer_auth(&session.access_token)
            .query(&[("countryCode", session.country_code.as_str())])
            .send()
            .await
            .map_err(|e| format!("Error al pedir letra a TIDAL: {e}"))?;
        if res.status().as_u16() == 404 {
            return Ok(None);
        }
        let status = res.status();
        let val: Value = res.json().await.map_err(|e| format!("Letra inválida de TIDAL: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&val, status.as_u16()));
        }
        let synced = str_field(&val, "subtitles").filter(|s| !s.trim().is_empty());
        let plain = str_field(&val, "lyrics").filter(|s| !s.trim().is_empty());
        if synced.is_none() && plain.is_none() {
            return Ok(None);
        }
        Ok(Some(LyricsDto {
            synced_lrc: synced,
            plain,
            source: "TIDAL".into(),
        }))
    }

    pub async fn resolve_playback(
        &self,
        session: &mut TidalSession,
        track_id: &str,
    ) -> Result<ResolvedAudio, String> {
        self.resolve_playback_qualities(session, track_id, &["HI_RES_LOSSLESS", "LOSSLESS", "HIGH"]).await
    }

    pub async fn resolve_playback_qualities(
        &self,
        session: &mut TidalSession,
        track_id: &str,
        qualities: &[&str],
    ) -> Result<ResolvedAudio, String> {
        self.ensure_fresh(session).await?;
        let mut last_err = String::from("TIDAL no devolvió stream reproducible.");
        for &quality in qualities {
            let res = self
                .http
                .get(format!("{API_BASE}/tracks/{track_id}/playbackinfopostpaywall"))
                .bearer_auth(&session.access_token)
                .query(&[
                    ("countryCode", session.country_code.as_str()),
                    ("audioquality", quality),
                    ("playbackmode", "STREAM"),
                    ("assetpresentation", "FULL"),
                ])
                .send()
                .await
                .map_err(|e| format!("Error de red con TIDAL: {e}"))?;
            let status = res.status();
            let val: Value = res.json().await.map_err(|e| format!("Manifiesto inválido de TIDAL: {e}"))?;
            if !status.is_success() {
                last_err = extract_error(&val, status.as_u16());
                continue;
            }
            match parse_playback_info(&val) {
                Ok(parsed) => {
                    if let Err(e) = self.probe_stream_ok(&parsed.source).await {
                        eprintln!("[pb-tidal] track={track_id} quality={quality} probe failed: {e}");
                        last_err = e;
                        continue;
                    }
                    return Ok(parsed);
                }
                Err(e) => {
                    last_err = e;
                }
            }
        }
        Err(last_err)
    }

    async fn probe_stream_ok(&self, source: &StreamSource) -> Result<(), String> {
        let first_url = match source {
            StreamSource::DirectUrl { url, .. } => url.as_str(),
            StreamSource::DashSegments { urls, .. } => urls.first().map(String::as_str).ok_or("MPD sin URL inicial")?,
        };
        let res = self
            .http
            .get(first_url)
            .header(reqwest::header::RANGE, "bytes=0-63")
            .send()
            .await
            .map_err(|e| format!("Error verificando CDN de TIDAL: {e}"))?;
        let st = res.status().as_u16();
        if st == 200 || st == 206 {
            Ok(())
        } else {
            Err(format!("TIDAL CDN devolvió HTTP {st} al verificar el stream"))
        }
    }

    pub async fn fetch_audio_bytes(&self, source: &StreamSource) -> Result<(Bytes, String), String> {
        match source {
            StreamSource::DirectUrl { url, content_type } => {
                let res = self
                    .http
                    .get(url)
                    .send()
                    .await
                    .map_err(|e| format!("No se pudo descargar stream de TIDAL: {e}"))?;
                if !res.status().is_success() {
                    return Err(format!("TIDAL CDN devolvió HTTP {}", res.status().as_u16()));
                }
                let ct = res
                    .headers()
                    .get(reqwest::header::CONTENT_TYPE)
                    .and_then(|v| v.to_str().ok())
                    .filter(|s| !s.is_empty())
                    .unwrap_or(content_type)
                    .to_string();
                let bytes = res.bytes().await.map_err(|e| format!("Error leyendo audio de TIDAL: {e}"))?;
                Ok((bytes, ct))
            }
            StreamSource::DashSegments { urls, content_type } => {
                let total = urls.len();
                let mut set = tokio::task::JoinSet::new();
                let sem = Arc::new(tokio::sync::Semaphore::new(8));
                for (idx, url) in urls.iter().cloned().enumerate() {
                    let http = self.http.clone();
                    let perm = sem.clone();
                    set.spawn(async move {
                        let _p = perm.acquire().await.map_err(|_| "Semáforo cerrado".to_string())?;
                        let res = http
                            .get(&url)
                            .send()
                            .await
                            .map_err(|e| format!("Error descargando segmento DASH #{idx}: {e}"))?;
                        if !res.status().is_success() {
                            return Err(format!("Segmento DASH #{idx} devolvió HTTP {}", res.status().as_u16()));
                        }
                        let chunk = res.bytes().await.map_err(|e| format!("Error leyendo segmento DASH #{idx}: {e}"))?;
                        Ok::<(usize, Bytes), String>((idx, chunk))
                    });
                }
                let mut parts: Vec<Option<Bytes>> = vec![None; total];
                while let Some(joined) = set.join_next().await {
                    let (idx, chunk) = joined
                        .map_err(|e| format!("Fallo interno en descarga DASH: {e}"))??;
                    parts[idx] = Some(chunk);
                }
                let mut buf = BytesMut::new();
                for part in parts.into_iter().flatten() {
                    buf.extend_from_slice(&part);
                }
                Ok((buf.freeze(), content_type.clone()))
            }
        }
    }
}

pub fn cover_url(uuid: &str, size: u32) -> Option<String> {
    let trimmed = uuid.trim();
    if trimmed.is_empty() {
        return None;
    }
    if trimmed.starts_with("http") {
        return Some(trimmed.to_string());
    }
    Some(format!(
        "https://resources.tidal.com/images/{}/{}x{}.jpg",
        trimmed.replace('-', "/"),
        size,
        size
    ))
}

pub fn parse_playback_info(val: &Value) -> Result<ResolvedAudio, String> {
    let mime = str_field(val, "manifestMimeType").ok_or("Falta manifestMimeType")?;
    let manifest_b64 = str_field(val, "manifest").ok_or("Falta manifest")?;
    let raw = B64
        .decode(manifest_b64.trim())
        .map_err(|e| format!("Base64 de manifiesto inválido: {e}"))?;
    let text = String::from_utf8(raw).map_err(|e| format!("UTF-8 de manifiesto inválido: {e}"))?;

    let sample_rate = val.get("sampleRate").and_then(Value::as_u64).map(|v| v as u32);
    let bit_depth = val.get("bitDepth").and_then(Value::as_u64).map(|v| v as u32);
    let audio_quality = val.get("audioQuality").and_then(Value::as_str).unwrap_or("");
    let duration_ms = val
        .get("duration")
        .and_then(Value::as_u64)
        .map(|s| s * 1000)
        .unwrap_or(0);

    if mime.eq_ignore_ascii_case("application/vnd.tidal.bts") {
        let bts: Value = serde_json::from_str(&text).map_err(|e| format!("Manifiesto BTS inválido: {e}"))?;
        if let Some(enc) = bts.get("encryptionType").and_then(Value::as_str) {
            if !enc.is_empty() && !enc.eq_ignore_ascii_case("NONE") {
                return Err(format!("Stream cifrado ({enc}) no soportado directamente."));
            }
        }
        let url = bts
            .get("urls")
            .and_then(Value::as_array)
            .and_then(|a| a.first())
            .and_then(Value::as_str)
            .ok_or("BTS sin URLs")?
            .to_string();
        let content_type = str_field(&bts, "mimeType").unwrap_or_else(|| "audio/flac".into());
        let codecs = str_field(&bts, "codecs").unwrap_or_default().to_lowercase();
        let codec = if codecs.contains("flac") || content_type.contains("flac") {
            "flac"
        } else if codecs.contains("mp4a") || content_type.contains("mp4") {
            "aac"
        } else {
            "stream"
        }
        .to_string();
        let sr = sample_rate.or(if codec == "flac" { Some(44100) } else { Some(44100) });
        let bd = bit_depth.or(if codec == "flac" { Some(16) } else { None });
        let kbps = match (codec.as_str(), audio_quality) {
            ("aac", "HIGH") => Some(320.0),
            ("aac", "LOW") => Some(96.0),
            ("flac", _) => Some(sr.unwrap_or(44100) as f64 * bd.unwrap_or(16) as f64 * 2.0 / 1000.0 * 0.65),
            _ => None,
        };
        return Ok(ResolvedAudio {
            codec,
            sample_rate: sr,
            bit_depth: bd,
            bitrate_kbps: kbps,
            duration_ms,
            source: StreamSource::DirectUrl { url, content_type },
        });
    }

    if mime.eq_ignore_ascii_case("application/dash+xml") {
        let (urls, codecs) = parse_dash_mpd(&text)?;
        let low_codecs = codecs.to_lowercase();
        const SPATIAL: &[&str] = &["ec-3", "eac3", "ac-3", "ac3", "ac-4", "ac4", "mha1", "mhm1"];
        if SPATIAL.iter().any(|sp| low_codecs.starts_with(sp)) {
            return Err(format!("Codec espacial ({codecs}) no soportado directamente."));
        }
        let codec = if low_codecs.contains("flac") || audio_quality.contains("LOSSLESS") {
            "flac"
        } else {
            "aac"
        }
        .to_string();
        let sr = sample_rate.or(Some(48000));
        let bd = bit_depth.or(if codec == "flac" { Some(24) } else { None });
        let kbps = match (codec.as_str(), sr, bd) {
            ("flac", Some(r), Some(b)) => Some(r as f64 * b as f64 * 2.0 / 1000.0 * 0.65),
            _ => Some(320.0),
        };
        return Ok(ResolvedAudio {
            codec,
            sample_rate: sr,
            bit_depth: bd,
            bitrate_kbps: kbps,
            duration_ms,
            source: StreamSource::DashSegments {
                urls,
                content_type: "audio/mp4".into(),
            },
        });
    }

    Err(format!("Tipo de manifiesto no soportado: {mime}"))
}

pub fn parse_dash_mpd(xml: &str) -> Result<(Vec<String>, String), String> {
    let mut reader = Reader::from_str(xml);
    reader.config_mut().trim_text(true);

    let mut codecs = String::new();
    let mut init_tpl = String::new();
    let mut media_tpl = String::new();
    let mut start_number: u64 = 1;
    let mut timescale: u64 = 1;
    let mut offset_ticks: u64 = 0;
    let mut seg_duration: Option<u64> = None;
    let mut rep_id = String::new();
    let mut bandwidth: Option<u64> = None;
    let mut duration_secs: Option<f64> = None;
    let mut base_url: Option<Url> = None;
    let mut in_base_url = false;
    let mut has_timeline = false;
    let mut seg_ticks: Vec<(u64, u64)> = Vec::new();
    let mut cur_tick: u64 = 0;
    let mut seg_idx: u64 = 0;
    let mut buf = Vec::new();

    loop {
        match reader.read_event_into(&mut buf) {
            Ok(Event::Start(ref e)) => {
                let name = e.name();
                if name.as_ref() == b"BaseURL" {
                    in_base_url = true;
                }
                parse_dash_element(
                    e,
                    &mut codecs,
                    &mut init_tpl,
                    &mut media_tpl,
                    &mut start_number,
                    &mut timescale,
                    &mut offset_ticks,
                    &mut seg_duration,
                    &mut rep_id,
                    &mut bandwidth,
                    &mut duration_secs,
                    &mut has_timeline,
                    &mut seg_ticks,
                    &mut cur_tick,
                    &mut seg_idx,
                )?;
            }
            Ok(Event::Empty(ref e)) => {
                parse_dash_element(
                    e,
                    &mut codecs,
                    &mut init_tpl,
                    &mut media_tpl,
                    &mut start_number,
                    &mut timescale,
                    &mut offset_ticks,
                    &mut seg_duration,
                    &mut rep_id,
                    &mut bandwidth,
                    &mut duration_secs,
                    &mut has_timeline,
                    &mut seg_ticks,
                    &mut cur_tick,
                    &mut seg_idx,
                )?;
            }
            Ok(Event::Text(ref t)) if in_base_url => {
                if let Ok(raw) = t.decode() {
                    let s = raw.trim();
                    if !s.is_empty() {
                        base_url = match &base_url {
                            Some(b) => b.join(s).ok().or(Some(b.clone())),
                            None => Url::parse(s).ok(),
                        };
                    }
                }
            }
            Ok(Event::End(ref e)) if e.name().as_ref() == b"BaseURL" => {
                in_base_url = false;
            }
            Ok(Event::Eof) => break,
            Err(e) => return Err(format!("XML DASH inválido: {e}")),
            _ => {}
        }
        buf.clear();
    }

    if !has_timeline {
        if let (Some(d), Some(dur_s)) = (seg_duration.filter(|x| *x > 0), duration_secs) {
            let end_ticks = offset_ticks.saturating_add((dur_s * timescale as f64).round() as u64);
            let count = end_ticks.saturating_sub(offset_ticks).div_ceil(d).min(20_000);
            for i in 0..count {
                seg_ticks.push((start_number + i, offset_ticks + i * d));
            }
        }
    }

    if init_tpl.is_empty() || media_tpl.is_empty() || seg_ticks.is_empty() {
        return Err("MPD sin segmentos válidos".into());
    }

    let mut urls = Vec::with_capacity(seg_ticks.len() + 1);
    let init_expanded = expand_dash_template(&init_tpl, &rep_id, bandwidth, None, None)?;
    urls.push(resolve_dash_url(base_url.as_ref(), &init_expanded)?);
    for (num, time) in seg_ticks {
        let media_expanded = expand_dash_template(&media_tpl, &rep_id, bandwidth, Some(num), Some(time))?;
        urls.push(resolve_dash_url(base_url.as_ref(), &media_expanded)?);
    }
    Ok((urls, codecs))
}

#[allow(clippy::too_many_arguments)]
fn parse_dash_element(
    e: &quick_xml::events::BytesStart<'_>,
    codecs: &mut String,
    init_tpl: &mut String,
    media_tpl: &mut String,
    start_number: &mut u64,
    timescale: &mut u64,
    offset_ticks: &mut u64,
    seg_duration: &mut Option<u64>,
    rep_id: &mut String,
    bandwidth: &mut Option<u64>,
    duration_secs: &mut Option<f64>,
    has_timeline: &mut bool,
    seg_ticks: &mut Vec<(u64, u64)>,
    cur_tick: &mut u64,
    seg_idx: &mut u64,
) -> Result<(), String> {
    match e.name().as_ref() {
        b"ContentProtection" => return Err("Stream DASH protegido (DRM)".into()),
        b"MPD" | b"Period" => {
            for attr in e.attributes().flatten() {
                if matches!(attr.key.as_ref(), b"mediaPresentationDuration" | b"duration") {
                    if let Ok(v) = attr.unescape_value() {
                        if let Some(s) = parse_iso_duration(&v) {
                            *duration_secs = Some(s);
                        }
                    }
                }
            }
        }
        b"AdaptationSet" => {
            for attr in e.attributes().flatten() {
                if attr.key.as_ref() == b"codecs" && codecs.is_empty() {
                    if let Ok(v) = attr.unescape_value() {
                        *codecs = v.into_owned();
                    }
                }
            }
        }
        b"Representation" => {
            for attr in e.attributes().flatten() {
                let Ok(v) = attr.unescape_value() else { continue };
                match attr.key.as_ref() {
                    b"codecs" if codecs.is_empty() => *codecs = v.into_owned(),
                    b"id" if rep_id.is_empty() => *rep_id = v.into_owned(),
                    b"bandwidth" if bandwidth.is_none() => *bandwidth = v.trim().parse().ok(),
                    _ => {}
                }
            }
        }
        b"SegmentTemplate" => {
            for attr in e.attributes().flatten() {
                let Ok(v) = attr.unescape_value() else { continue };
                match attr.key.as_ref() {
                    b"initialization" => *init_tpl = v.into_owned(),
                    b"media" => *media_tpl = v.into_owned(),
                    b"startNumber" => {
                        if let Ok(n) = v.trim().parse::<u64>() {
                            *start_number = n;
                        }
                    }
                    b"timescale" => {
                        if let Ok(n) = v.trim().parse::<u64>() {
                            if n > 0 {
                                *timescale = n;
                            }
                        }
                    }
                    b"presentationTimeOffset" => {
                        if let Ok(n) = v.trim().parse::<u64>() {
                            *offset_ticks = n;
                        }
                    }
                    b"duration" => *seg_duration = v.trim().parse().ok(),
                    _ => {}
                }
            }
        }
        b"SegmentTimeline" => *has_timeline = true,
        b"S" => {
            let mut t_attr: Option<u64> = None;
            let mut d_attr: Option<u64> = None;
            let mut r_attr: i64 = 0;
            for attr in e.attributes().flatten() {
                let Ok(v) = attr.unescape_value() else { continue };
                match attr.key.as_ref() {
                    b"t" => t_attr = v.trim().parse().ok(),
                    b"d" => d_attr = v.trim().parse().ok(),
                    b"r" => r_attr = v.trim().parse().unwrap_or(0),
                    _ => {}
                }
            }
            if let Some(t) = t_attr {
                *cur_tick = t;
            }
            let d = d_attr.unwrap_or(0);
            let count: u64 = if r_attr >= 0 {
                (r_attr as u64).saturating_add(1)
            } else if let (Some(dur_s), true) = (*duration_secs, d > 0) {
                let end_ticks = offset_ticks.saturating_add((dur_s * *timescale as f64).round() as u64);
                end_ticks.saturating_sub(*cur_tick).div_ceil(d).max(1)
            } else {
                1
            };
            for _ in 0..count.min(20_000) {
                seg_ticks.push((*start_number + *seg_idx, *cur_tick));
                *seg_idx += 1;
                *cur_tick = cur_tick.saturating_add(d);
            }
        }
        _ => {}
    }
    Ok(())
}

fn expand_dash_template(
    tpl: &str,
    rep_id: &str,
    bandwidth: Option<u64>,
    number: Option<u64>,
    time: Option<u64>,
) -> Result<String, String> {
    let mut out = String::with_capacity(tpl.len());
    let mut rest = tpl;
    while let Some(open) = rest.find('$') {
        out.push_str(&rest[..open]);
        let after = &rest[open + 1..];
        let Some(close) = after.find('$') else {
            return Err("Plantilla DASH con '$' sin cerrar".into());
        };
        let tag = &after[..close];
        rest = &after[close + 1..];
        if tag.is_empty() {
            out.push('$');
            continue;
        }
        let (name, fmt) = match tag.split_once('%') {
            Some((n, f)) => (n, Some(f)),
            None => (tag, None),
        };
        if name == "RepresentationID" {
            out.push_str(rep_id);
            continue;
        }
        let val = match name {
            "Number" => number,
            "Time" => time,
            "Bandwidth" => bandwidth,
            _ => None,
        }
        .ok_or_else(|| format!("Plantilla DASH pidió ${name}$ sin valor"))?;
        let width: usize = match fmt {
            None => 0,
            Some(f) => f
                .strip_suffix('d')
                .and_then(|w| w.parse::<usize>().ok())
                .filter(|w| *w <= 20)
                .unwrap_or(0),
        };
        let _ = write!(out, "{val:0width$}");
    }
    out.push_str(rest);
    Ok(out)
}

fn resolve_dash_url(base: Option<&Url>, raw: &str) -> Result<String, String> {
    if Url::parse(raw).is_ok() {
        return Ok(raw.to_string());
    }
    let Some(b) = base else {
        return Err(format!("URL DASH relativa sin <BaseURL>: {raw}"));
    };
    b.join(raw)
        .map(Into::into)
        .map_err(|e| format!("URL DASH inválida ({raw}): {e}"))
}

fn parse_iso_duration(text: &str) -> Option<f64> {
    let text = text.trim().strip_prefix('P')?;
    let (date, time) = text.split_once('T').unwrap_or((text, ""));
    let parse_part = |s: &str, units: &[(char, f64)]| -> Option<f64> {
        let mut total = 0.0;
        let mut rest = s;
        while !rest.is_empty() {
            let end = rest.find(|c: char| c.is_ascii_alphabetic())?;
            let val: f64 = rest[..end].parse().ok()?;
            let ch = rest[end..].chars().next()?;
            let scale = units.iter().find(|(u, _)| *u == ch).map(|(_, sc)| *sc)?;
            total += val * scale;
            rest = &rest[end + ch.len_utf8()..];
        }
        Some(total)
    };
    Some(
        parse_part(date, &[('Y', 0.0), ('M', 0.0), ('W', 604_800.0), ('D', 86_400.0)])?
            + parse_part(time, &[('H', 3_600.0), ('M', 60.0), ('S', 1.0)])?,
    )
}

pub fn parse_search_response(val: &Value) -> SearchDto {
    let tracks = val
        .get("tracks")
        .and_then(|t| t.get("items"))
        .and_then(Value::as_array)
        .map(|arr| arr.iter().filter_map(parse_track).collect())
        .unwrap_or_default();
    let albums = val
        .get("albums")
        .and_then(|t| t.get("items"))
        .and_then(Value::as_array)
        .map(|arr| arr.iter().filter_map(parse_album).collect())
        .unwrap_or_default();
    let artists = val
        .get("artists")
        .and_then(|t| t.get("items"))
        .and_then(Value::as_array)
        .map(|arr| arr.iter().filter_map(parse_artist).collect())
        .unwrap_or_default();
    let playlists = val
        .get("playlists")
        .and_then(|t| t.get("items"))
        .and_then(Value::as_array)
        .map(|arr| arr.iter().filter_map(parse_playlist).collect())
        .unwrap_or_default();
    SearchDto {
        tracks,
        albums,
        artists,
        playlists,
    }
}

pub fn parse_track_page(val: &Value, offset: usize, limit: usize) -> TrackPageDto {
    let tracks = parse_wrapped_tracks(val);
    let total = val
        .get("totalNumberOfItems")
        .and_then(Value::as_u64)
        .map(|n| n as usize)
        .unwrap_or_else(|| offset + tracks.len());
    let has_more = (offset + tracks.len()) < total && !tracks.is_empty();
    TrackPageDto { tracks, total, offset, limit, has_more }
}

fn parse_wrapped_tracks(val: &Value) -> Vec<TrackDto> {
    val.get("items")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .filter_map(|e| e.get("item").filter(|i| i.is_object()).or(Some(e)).and_then(parse_track))
                .collect()
        })
        .unwrap_or_default()
}

pub fn parse_track(val: &Value) -> Option<TrackDto> {
    let id = id_str(val.get("id")?)?;
    let mut title = str_field(val, "title")?;
    if let Some(ver) = str_field(val, "version") {
        if !ver.is_empty() {
            title.push_str(&format!(" ({ver})"));
        }
    }
    let artist = val
        .get("artists")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|x| str_field(x, "name"))
                .collect::<Vec<_>>()
                .join(", ")
        })
        .filter(|s| !s.is_empty())
        .or_else(|| val.get("artist").and_then(|a| str_field(a, "name")))
        .unwrap_or_default();
    let album_obj = val.get("album");
    let album = album_obj.and_then(|a| str_field(a, "title"));
    let cover_url = album_obj
        .and_then(|a| str_field(a, "cover"))
        .and_then(|u| cover_url(&u, 640));
    let duration_ms = val.get("duration").and_then(Value::as_u64).unwrap_or(0) * 1000;
    let isrc = str_field(val, "isrc");
    Some(TrackDto {
        id,
        title,
        artist,
        album,
        duration_ms,
        isrc,
        cover_url,
    })
}

pub fn parse_album(val: &Value) -> Option<AlbumDto> {
    let id = id_str(val.get("id")?)?;
    let title = str_field(val, "title")?;
    let artist = val
        .get("artists")
        .and_then(Value::as_array)
        .map(|a| a.iter().filter_map(|x| str_field(x, "name")).collect::<Vec<_>>().join(", "))
        .filter(|s| !s.is_empty())
        .or_else(|| val.get("artist").and_then(|a| str_field(a, "name")))
        .unwrap_or_default();
    let year = str_field(val, "releaseDate")
        .and_then(|d| d.get(0..4).and_then(|y| y.parse::<i32>().ok()));
    let track_count = val.get("numberOfTracks").and_then(Value::as_u64).unwrap_or(0) as u32;
    let cover_url = str_field(val, "cover").and_then(|c| cover_url(&c, 640));
    Some(AlbumDto {
        id,
        title,
        artist,
        year,
        track_count,
        cover_url,
    })
}

pub fn parse_artist(val: &Value) -> Option<ArtistDto> {
    let id = id_str(val.get("id")?)?;
    let name = str_field(val, "name")?;
    let cover_url = str_field(val, "picture").and_then(|c| cover_url(&c, 320));
    Some(ArtistDto {
        id,
        name,
        cover_url,
    })
}

pub fn parse_playlist(val: &Value) -> Option<PlaylistDto> {
    let id = val
        .get("uuid")
        .or_else(|| val.get("id"))
        .and_then(id_str)?;
    let name = str_field(val, "title").or_else(|| str_field(val, "name"))?;
    let track_count = val.get("numberOfTracks").and_then(Value::as_u64).unwrap_or(0) as u32;
    let cover_url = str_field(val, "squareImage")
        .or_else(|| str_field(val, "image"))
        .and_then(|c| cover_url(&c, 640));
    let owner = val
        .get("creator")
        .and_then(|c| str_field(c, "name"));
    Some(PlaylistDto {
        id,
        name,
        owner,
        track_count,
        cover_url,
    })
}

fn jwt_user_id(token: &str) -> Option<u64> {
    let payload = token.split('.').nth(1)?;
    let decoded = URL_SAFE_NO_PAD.decode(payload).ok()?;
    let val: Value = serde_json::from_slice(&decoded).ok()?;
    val.get("uid")
        .or_else(|| val.get("userId"))
        .or_else(|| val.get("sub"))
        .and_then(|v| v.as_u64().or_else(|| v.as_str().and_then(|s| s.parse().ok())))
}

async fn finish_pkce_auth(
    http: &Client,
    listener: TcpListener,
    expected_path: &str,
    expected_state: &str,
    client_id: &str,
    client_secret: &str,
    redirect_uri: &str,
    verifier: &str,
) -> Result<TidalSession, String> {
    let code = wait_pkce_callback(listener, expected_path, expected_state).await?;
    let mut form = vec![
        ("grant_type", "authorization_code"),
        ("client_id", client_id),
        ("code", code.as_str()),
        ("redirect_uri", redirect_uri),
        ("code_verifier", verifier),
    ];
    if !client_secret.is_empty() {
        form.push(("client_secret", client_secret));
    }

    let res = http
        .post(format!("{AUTH_BASE}/token"))
        .form(&form)
        .send()
        .await
        .map_err(|e| format!("Error al intercambiar código PKCE con TIDAL: {e}"))?;
    let status = res.status();
    let body: Value = res.json().await.map_err(|e| format!("Respuesta inválida de TIDAL: {e}"))?;
    if !status.is_success() {
        return Err(extract_error(&body, status.as_u16()));
    }

    let access = str_field(&body, "access_token").ok_or("TIDAL no devolvió access_token.")?;
    let refresh = str_field(&body, "refresh_token");
    let expires_in = body.get("expires_in").and_then(Value::as_u64).unwrap_or(86400);
    let user_val = body.get("user");
    let user_id = user_val
        .and_then(|u| u.get("userId"))
        .and_then(Value::as_u64)
        .or_else(|| jwt_user_id(&access));
    let country_code = user_val
        .and_then(|u| u.get("countryCode"))
        .and_then(Value::as_str)
        .unwrap_or("US")
        .to_string();
    let username = user_val
        .and_then(|u| u.get("username").or_else(|| u.get("fullName")).or_else(|| u.get("email")))
        .and_then(Value::as_str)
        .unwrap_or("usuario de TIDAL")
        .to_string();

    let mut session = TidalSession {
        access_token: access,
        refresh_token: refresh,
        expires_at: TidalClient::now_unix() + expires_in,
        user_id,
        username,
        country_code,
        client_id: client_id.to_string(),
        client_secret: client_secret.to_string(),
    };
    let tmp_client = TidalClient { http: http.clone() };
    let _ = tmp_client.populate_user(&mut session).await;
    Ok(session)
}

async fn wait_pkce_callback(listener: TcpListener, expected_path: &str, expected_state: &str) -> Result<String, String> {
    loop {
        let (mut stream, _) = tokio::time::timeout(std::time::Duration::from_secs(240), listener.accept())
            .await
            .map_err(|_| "Se venció el tiempo esperando la autorización de TIDAL en el navegador.".to_string())?
            .map_err(|e| format!("Error aceptando callback de TIDAL: {e}"))?;

        let mut buf = [0u8; 4096];
        let n = stream.read(&mut buf).await.unwrap_or(0);
        if n == 0 {
            continue;
        }
        let req_text = String::from_utf8_lossy(&buf[..n]);
        let target = req_text.lines().next().and_then(|l| l.split_whitespace().nth(1)).unwrap_or("/");
        if expected_path != "/" && !target.starts_with(expected_path) {
            let _ = stream
                .write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                .await;
            continue;
        }
        let url = Url::parse(&format!("http://127.0.0.1{target}")).map_err(|_| "URL de callback inválida".to_string())?;
        let mut code = None;
        let mut state = None;
        let mut err = None;
        let mut err_desc = None;
        for (k, v) in url.query_pairs() {
            match k.as_ref() {
                "code" => code = Some(v.into_owned()),
                "state" => state = Some(v.into_owned()),
                "error" => err = Some(v.into_owned()),
                "error_description" => err_desc = Some(v.into_owned()),
                _ => {}
            }
        }
        let ok = err.is_none() && state.as_deref() == Some(expected_state) && code.is_some();
        let msg = if ok {
            "Listo. Ya podés volver a PowerBay y cerrar esta pestaña."
        } else {
            "No se pudo completar el inicio de sesión en TIDAL."
        };
        let html = format!("<!doctype html><meta charset=utf-8><title>PowerBay</title><body style=\"font:18px system-ui;background:#141414;color:#eee;display:grid;place-items:center;height:100vh;margin:0\"><p>{msg}</p>");
        let resp = format!(
            "HTTP/1.1 {} {}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
            if ok { 200 } else { 400 },
            if ok { "OK" } else { "Bad Request" },
            html.len(),
            html
        );
        let _ = stream.write_all(resp.as_bytes()).await;
        let _ = stream.flush().await;

        if let Some(e) = err {
            let detail = err_desc.map(|d| format!("{e}: {d}")).unwrap_or(e);
            return Err(format!("TIDAL rechazó el login: {detail}"));
        }
        if state.as_deref() != Some(expected_state) {
            return Err("Respuesta OAuth de TIDAL con state inválido.".into());
        }
        return code.ok_or_else(|| "TIDAL no devolvió código de autorización.".into());
    }
}

fn id_str(v: &Value) -> Option<String> {
    match v {
        Value::String(s) => Some(s.clone()),
        Value::Number(n) => Some(n.to_string()),
        _ => None,
    }
}

fn str_field(v: &Value, key: &str) -> Option<String> {
    v.get(key).and_then(Value::as_str).map(str::to_string)
}

fn extract_error(v: &Value, status: u16) -> String {
    v.get("userMessage")
        .or_else(|| v.get("error_description"))
        .or_else(|| v.get("error"))
        .and_then(Value::as_str)
        .map(str::to_string)
        .unwrap_or_else(|| format!("TIDAL HTTP {status}"))
}

fn read_cliamp_tidal_creds() -> Option<(String, String)> {
    let mut dirs = Vec::<PathBuf>::new();
    if let Ok(appdata) = std::env::var("APPDATA") {
        dirs.push(PathBuf::from(appdata).join("cliamp"));
    }
    if let Ok(home) = std::env::var("USERPROFILE").or_else(|_| std::env::var("HOME")) {
        dirs.push(PathBuf::from(home).join(".config").join("cliamp"));
    }
    for dir in dirs {
        let cred = dir.join("tidal_credentials.json");
        if let Ok(txt) = std::fs::read_to_string(&cred) {
            if let Ok(v) = serde_json::from_str::<Value>(&txt) {
                if let Some(cid) = str_field(&v, "client_id").or_else(|| str_field(&v, "clientId")) {
                    if !cid.trim().is_empty() {
                        let sec = str_field(&v, "client_secret")
                            .or_else(|| str_field(&v, "clientSecret"))
                            .unwrap_or_default();
                        return Some((cid.trim().to_string(), sec.trim().to_string()));
                    }
                }
            }
        }
        let cfg = dir.join("config.toml");
        if let Ok(txt) = std::fs::read_to_string(&cfg) {
            if let Some(parsed) = parse_cliamp_toml_tidal(&txt) {
                return Some(parsed);
            }
        }
    }
    None
}

fn parse_cliamp_toml_tidal(toml: &str) -> Option<(String, String)> {
    let mut in_tidal = false;
    let mut cid = None;
    let mut sec = String::new();
    for raw in toml.lines() {
        let line = raw.trim();
        if line.starts_with('[') {
            in_tidal = line.eq_ignore_ascii_case("[tidal]");
            continue;
        }
        if !in_tidal || line.starts_with('#') {
            continue;
        }
        if let Some((k, v)) = line.split_once('=') {
            let key = k.trim();
            let val = v.trim().trim_matches('"').trim_matches('\'').to_string();
            if key == "client_id" && !val.is_empty() {
                cid = Some(val);
            } else if key == "client_secret" {
                sec = val;
            }
        }
    }
    cid.map(|id| (id, sec))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_bts_flac_manifest() {
        let bts = r#"{"mimeType":"audio/flac","codecs":"flac","encryptionType":"NONE","urls":["https://cdn.tidal.com/a.flac"]}"#;
        let val = serde_json::json!({
            "manifestMimeType": "application/vnd.tidal.bts",
            "manifest": B64.encode(bts),
            "sampleRate": 44100,
            "bitDepth": 16,
            "audioQuality": "LOSSLESS",
            "duration": 210
        });
        let r = parse_playback_info(&val).unwrap();
        assert_eq!(r.codec, "flac");
        assert_eq!(r.sample_rate, Some(44100));
        assert_eq!(r.bit_depth, Some(16));
        assert_eq!(r.duration_ms, 210_000);
        match r.source {
            StreamSource::DirectUrl { url, content_type } => {
                assert_eq!(url, "https://cdn.tidal.com/a.flac");
                assert_eq!(content_type, "audio/flac");
            }
            _ => panic!("expected DirectUrl"),
        }
    }

    #[test]
    fn parses_dash_mpd_manifest_with_repeat() {
        let mpd = r#"<?xml version="1.0" encoding="UTF-8"?>
<MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
  <Period>
    <AdaptationSet mimeType="audio/mp4">
      <Representation id="0" codecs="flac">
        <SegmentTemplate initialization="https://cdn/init.mp4" media="https://cdn/seg-$Number$.mp4" startNumber="1">
          <SegmentTimeline>
            <S t="0" d="1000" r="2"/>
            <S d="500"/>
          </SegmentTimeline>
        </SegmentTemplate>
      </Representation>
    </AdaptationSet>
  </Period>
</MPD>"#;
        let (urls, codecs) = parse_dash_mpd(mpd).unwrap();
        assert_eq!(codecs, "flac");
        assert_eq!(urls.len(), 5);
        assert_eq!(urls[0], "https://cdn/init.mp4");
        assert_eq!(urls[1], "https://cdn/seg-1.mp4");
        assert_eq!(urls[4], "https://cdn/seg-4.mp4");
    }

    #[test]
    fn parses_search_and_cover_uuid() {
        let json = serde_json::json!({
            "tracks": { "items": [{
                "id": 123,
                "title": "Track",
                "version": "Live",
                "duration": 180,
                "isrc": "US123",
                "artists": [{"name": "A"}, {"name": "B"}],
                "album": {"title": "Alb", "cover": "aa-bb-cc"}
            }] },
            "albums": { "items": [{"id": 9, "title": "Alb", "releaseDate": "2020-05-01", "numberOfTracks": 10, "cover": "11-22"}] }
        });
        let dto = parse_search_response(&json);
        assert_eq!(dto.tracks[0].title, "Track (Live)");
        assert_eq!(dto.tracks[0].artist, "A, B");
        assert_eq!(dto.tracks[0].cover_url.as_deref(), Some("https://resources.tidal.com/images/aa/bb/cc/640x640.jpg"));
        assert_eq!(dto.albums[0].year, Some(2020));
        assert_eq!(dto.albums[0].track_count, 10);
    }

    #[test]
    fn extracts_jwt_user_id_and_redirect_uri() {
        let payload = URL_SAFE_NO_PAD.encode(r#"{"uid":9876543,"sub":"abc"}"#);
        let jwt = format!("header.{payload}.sig");
        assert_eq!(jwt_user_id(&jwt), Some(9876543));
        assert_eq!(TidalClient::resolve_redirect_uri(None), "http://localhost:8899/callback");
        assert_eq!(TidalClient::resolve_redirect_uri(Some("  http://127.0.0.1:9000/cb  ")), "http://127.0.0.1:9000/cb");
        let (cid, sec) = TidalClient::resolve_client_creds(Some("custom_id"), None).unwrap();
        assert_eq!(cid, "custom_id");
        assert!(sec.is_empty());
        let (def_cid, def_sec) = TidalClient::resolve_client_creds(None, None).unwrap();
        assert!(!def_cid.is_empty());
        assert!(!def_sec.is_empty());
    }

    #[test]
    fn parses_dash_mpd_unescapes_entities_baseurl_and_time() {
        let mpd = r#"<?xml version="1.0" encoding="UTF-8"?>
<MPD mediaPresentationDuration="PT6S">
  <Period>
    <AdaptationSet>
      <Representation id="1" codecs="flac" bandwidth="1500000">
        <BaseURL>https://sp-fa.audio.tidal.com/tracks/42/</BaseURL>
        <SegmentTemplate initialization="init.mp4?token=a&amp;sig=b" media="$Time$.mp4?token=a&amp;sig=b" timescale="1000">
          <SegmentTimeline>
            <S t="0" d="2000" r="1"/>
            <S d="2000"/>
          </SegmentTimeline>
        </SegmentTemplate>
      </Representation>
    </AdaptationSet>
  </Period>
</MPD>"#;
        let (urls, codecs) = parse_dash_mpd(mpd).unwrap();
        assert_eq!(codecs, "flac");
        assert_eq!(urls.len(), 4);
        assert_eq!(urls[0], "https://sp-fa.audio.tidal.com/tracks/42/init.mp4?token=a&sig=b");
        assert_eq!(urls[1], "https://sp-fa.audio.tidal.com/tracks/42/0.mp4?token=a&sig=b");
        assert_eq!(urls[2], "https://sp-fa.audio.tidal.com/tracks/42/2000.mp4?token=a&sig=b");
        assert_eq!(urls[3], "https://sp-fa.audio.tidal.com/tracks/42/4000.mp4?token=a&sig=b");
    }

    #[test]
    fn parses_track_page_with_total_and_has_more() {
        let json = serde_json::json!({
            "totalNumberOfItems": 88,
            "items": [
                { "item": { "id": 1, "title": "A", "duration": 100, "artist": { "name": "Art" } } },
                { "item": { "id": 2, "title": "B", "duration": 120, "artist": { "name": "Art" } } }
            ]
        });
        let p1 = parse_track_page(&json, 50, 50);
        assert_eq!(p1.tracks.len(), 2);
        assert_eq!(p1.total, 88);
        assert_eq!(p1.offset, 50);
        assert_eq!(p1.limit, 50);
        assert!(p1.has_more);

        let p2 = parse_track_page(&serde_json::json!({ "totalNumberOfItems": 52, "items": [
            { "item": { "id": 1, "title": "A", "duration": 100, "artist": { "name": "Art" } } },
            { "item": { "id": 2, "title": "B", "duration": 120, "artist": { "name": "Art" } } }
        ] }), 50, 50);
        assert!(!p2.has_more);
    }
}
