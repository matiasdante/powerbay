use base64::{engine::general_purpose::URL_SAFE_NO_PAD, Engine as _};
use bytes::Bytes;
use crate::connect::ConnectBridge;
use librespot_audio::{AudioDecrypt, AudioFile};
use librespot_core::{
    authentication::Credentials, FileId, Session, SessionConfig, SpotifyId, SpotifyUri,
};
use librespot_metadata::{
    audio::AudioFileFormat,
    lyrics::{Lyrics, SyncType},
    Metadata, Track,
};
use rand::RngCore;
use reqwest::Client;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::io::Read;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;
use tokio::sync::Mutex;
use url::Url;

const ACCOUNTS_AUTH: &str = "https://accounts.spotify.com/authorize";
const ACCOUNTS_TOKEN: &str = "https://accounts.spotify.com/api/token";
const WEB_API: &str = "https://api.spotify.com/v1";
const PATHFINDER_V2: &str = "https://api-partner.spotify.com/pathfinder/v2/query";
const SEARCH_DESKTOP_HASH: &str = "75bbf6bfcfdf85b8fc828417bfad92b7cd66bf7f556d85670f4da8292373ebec";
const SCOPES: &str = "streaming user-read-private playlist-read-private playlist-read-collaborative playlist-modify-private playlist-modify-public user-library-read";
const WEB_SCOPES: &str = "user-read-private playlist-read-private playlist-read-collaborative playlist-modify-private playlist-modify-public user-library-read";
const WEB_REDIRECT_PORT: u16 = 8989;
const OGG_SPOTIFY_HEADER_LEN: usize = 0xa7;

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SpotifySession {
    pub access_token: String,
    pub refresh_token: String,
    pub expires_at: u64,
    #[serde(default)]
    pub user: String,
    #[serde(default = "default_tier")]
    pub tier: String,
    #[serde(default)]
    pub web_access_token: Option<String>,
    #[serde(default)]
    pub web_refresh_token: Option<String>,
    #[serde(default)]
    pub web_expires_at: Option<u64>,
    #[serde(default)]
    pub web_client_id: Option<String>,
}

fn default_tier() -> String {
    "unknown".into()
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AuthStatusDto {
    pub status: String,
    pub user: Option<String>,
    pub tier: String,
    pub error: Option<String>,
    pub session: Option<SpotifySession>,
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
pub struct ResolvedAudio {
    pub track_id: SpotifyId,
    pub file_id: FileId,
    pub format: AudioFileFormat,
    pub codec: String,
    pub content_type: String,
    pub bitrate_kbps: f64,
    pub duration_ms: u64,
}

pub enum ResolveError {
    PremiumRequired(String),
    Failed(String),
}

pub struct SpotifyBackend {
    http: Client,
    pub session_cfg: SessionConfig,
    pub saved: Mutex<Option<SpotifySession>>,
    pub live: Mutex<Option<Session>>,
    pub auth_state: Mutex<AuthStatusDto>,
    pub connect: ConnectBridge,
}

impl SpotifyBackend {
    pub fn new() -> Self {
        static INIT: std::sync::Once = std::sync::Once::new();
        INIT.call_once(|| {
            let _ = rustls::crypto::ring::default_provider().install_default();
        });
        let http = Client::builder()
            .user_agent("PowerBay/0.3 pb-spotify")
            .build()
            .expect("reqwest client");
        Self {
            http,
            session_cfg: SessionConfig::default(),
            saved: Mutex::new(None),
            live: Mutex::new(None),
            connect: ConnectBridge::new(),
            auth_state: Mutex::new(AuthStatusDto {
                status: "idle".into(),
                user: None,
                tier: "unknown".into(),
                error: None,
                session: None,
            }),
        }
    }

    fn now_unix() -> u64 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0)
    }

    pub async fn start_oauth(self: &Arc<Self>) -> Result<String, String> {
        // Puerto clásico de librespot (8898); si está ocupado, el SO elige uno libre en 127.0.0.1.
        let listener = match TcpListener::bind("127.0.0.1:8898").await {
            Ok(l) => l,
            Err(_) => TcpListener::bind("127.0.0.1:0")
                .await
                .map_err(|e| format!("No se pudo abrir listener local para OAuth: {e}"))?,
        };
        let port = listener.local_addr().unwrap().port();
        let redirect_uri = format!("http://127.0.0.1:{port}/login");

        let mut verifier_bytes = [0u8; 32];
        rand::rng().fill_bytes(&mut verifier_bytes);
        let verifier = URL_SAFE_NO_PAD.encode(verifier_bytes);
        let challenge = URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.as_bytes()));

        let mut state_bytes = [0u8; 16];
        rand::rng().fill_bytes(&mut state_bytes);
        let csrf = URL_SAFE_NO_PAD.encode(state_bytes);

        let mut url = Url::parse(ACCOUNTS_AUTH).unwrap();
        url.query_pairs_mut()
            .append_pair("response_type", "code")
            .append_pair("client_id", &self.session_cfg.client_id)
            .append_pair("redirect_uri", &redirect_uri)
            .append_pair("scope", SCOPES)
            .append_pair("code_challenge_method", "S256")
            .append_pair("code_challenge", &challenge)
            .append_pair("state", &csrf);

        *self.auth_state.lock().await = AuthStatusDto {
            status: "pending".into(),
            user: None,
            tier: "unknown".into(),
            error: None,
            session: None,
        };

        let me = self.clone();
        tokio::spawn(async move {
            let res = me
                .finish_oauth(listener, redirect_uri, verifier, csrf)
                .await;
            let mut st = me.auth_state.lock().await;
            match res {
                Ok(sess) => {
                    *st = AuthStatusDto {
                        status: "ok".into(),
                        user: Some(sess.user.clone()),
                        tier: sess.tier.clone(),
                        error: None,
                        session: Some(sess),
                    };
                }
                Err(msg) => {
                    *st = AuthStatusDto {
                        status: "error".into(),
                        user: None,
                        tier: "unknown".into(),
                        error: Some(msg),
                        session: None,
                    };
                }
            }
        });

        Ok(url.to_string())
    }

    async fn finish_oauth(
        &self,
        listener: TcpListener,
        redirect_uri: String,
        verifier: String,
        expected_state: String,
    ) -> Result<SpotifySession, String> {
        let code = wait_for_callback(listener, &expected_state).await?;
        let res = self
            .http
            .post(ACCOUNTS_TOKEN)
            .form(&[
                ("grant_type", "authorization_code"),
                ("client_id", self.session_cfg.client_id.as_str()),
                ("code", code.as_str()),
                ("redirect_uri", redirect_uri.as_str()),
                ("code_verifier", verifier.as_str()),
            ])
            .send()
            .await
            .map_err(|e| format!("Error al intercambiar código con Spotify: {e}"))?;

        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("Respuesta inválida de Spotify: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&body, status.as_u16()));
        }

        let access = str_field(&body, "access_token").ok_or("Spotify no devolvió access_token.")?;
        let refresh = str_field(&body, "refresh_token").ok_or("Spotify no devolvió refresh_token.")?;
        let expires_in = body.get("expires_in").and_then(Value::as_u64).unwrap_or(3600);

        let mut sess = SpotifySession {
            access_token: access,
            refresh_token: refresh,
            expires_at: Self::now_unix() + expires_in,
            user: String::new(),
            tier: "unknown".into(),
            web_access_token: None,
            web_refresh_token: None,
            web_expires_at: None,
            web_client_id: None,
        };
        if let Some(prev) = self.saved.lock().await.as_ref() {
            sess.web_access_token = prev.web_access_token.clone();
            sess.web_refresh_token = prev.web_refresh_token.clone();
            sess.web_expires_at = prev.web_expires_at;
            sess.web_client_id = prev.web_client_id.clone();
        }
        self.connect_and_populate(&mut sess).await?;
        *self.saved.lock().await = Some(sess.clone());
        Ok(sess)
    }

    pub async fn start_web_oauth(self: &Arc<Self>, client_id: &str) -> Result<String, String> {
        let cid = client_id.trim().to_string();
        if cid.is_empty() {
            return Err("Falta el Client ID personal de Spotify.".into());
        }
        let listener = TcpListener::bind(("127.0.0.1", WEB_REDIRECT_PORT))
            .await
            .map_err(|e| format!("No se pudo abrir el puerto {WEB_REDIRECT_PORT} para Web API: {e}"))?;
        let redirect_uri = format!("http://127.0.0.1:{WEB_REDIRECT_PORT}/login");

        let mut verifier_bytes = [0u8; 32];
        rand::rng().fill_bytes(&mut verifier_bytes);
        let verifier = URL_SAFE_NO_PAD.encode(verifier_bytes);
        let challenge = URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.as_bytes()));

        let mut state_bytes = [0u8; 16];
        rand::rng().fill_bytes(&mut state_bytes);
        let csrf = URL_SAFE_NO_PAD.encode(state_bytes);

        let mut url = Url::parse(ACCOUNTS_AUTH).unwrap();
        url.query_pairs_mut()
            .append_pair("response_type", "code")
            .append_pair("client_id", &cid)
            .append_pair("redirect_uri", &redirect_uri)
            .append_pair("scope", WEB_SCOPES)
            .append_pair("code_challenge_method", "S256")
            .append_pair("code_challenge", &challenge)
            .append_pair("state", &csrf);

        *self.auth_state.lock().await = AuthStatusDto {
            status: "pending".into(),
            user: None,
            tier: "unknown".into(),
            error: None,
            session: None,
        };

        let me = self.clone();
        tokio::spawn(async move {
            let res = me
                .finish_web_oauth(listener, cid, redirect_uri, verifier, csrf)
                .await;
            let mut st = me.auth_state.lock().await;
            match res {
                Ok(sess) => {
                    *st = AuthStatusDto {
                        status: "ok".into(),
                        user: Some(sess.user.clone()),
                        tier: sess.tier.clone(),
                        error: None,
                        session: Some(sess),
                    };
                }
                Err(msg) => {
                    *st = AuthStatusDto {
                        status: "error".into(),
                        user: None,
                        tier: "unknown".into(),
                        error: Some(msg),
                        session: None,
                    };
                }
            }
        });

        Ok(url.to_string())
    }

    async fn finish_web_oauth(
        &self,
        listener: TcpListener,
        client_id: String,
        redirect_uri: String,
        verifier: String,
        expected_state: String,
    ) -> Result<SpotifySession, String> {
        let code = wait_for_callback(listener, &expected_state).await?;
        let res = self
            .http
            .post(ACCOUNTS_TOKEN)
            .form(&[
                ("grant_type", "authorization_code"),
                ("client_id", client_id.as_str()),
                ("code", code.as_str()),
                ("redirect_uri", redirect_uri.as_str()),
                ("code_verifier", verifier.as_str()),
            ])
            .send()
            .await
            .map_err(|e| format!("Error al intercambiar código Web API con Spotify: {e}"))?;

        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("Respuesta inválida de Spotify: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&body, status.as_u16()));
        }

        let access = str_field(&body, "access_token").ok_or("Spotify no devolvió access_token.")?;
        let refresh = str_field(&body, "refresh_token");
        let expires_in = body.get("expires_in").and_then(Value::as_u64).unwrap_or(3600);

        let mut guard = self.saved.lock().await;
        let mut sess = guard.clone().ok_or("Conectá primero tu sesión principal de Spotify.")?;
        sess.web_client_id = Some(client_id);
        sess.web_access_token = Some(access);
        if refresh.is_some() {
            sess.web_refresh_token = refresh;
        }
        sess.web_expires_at = Some(Self::now_unix() + expires_in);
        *guard = Some(sess.clone());
        Ok(sess)
    }

    pub async fn restore(&self, mut sess: SpotifySession) -> Result<SpotifySession, String> {
        self.ensure_fresh_token(&mut sess).await?;
        self.connect_and_populate(&mut sess).await?;
        *self.saved.lock().await = Some(sess.clone());
        Ok(sess)
    }

    async fn ensure_fresh_token(&self, sess: &mut SpotifySession) -> Result<(), String> {
        if !sess.access_token.is_empty() && sess.expires_at > Self::now_unix() + 60 {
            return Ok(());
        }
        let res = self
            .http
            .post(ACCOUNTS_TOKEN)
            .form(&[
                ("grant_type", "refresh_token"),
                ("refresh_token", sess.refresh_token.as_str()),
                ("client_id", self.session_cfg.client_id.as_str()),
            ])
            .send()
            .await
            .map_err(|e| format!("Error refrescando sesión de Spotify: {e}"))?;
        let status = res.status();
        let body: Value = res.json().await.map_err(|e| format!("JSON inválido al refrescar Spotify: {e}"))?;
        if !status.is_success() {
            return Err(extract_error(&body, status.as_u16()));
        }
        sess.access_token = str_field(&body, "access_token").ok_or("Spotify no devolvió access_token.")?;
        if let Some(rt) = str_field(&body, "refresh_token") {
            sess.refresh_token = rt;
        }
        let expires_in = body.get("expires_in").and_then(Value::as_u64).unwrap_or(3600);
        sess.expires_at = Self::now_unix() + expires_in;
        self.ensure_fresh_web_token(sess).await;
        Ok(())
    }

    async fn ensure_fresh_web_token(&self, sess: &mut SpotifySession) {
        let (Some(ref cid), Some(ref rt)) = (sess.web_client_id.clone(), sess.web_refresh_token.clone()) else {
            return;
        };
        let exp = sess.web_expires_at.unwrap_or(0);
        if sess.web_access_token.as_ref().is_some_and(|t| !t.is_empty()) && exp > Self::now_unix() + 60 {
            return;
        }
        if let Ok(res) = self
            .http
            .post(ACCOUNTS_TOKEN)
            .form(&[
                ("grant_type", "refresh_token"),
                ("refresh_token", rt.as_str()),
                ("client_id", cid.as_str()),
            ])
            .send()
            .await
        {
            if res.status().is_success() {
                if let Ok(body) = res.json::<Value>().await {
                    if let Some(tok) = str_field(&body, "access_token") {
                        sess.web_access_token = Some(tok);
                        if let Some(new_rt) = str_field(&body, "refresh_token") {
                            sess.web_refresh_token = Some(new_rt);
                        }
                        let expires_in = body.get("expires_in").and_then(Value::as_u64).unwrap_or(3600);
                        sess.web_expires_at = Some(Self::now_unix() + expires_in);
                    }
                }
            }
        }
    }

    async fn connect_and_populate(&self, sess: &mut SpotifySession) -> Result<(), String> {
        // Conecta sesión librespot con el access_token OAuth.
        let session = Session::new(self.session_cfg.clone(), None);
        session
            .connect(Credentials::with_access_token(sess.access_token.clone()), false)
            .await
            .map_err(|e| format!("No se pudo conectar la sesión librespot: {e}"))?;

        let tier = session
            .get_user_attribute("type")
            .map(|t| t.to_lowercase())
            .unwrap_or_else(|| "unknown".into());
        sess.tier = if tier.contains("premium") || tier.contains("unlimited") || tier.contains("family") || tier.contains("duo") {
            "premium".into()
        } else if tier.contains("free") || tier.contains("open") {
            "free".into()
        } else {
            tier
        };

        if let Ok(me) = self.web_get(sess, "/me", &[]).await {
            sess.user = str_field(&me, "display_name")
                .or_else(|| str_field(&me, "id"))
                .unwrap_or_else(|| session.username());
            if sess.tier == "unknown" {
                if let Some(p) = str_field(&me, "product") {
                    sess.tier = if p == "premium" { "premium".into() } else { p };
                }
            }
        } else {
            sess.user = session.username();
        }
        if sess.user.is_empty() {
            sess.user = "usuario de Spotify".into();
        }

        *self.live.lock().await = Some(session);
        if let Err(e) = self.connect.start(self.session_cfg.clone(), sess.access_token.clone()).await {
            eprintln!("[pb-spotify] Connect warning: {e}");
        }
        Ok(())
    }

    async fn live_session(&self) -> Result<Session, String> {
        if let Some(s) = self.live.lock().await.clone() {
            if !s.is_invalid() {
                return Ok(s);
            }
        }
        let mut saved = self
            .saved
            .lock()
            .await
            .clone()
            .ok_or_else(|| "Spotify no está conectado.".to_string())?;
        self.ensure_fresh_token(&mut saved).await?;
        self.connect_and_populate(&mut saved).await?;
        *self.saved.lock().await = Some(saved);
        self.live
            .lock()
            .await
            .clone()
            .ok_or_else(|| "Spotify no está conectado.".to_string())
    }

    async fn web_get(&self, sess: &SpotifySession, path_or_url: &str, query: &[(&str, &str)]) -> Result<Value, String> {
        let url = if path_or_url.starts_with("http") {
            path_or_url.to_string()
        } else {
            format!("{WEB_API}{path_or_url}")
        };
        let bearer = sess
            .web_access_token
            .as_deref()
            .filter(|t| !t.is_empty())
            .unwrap_or(&sess.access_token);
        for attempt in 0..2 {
            let mut req = self.http.get(&url).bearer_auth(bearer);
            if !query.is_empty() {
                req = req.query(query);
            }
            let res = req.send().await.map_err(|e| format!("Error de red con Spotify: {e}"))?;
            let status = res.status();
            if status.as_u16() == 429 && attempt == 0 {
                let wait_secs = res
                    .headers()
                    .get("retry-after")
                    .and_then(|v| v.to_str().ok())
                    .and_then(|s| s.trim().parse::<u64>().ok())
                    .unwrap_or(0);
                if (1..=3).contains(&wait_secs) {
                    tokio::time::sleep(std::time::Duration::from_secs(wait_secs)).await;
                    continue;
                }
            }
            let text = res.text().await.map_err(|e| format!("Respuesta inválida de Spotify: {e}"))?;
            let body: Value = serde_json::from_str(&text)
                .unwrap_or_else(|_| serde_json::json!({ "error": text }));
            if !status.is_success() {
                if status.as_u16() == 429 {
                    return Err("Spotify limitó las peticiones compartidas (429). Cargá tu Client ID personal en Cuentas ▸ Spotify ▸ Opciones avanzadas.".into());
                }
                return Err(extract_error(&body, status.as_u16()));
            }
            return Ok(body);
        }
        Err("Spotify limitó las peticiones (429).".into())
    }

    async fn web_post(&self, sess: &SpotifySession, path: &str, payload: &Value) -> Result<Value, String> {
        let url = format!("{WEB_API}{path}");
        let bearer = sess
            .web_access_token
            .as_deref()
            .filter(|t| !t.is_empty())
            .unwrap_or(&sess.access_token);
        let res = self
            .http
            .post(&url)
            .bearer_auth(bearer)
            .json(payload)
            .send()
            .await
            .map_err(|e| format!("Error de red con Spotify: {e}"))?;
        let status = res.status();
        let text = res.text().await.map_err(|e| format!("Respuesta inválida de Spotify: {e}"))?;
        let body: Value = serde_json::from_str(&text)
            .unwrap_or_else(|_| serde_json::json!({ "error": text }));
        if !status.is_success() {
            if status.as_u16() == 403 {
                return Err("Spotify requiere reconectar tu cuenta en Menú ▸ Cuentas para otorgar permisos de creación de listas.".into());
            }
            if status.as_u16() == 429 {
                return Err("Spotify limitó las peticiones compartidas (429). Cargá tu Client ID personal en Cuentas ▸ Spotify.".into());
            }
            return Err(extract_error(&body, status.as_u16()));
        }
        Ok(body)
    }

    pub async fn create_playlist(&self, name: &str, description: Option<&str>, public: bool) -> Result<PlaylistDto, String> {
        let name = name.trim();
        if name.is_empty() {
            return Err("El nombre de la lista no puede estar vacío.".into());
        }
        let sess = self.with_web_session().await?;
        let payload = serde_json::json!({
            "name": name,
            "description": description.unwrap_or(""),
            "public": public
        });
        let val = self.web_post(&sess, "/me/playlists", &payload).await?;
        let id = val
            .get("id")
            .and_then(Value::as_str)
            .ok_or_else(|| "Spotify no devolvió el ID de la lista creada.".to_string())?
            .to_string();
        let returned_name = val
            .get("name")
            .and_then(Value::as_str)
            .unwrap_or(name)
            .to_string();
        Ok(PlaylistDto {
            id,
            name: returned_name,
            owner: Some(sess.user),
            track_count: 0,
            cover_url: None,
        })
    }

    pub async fn add_tracks_to_playlist(&self, id: &str, track_ids: &[String]) -> Result<(), String> {
        if track_ids.is_empty() {
            return Ok(());
        }
        let sess = self.with_web_session().await?;
        let uris: Vec<String> = track_ids
            .iter()
            .filter(|s| !s.trim().is_empty())
            .map(|s| if s.starts_with("spotify:track:") { s.clone() } else { format!("spotify:track:{s}") })
            .collect();
        if uris.is_empty() {
            return Ok(());
        }
        for chunk in uris.chunks(100) {
            let payload = serde_json::json!({ "uris": chunk });
            let _ = self.web_post(&sess, &format!("/playlists/{id}/tracks"), &payload).await?;
        }
        Ok(())
    }

    async fn with_web_session(&self) -> Result<SpotifySession, String> {
        let mut guard = self.saved.lock().await;
        let sess = guard.as_mut().ok_or_else(|| "Spotify no está conectado.".to_string())?;
        self.ensure_fresh_token(sess).await?;
        self.ensure_fresh_web_token(sess).await;
        Ok(sess.clone())
    }

    async fn pathfinder_search(&self, session: &Session, q: &str, kind: &str, limit: u32) -> Result<SearchDto, String> {
        let token = session
            .login5()
            .auth_token()
            .await
            .map_err(|e| format!("No se pudo obtener token interno de Spotify: {e}"))?;
        let client_token = session
            .spclient()
            .client_token()
            .await
            .map_err(|e| format!("No se pudo obtener client-token de Spotify: {e}"))?;

        let payload = serde_json::json!({
            "operationName": "searchDesktop",
            "variables": {
                "searchTerm": q,
                "offset": 0,
                "limit": limit.clamp(1, 50),
                "numberOfTopResults": 5,
                "includeAudiobooks": false,
                "includeArtistHasConcertsField": false,
                "includePreReleases": true,
                "includeAuthors": true,
                "includeEpisodeContentRatingsV2": false,
            },
            "extensions": {
                "persistedQuery": {
                    "version": 1,
                    "sha256Hash": SEARCH_DESKTOP_HASH,
                }
            }
        });

        let res = self
            .http
            .post(PATHFINDER_V2)
            .bearer_auth(&token.access_token)
            .header("client-token", &client_token)
            .json(&payload)
            .send()
            .await
            .map_err(|e| format!("Error de red en Pathfinder: {e}"))?;

        let status = res.status();
        let text = res.text().await.unwrap_or_default();
        if !status.is_success() {
            return Err(format!("Pathfinder HTTP {status}"));
        }
        let val: Value = serde_json::from_str(&text).map_err(|_| "Respuesta Pathfinder inválida.".to_string())?;
        let parsed = parse_pathfinder_search(&val, kind);
        if parsed.tracks.is_empty()
            && parsed.albums.is_empty()
            && parsed.artists.is_empty()
            && parsed.playlists.is_empty()
        {
            return Err("Pathfinder sin resultados.".into());
        }
        Ok(parsed)
    }

    async fn resolve_track_page(&self, session: &Session, uris: Vec<SpotifyUri>, offset: usize, limit: usize) -> TrackPageDto {
        let track_uris: Vec<SpotifyUri> = uris
            .into_iter()
            .filter(|u| matches!(u, SpotifyUri::Track { .. }))
            .collect();
        let total = track_uris.len();
        let lim = limit.clamp(1, 50);
        let slice: Vec<SpotifyUri> = track_uris.into_iter().skip(offset).take(lim).collect();
        let has_more = offset + slice.len() < total && !slice.is_empty();
        let tracks = self.resolve_tracks_from_uris(session, slice, lim).await;
        TrackPageDto { tracks, total, offset, limit: lim, has_more }
    }

    async fn resolve_tracks_from_uris(&self, session: &Session, uris: Vec<SpotifyUri>, limit: usize) -> Vec<TrackDto> {
        let mut set = tokio::task::JoinSet::new();
        let sem = Arc::new(tokio::sync::Semaphore::new(10));
        for (idx, uri) in uris.into_iter().take(limit).enumerate() {
            if !matches!(uri, SpotifyUri::Track { .. }) {
                continue;
            }
            let s = session.clone();
            let permit_sem = sem.clone();
            set.spawn(async move {
                let _permit = permit_sem.acquire().await.ok();
                let dto = Track::get(&s, &uri).await.ok().and_then(|t| track_from_metadata(&t));
                (idx, dto)
            });
        }
        let mut ordered = Vec::new();
        while let Some(res) = set.join_next().await {
            if let Ok((idx, Some(dto))) = res {
                ordered.push((idx, dto));
            }
        }
        ordered.sort_by_key(|(idx, _)| *idx);
        ordered.into_iter().map(|(_, dto)| dto).collect()
    }

    async fn context_search_tracks(&self, session: &Session, q: &str, limit: usize) -> Result<Vec<TrackDto>, String> {
        let encoded: String = url::form_urlencoded::byte_serialize(q.as_bytes()).collect();
        let ctx_uri = format!("spotify:search:{}", encoded.replace("%20", "+"));
        let ctx = session
            .spclient()
            .get_context(&ctx_uri)
            .await
            .map_err(|e| format!("Error buscando en spclient: {e}"))?;
        let uris = uris_from_context(&ctx);
        Ok(self.resolve_tracks_from_uris(session, uris, limit).await)
    }

    pub async fn search(&self, q: &str, kind: &str, limit: u32) -> Result<SearchDto, String> {
        let sess = self.with_web_session().await?;
        if sess.web_access_token.as_ref().is_some_and(|t| !t.is_empty()) {
            let lim = limit.clamp(1, 10).to_string();
            let stype = match kind {
                "albums" => "album",
                "artists" => "artist",
                "playlists" => "playlist",
                _ => "track",
            };
            if let Ok(val) = self
                .web_get(&sess, "/search", &[("q", q), ("type", stype), ("limit", &lim)])
                .await
            {
                return Ok(parse_search(&val));
            }
        }

        if let Ok(session) = self.live_session().await {
            if let Ok(dto) = self.pathfinder_search(&session, q, kind, limit).await {
                return Ok(dto);
            }
            if kind == "tracks" {
                if let Ok(tracks) = self.context_search_tracks(&session, q, limit.clamp(1, 50) as usize).await {
                    if !tracks.is_empty() {
                        return Ok(SearchDto { tracks, ..Default::default() });
                    }
                }
            }
        }

        let lim = limit.clamp(1, 10).to_string();
        let stype = match kind {
            "albums" => "album",
            "artists" => "artist",
            "playlists" => "playlist",
            _ => "track",
        };
        let val = self
            .web_get(&sess, "/search", &[("q", q), ("type", stype), ("limit", &lim)])
            .await?;
        Ok(parse_search(&val))
    }

    pub async fn playlists(&self) -> Result<Vec<PlaylistDto>, String> {
        if let Ok(session) = self.live_session().await {
            if let Ok(list) = self.playlists_via_spclient(&session).await {
                if list.len() > 1 {
                    return Ok(list);
                }
            }
        }
        let sess = self.with_web_session().await?;
        let mut list = Vec::new();
        let liked_count = self
            .web_get(&sess, "/me/tracks", &[("limit", "1")])
            .await
            .ok()
            .and_then(|v| v.get("total").and_then(Value::as_u64))
            .unwrap_or(0) as u32;
        list.push(PlaylistDto {
            id: "liked".into(),
            name: "Canciones que me gustan".into(),
            owner: Some(sess.user.clone()),
            track_count: liked_count,
            cover_url: None,
        });

        let mut next: Option<String> = Some("/me/playlists?limit=50".into());
        while let Some(url) = next {
            let val = self.web_get(&sess, &url, &[]).await?;
            if let Some(items) = val.get("items").and_then(Value::as_array) {
                for p in items {
                    if let Some(dto) = parse_playlist(p) {
                        list.push(dto);
                    }
                }
            }
            next = str_field(&val, "next");
            if list.len() >= 300 {
                break;
            }
        }
        Ok(list)
    }

    async fn playlists_via_spclient(&self, session: &Session) -> Result<Vec<PlaylistDto>, String> {
        use librespot_metadata::playlist::list::SelectedListContent;
        use librespot_metadata::Playlist;
        use protobuf::Message;

        let raw = session
            .spclient()
            .get_rootlist(0, Some(200))
            .await
            .map_err(|e| format!("Error leyendo rootlist: {e}"))?;
        let proto = librespot_protocol::playlist4_external::SelectedListContent::parse_from_bytes(&raw)
            .map_err(|e| format!("Protobuf de rootlist inválido: {e}"))?;
        let root = SelectedListContent::try_from(&proto)
            .map_err(|e| format!("Rootlist inválido: {e}"))?;

        let user_label = self
            .saved
            .lock()
            .await
            .as_ref()
            .map(|s| s.user.clone())
            .filter(|u| !u.is_empty())
            .unwrap_or_else(|| session.username());

        let mut list = vec![PlaylistDto {
            id: "liked".into(),
            name: "Canciones que me gustan".into(),
            owner: Some(user_label),
            track_count: 0,
            cover_url: None,
        }];

        let mut set = tokio::task::JoinSet::new();
        let sem = Arc::new(tokio::sync::Semaphore::new(8));
        for (idx, item) in root.contents.items.iter().take(60).enumerate() {
            if !matches!(item.id, SpotifyUri::Playlist { .. }) {
                continue;
            }
            let s = session.clone();
            let permit_sem = sem.clone();
            let uri = item.id.clone();
            set.spawn(async move {
                let _permit = permit_sem.acquire().await.ok();
                let Ok(id) = uri.to_id() else { return (idx, None); };
                let Ok(pl) = Playlist::get(&s, &uri).await else { return (idx, None); };
                let owner = match pl.id {
                    SpotifyUri::Playlist { user, .. } => user,
                    _ => None,
                };
                let cover_url = pl.attributes.picture_sizes.first().map(|p| p.url.clone());
                let dto = PlaylistDto {
                    id,
                    name: pl.attributes.name,
                    owner,
                    track_count: pl.length.max(0) as u32,
                    cover_url,
                };
                (idx, Some(dto))
            });
        }
        let mut ordered = Vec::new();
        while let Some(res) = set.join_next().await {
            if let Ok((idx, Some(dto))) = res {
                ordered.push((idx, dto));
            }
        }
        ordered.sort_by_key(|(idx, _)| *idx);
        list.extend(ordered.into_iter().map(|(_, dto)| dto));
        Ok(list)
    }

    pub async fn liked_albums(&self) -> Result<Vec<AlbumDto>, String> {
        let Ok(sess) = self.with_web_session().await else {
            return Ok(Vec::new());
        };
        if !sess.web_access_token.as_ref().is_some_and(|t| !t.is_empty()) {
            return Ok(Vec::new());
        }
        let Ok(val) = self.web_get(&sess, "/me/albums", &[("limit", "50")]).await else {
            return Ok(Vec::new());
        };
        let mut list = Vec::new();
        if let Some(items) = val.get("items").and_then(Value::as_array) {
            for e in items {
                let obj = e.get("album").filter(|x| x.is_object()).unwrap_or(e);
                if let Some(dto) = parse_album(obj) {
                    list.push(dto);
                }
            }
        }
        Ok(list)
    }

    pub async fn liked_artists(&self) -> Result<Vec<ArtistDto>, String> {
        let Ok(sess) = self.with_web_session().await else {
            return Ok(Vec::new());
        };
        if !sess.web_access_token.as_ref().is_some_and(|t| !t.is_empty()) {
            return Ok(Vec::new());
        }
        let Ok(val) = self
            .web_get(&sess, "/me/following", &[("type", "artist"), ("limit", "50")])
            .await
        else {
            return Ok(Vec::new());
        };
        let mut list = Vec::new();
        if let Some(items) = val
            .get("artists")
            .and_then(|a| a.get("items"))
            .and_then(Value::as_array)
        {
            for e in items {
                if let Some(dto) = parse_artist(e) {
                    list.push(dto);
                }
            }
        }
        Ok(list)
    }

    pub async fn liked_tracks(&self, offset: usize, limit: usize) -> Result<TrackPageDto, String> {
        let lim = limit.clamp(1, 50);
        if let Ok(session) = self.live_session().await {
            let ctx_uri = format!("spotify:user:{}:collection", session.username());
            if let Ok(ctx) = session.spclient().get_context(&ctx_uri).await {
                let page = self.resolve_track_page(&session, uris_from_context(&ctx), offset, lim).await;
                if !page.tracks.is_empty() || offset > 0 || page.total == 0 {
                    return Ok(page);
                }
            }
        }
        let sess = self.with_web_session().await?;
        let lim_s = lim.to_string();
        let off_s = offset.to_string();
        let val = self.web_get(&sess, "/me/tracks", &[("limit", &lim_s), ("offset", &off_s)]).await?;
        Ok(parse_spotify_track_page(&val, offset, lim, true))
    }

    pub async fn playlist_tracks(&self, id: &str, offset: usize, limit: usize) -> Result<TrackPageDto, String> {
        if id == "liked" {
            return self.liked_tracks(offset, limit).await;
        }
        let lim = limit.clamp(1, 50);
        if let (Ok(session), Ok(sid)) = (self.live_session().await, SpotifyId::from_base62(id)) {
            let uri = SpotifyUri::Playlist { id: sid, user: None };
            if let Ok(pl) = librespot_metadata::Playlist::get(&session, &uri).await {
                let uris: Vec<SpotifyUri> = pl.tracks().cloned().collect();
                let page = self.resolve_track_page(&session, uris, offset, lim).await;
                if !page.tracks.is_empty() || offset > 0 || page.total == 0 {
                    return Ok(page);
                }
            }
        }
        let sess = self.with_web_session().await?;
        let lim_s = lim.to_string();
        let off_s = offset.to_string();
        let val = self
            .web_get(&sess, &format!("/playlists/{id}/tracks"), &[("limit", &lim_s), ("offset", &off_s)])
            .await?;
        Ok(parse_spotify_track_page(&val, offset, lim, true))
    }

    pub async fn album_tracks(&self, id: &str, offset: usize, limit: usize) -> Result<TrackPageDto, String> {
        let lim = limit.clamp(1, 50);
        if let (Ok(session), Ok(sid)) = (self.live_session().await, SpotifyId::from_base62(id)) {
            let uri = SpotifyUri::Album { id: sid };
            if let Ok(alb) = librespot_metadata::Album::get(&session, &uri).await {
                let uris: Vec<SpotifyUri> = alb.tracks().cloned().collect();
                let page = self.resolve_track_page(&session, uris, offset, lim).await;
                if !page.tracks.is_empty() || offset > 0 || page.total == 0 {
                    return Ok(page);
                }
            }
        }
        let sess = self.with_web_session().await?;
        let lim_s = lim.to_string();
        let off_s = offset.to_string();
        let val = self
            .web_get(&sess, &format!("/albums/{id}/tracks"), &[("limit", &lim_s), ("offset", &off_s)])
            .await?;
        Ok(parse_spotify_track_page(&val, offset, lim, false))
    }

    pub async fn artist_tracks(&self, id: &str) -> Result<Vec<TrackDto>, String> {
        if let (Ok(session), Ok(sid)) = (self.live_session().await, SpotifyId::from_base62(id)) {
            let uri = SpotifyUri::Artist { id: sid };
            if let Ok(art) = librespot_metadata::Artist::get(&session, &uri).await {
                let mut uris = art.top_tracks.for_country(&session.country());
                if uris.is_empty() {
                    if let Some(first) = art.top_tracks.first() {
                        uris = first.tracks.clone();
                    }
                }
                let tracks = self.resolve_tracks_from_uris(&session, uris.0, 50).await;
                if !tracks.is_empty() {
                    return Ok(tracks);
                }
            }
        }
        let sess = self.with_web_session().await?;
        let val = self
            .web_get(&sess, &format!("/artists/{id}/top-tracks"), &[])
            .await?;
        Ok(val
            .get("tracks")
            .and_then(Value::as_array)
            .map(|a| a.iter().filter_map(parse_track).collect())
            .unwrap_or_default())
    }

    pub async fn lyrics(&self, track_id: &str) -> Result<Option<LyricsDto>, String> {
        let session = self.live_session().await?;
        let sid = SpotifyId::from_base62(track_id)
            .map_err(|e| format!("ID de pista Spotify inválido: {e}"))?;
        let lrc = match Lyrics::get(&session, &sid).await {
            Ok(l) => l,
            Err(_) => return Ok(None),
        };
        Ok(format_spotify_lyrics(&lrc))
    }

    pub async fn resolve_audio(&self, track_id: &str) -> Result<ResolvedAudio, ResolveError> {
        if let Some(saved) = self.saved.lock().await.as_ref() {
            if saved.tier == "free" {
                return Err(ResolveError::PremiumRequired(
                    "Spotify Premium requerido para streaming directo; usando yt-dlp.".into(),
                ));
            }
        }
        let session = self.live_session().await.map_err(ResolveError::Failed)?;
        let sid = SpotifyId::from_base62(track_id)
            .map_err(|e| ResolveError::Failed(format!("ID inválido: {e}")))?;
        let uri = SpotifyUri::Track { id: sid };
        let track = Track::get(&session, &uri)
            .await
            .map_err(|e| ResolveError::Failed(format!("No se pudo leer metadatos de pista: {e}")))?;

        let mut chosen = pick_best_file(&track);
        let mut actual_id = sid;

        if chosen.is_none() {
            for alt_uri in track.alternatives.iter() {
                if let Ok(alt_track) = Track::get(&session, alt_uri).await {
                    if let Some(pick) = pick_best_file(&alt_track) {
                        if let SpotifyUri::Track { id } = alt_track.id {
                            actual_id = id;
                        }
                        chosen = Some(pick);
                        break;
                    }
                }
            }
        }

        let (file_id, format, codec, content_type, kbps) = chosen.ok_or_else(|| {
            ResolveError::Failed("La pista no tiene archivo reproducible en Spotify.".into())
        })?;

        Ok(ResolvedAudio {
            track_id: actual_id,
            file_id,
            format,
            codec: codec.into(),
            content_type: content_type.into(),
            bitrate_kbps: kbps,
            duration_ms: track.duration.max(0) as u64,
        })
    }

    pub async fn fetch_decrypted_audio(&self, resolved: &ResolvedAudio) -> Result<(Bytes, String), ResolveError> {
        let session = self.live_session().await.map_err(ResolveError::Failed)?;
        let key = session
            .audio_key()
            .request(resolved.track_id, resolved.file_id)
            .await
            .map_err(|e| {
                let msg = e.to_string();
                if msg.contains("AesKey") || msg.contains("audio key") {
                    ResolveError::PremiumRequired("Spotify rechazó la clave de audio (cuenta Free o restricción); usando yt-dlp.".into())
                } else {
                    ResolveError::Failed(format!("Error obteniendo clave de audio: {msg}"))
                }
            })?;

        let bps = ((resolved.bitrate_kbps * 1000.0) / 8.0) as usize;
        let file = AudioFile::open(&session, resolved.file_id, bps.max(16_000))
            .await
            .map_err(|e| ResolveError::Failed(format!("No se pudo abrir archivo de audio Spotify: {e}")))?;

        let is_ogg = resolved.codec == "ogg";
        let raw = tokio::task::spawn_blocking(move || -> Result<Vec<u8>, String> {
            let mut dec = AudioDecrypt::new(Some(key), file);
            let mut out = Vec::new();
            dec.read_to_end(&mut out)
                .map_err(|e| format!("Error leyendo stream descifrado: {e}"))?;
            Ok(out)
        })
        .await
        .map_err(|e| ResolveError::Failed(format!("Error interno leyendo audio: {e}")))?
        .map_err(ResolveError::Failed)?;

        let clean = if is_ogg { strip_spotify_ogg_header(raw) } else { Bytes::from(raw) };
        Ok((clean, resolved.content_type.clone()))
    }
}

pub fn pick_best_file(track: &Track) -> Option<(FileId, AudioFileFormat, &'static str, &'static str, f64)> {
    const PREFERENCE: &[(AudioFileFormat, &str, &str, f64)] = &[
        (AudioFileFormat::OGG_VORBIS_320, "ogg", "audio/ogg", 320.0),
        (AudioFileFormat::OGG_VORBIS_160, "ogg", "audio/ogg", 160.0),
        (AudioFileFormat::OGG_VORBIS_96, "ogg", "audio/ogg", 96.0),
        (AudioFileFormat::MP3_320, "mp3", "audio/mpeg", 320.0),
        (AudioFileFormat::MP3_256, "mp3", "audio/mpeg", 256.0),
        (AudioFileFormat::MP3_160, "mp3", "audio/mpeg", 160.0),
    ];
    for &(fmt, codec, mime, kbps) in PREFERENCE {
        if let Some(&fid) = track.files.get(&fmt) {
            return Some((fid, fmt, codec, mime, kbps));
        }
    }
    None
}

pub fn strip_spotify_ogg_header(raw: Vec<u8>) -> Bytes {
    if raw.len() > OGG_SPOTIFY_HEADER_LEN + 4 && &raw[OGG_SPOTIFY_HEADER_LEN..OGG_SPOTIFY_HEADER_LEN + 4] == b"OggS" {
        return Bytes::from(raw).slice(OGG_SPOTIFY_HEADER_LEN..);
    }
    if let Some(pos) = raw.windows(4).take(512).position(|w| w == b"OggS") {
        return Bytes::from(raw).slice(pos..);
    }
    Bytes::from(raw)
}

pub fn format_spotify_lyrics(lrc: &Lyrics) -> Option<LyricsDto> {
    let lines = &lrc.lyrics.lines;
    if lines.is_empty() {
        return None;
    }
    let plain = lines
        .iter()
        .map(|l| l.words.as_str())
        .collect::<Vec<_>>()
        .join("\n");
    if plain.trim().is_empty() {
        return None;
    }
    let synced_lrc = if lrc.lyrics.sync_type == SyncType::LineSynced {
        let mut out = String::new();
        for l in lines {
            if let Ok(ms) = l.start_time_ms.parse::<u64>() {
                let total_cs = ms / 10;
                let cs = total_cs % 100;
                let total_s = total_cs / 100;
                let s = total_s % 60;
                let m = total_s / 60;
                out.push_str(&format!("[{m:02}:{s:02}.{cs:02}] {}\n", l.words));
            }
        }
        if out.is_empty() { None } else { Some(out) }
    } else {
        None
    };

    Some(LyricsDto {
        synced_lrc,
        plain: Some(plain),
        source: "Spotify".into(),
    })
}

async fn wait_for_callback(listener: TcpListener, expected_state: &str) -> Result<String, String> {
    loop {
        let (mut stream, _) = tokio::time::timeout(std::time::Duration::from_secs(240), listener.accept())
            .await
            .map_err(|_| "Se venció el tiempo esperando el login de Spotify.".to_string())?
            .map_err(|e| format!("Error aceptando callback de Spotify: {e}"))?;

        let mut buf = [0u8; 4096];
        let n = stream.read(&mut buf).await.unwrap_or(0);
        if n == 0 {
            continue;
        }
        let req_text = String::from_utf8_lossy(&buf[..n]);
        let target = req_text.lines().next().and_then(|l| l.split_whitespace().nth(1)).unwrap_or("/");
        if !target.starts_with("/login") && !target.starts_with("/callback") {
            let _ = stream
                .write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                .await;
            continue;
        }
        let url = Url::parse(&format!("http://127.0.0.1{target}")).map_err(|_| "URL de callback inválida".to_string())?;
        let mut code = None;
        let mut state = None;
        let mut err = None;
        for (k, v) in url.query_pairs() {
            match k.as_ref() {
                "code" => code = Some(v.into_owned()),
                "state" => state = Some(v.into_owned()),
                "error" => err = Some(v.into_owned()),
                _ => {}
            }
        }
        let ok = err.is_none() && state.as_deref() == Some(expected_state) && code.is_some();
        let msg = if ok {
            "Listo. Ya podés volver a PowerBay y cerrar esta pestaña."
        } else {
            "No se pudo completar el inicio de sesión en Spotify."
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
            return Err(format!("Spotify rechazó el login: {e}"));
        }
        if state.as_deref() != Some(expected_state) {
            return Err("Respuesta OAuth con state inválido.".into());
        }
        return code.ok_or_else(|| "Spotify no devolvió código de autorización.".into());
    }
}

fn uris_from_context(ctx: &librespot_protocol::context::Context) -> Vec<SpotifyUri> {
    let mut out = Vec::new();
    for page in &ctx.pages {
        for t in &page.tracks {
            if let Some(uri_str) = t.uri.as_deref() {
                if let Ok(uri) = SpotifyUri::from_uri(uri_str) {
                    out.push(uri);
                }
            }
        }
    }
    out
}

pub fn track_from_metadata(t: &Track) -> Option<TrackDto> {
    let id = t.id.to_id().ok()?;
    let artist = t
        .artists
        .iter()
        .map(|a| a.name.as_str())
        .collect::<Vec<_>>()
        .join(", ");
    let cover_url = t
        .album
        .covers
        .first()
        .and_then(|img| img.id.to_base16().ok())
        .map(|hex| format!("https://i.scdn.co/image/{hex}"));
    let isrc = t
        .external_ids
        .iter()
        .find(|e| e.external_type == "isrc")
        .map(|e| e.id.clone());
    Some(TrackDto {
        id,
        title: t.name.clone(),
        artist,
        album: if t.album.name.is_empty() { None } else { Some(t.album.name.clone()) },
        duration_ms: t.duration.max(0) as u64,
        isrc,
        cover_url,
    })
}

fn id_from_spotify_uri(uri: Option<&str>) -> Option<String> {
    uri?.rsplit(':').next().filter(|s| !s.is_empty()).map(str::to_string)
}

fn pick_source_image(sources: Option<&Value>) -> Option<String> {
    let arr = sources?.as_array()?;
    arr.iter()
        .find(|i| i.get("width").and_then(Value::as_u64).is_some_and(|w| w <= 700))
        .or_else(|| arr.first())
        .and_then(|i| str_field(i, "url"))
}

pub fn parse_pathfinder_search(val: &Value, kind: &str) -> SearchDto {
    let root = val
        .get("data")
        .and_then(|d| d.get("searchV2").or(Some(d)))
        .unwrap_or(val);

    let mut out = SearchDto::default();
    if kind == "tracks" || kind == "all" {
        if let Some(items) = root.get("tracksV2").and_then(|x| x.get("items")).and_then(Value::as_array) {
            for entry in items {
                let Some(d) = entry.get("item").and_then(|i| i.get("data")) else { continue };
                let Some(id) = id_from_spotify_uri(str_field(d, "uri").as_deref()) else { continue };
                let Some(title) = str_field(d, "name") else { continue };
                let artist = d
                    .get("artists")
                    .and_then(|a| a.get("items"))
                    .and_then(Value::as_array)
                    .map(|arr| {
                        arr.iter()
                            .filter_map(|x| x.get("profile").and_then(|p| str_field(p, "name")).or_else(|| str_field(x, "name")))
                            .collect::<Vec<_>>()
                            .join(", ")
                    })
                    .unwrap_or_default();
                let album_obj = d.get("albumOfTrack");
                let album = album_obj.and_then(|a| str_field(a, "name"));
                let cover_url = album_obj
                    .and_then(|a| a.get("coverArt"))
                    .and_then(|c| pick_source_image(c.get("sources")));
                let duration_ms = d
                    .get("duration")
                    .and_then(|x| x.get("totalMilliseconds"))
                    .and_then(Value::as_u64)
                    .unwrap_or(0);
                out.tracks.push(TrackDto { id, title, artist, album, duration_ms, isrc: None, cover_url });
            }
        }
    }
    if kind == "albums" || kind == "all" {
        if let Some(items) = root.get("albums").and_then(|x| x.get("items")).and_then(Value::as_array) {
            for entry in items {
                let Some(d) = entry.get("data") else { continue };
                let Some(id) = id_from_spotify_uri(str_field(d, "uri").as_deref()) else { continue };
                let Some(title) = str_field(d, "name") else { continue };
                let artist = d
                    .get("artists")
                    .and_then(|a| a.get("items"))
                    .and_then(Value::as_array)
                    .map(|arr| {
                        arr.iter()
                            .filter_map(|x| x.get("profile").and_then(|p| str_field(p, "name")))
                            .collect::<Vec<_>>()
                            .join(", ")
                    })
                    .unwrap_or_default();
                let year = d.get("date").and_then(|dt| dt.get("year")).and_then(Value::as_i64).map(|y| y as i32);
                let cover_url = d.get("coverArt").and_then(|c| pick_source_image(c.get("sources")));
                out.albums.push(AlbumDto { id, title, artist, year, track_count: 0, cover_url });
            }
        }
    }
    if kind == "artists" || kind == "all" {
        if let Some(items) = root.get("artists").and_then(|x| x.get("items")).and_then(Value::as_array) {
            for entry in items {
                let Some(d) = entry.get("data") else { continue };
                let Some(id) = id_from_spotify_uri(str_field(d, "uri").as_deref()) else { continue };
                let Some(name) = d.get("profile").and_then(|p| str_field(p, "name")).or_else(|| str_field(d, "name")) else { continue };
                let cover_url = d
                    .get("visuals")
                    .and_then(|v| v.get("avatarImage"))
                    .and_then(|a| pick_source_image(a.get("sources")));
                out.artists.push(ArtistDto { id, name, cover_url });
            }
        }
    }
    if kind == "playlists" || kind == "all" {
        if let Some(items) = root.get("playlists").and_then(|x| x.get("items")).and_then(Value::as_array) {
            for entry in items {
                let Some(d) = entry.get("data") else { continue };
                let Some(id) = id_from_spotify_uri(str_field(d, "uri").as_deref()) else { continue };
                let Some(name) = str_field(d, "name") else { continue };
                let owner = d
                    .get("ownerV2")
                    .and_then(|o| o.get("data"))
                    .and_then(|o| str_field(o, "name").or_else(|| str_field(o, "username")))
                    .or_else(|| d.get("owner").and_then(|o| str_field(o, "name")));
                let cover_url = d
                    .get("images")
                    .and_then(|i| i.get("items"))
                    .and_then(Value::as_array)
                    .and_then(|a| a.first())
                    .and_then(|x| pick_source_image(x.get("sources")));
                out.playlists.push(PlaylistDto { id, name, owner, track_count: 0, cover_url });
            }
        }
    }
    out
}

pub fn parse_search(val: &Value) -> SearchDto {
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

pub fn parse_track(t: &Value) -> Option<TrackDto> {
    if !t.is_object() {
        return None;
    }
    if t.get("is_local").and_then(Value::as_bool) == Some(true) {
        return None;
    }
    if let Some(ty) = t.get("type").and_then(Value::as_str) {
        if ty != "track" {
            return None;
        }
    }
    let id = str_field(t, "id")?;
    let title = str_field(t, "name")?;
    let artist = t
        .get("artists")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|x| str_field(x, "name"))
                .collect::<Vec<_>>()
                .join(", ")
        })
        .unwrap_or_default();
    let album_obj = t.get("album");
    let album = album_obj.and_then(|a| str_field(a, "name"));
    let cover_url = album_obj.and_then(|a| pick_image(a.get("images")));
    let duration_ms = t.get("duration_ms").and_then(Value::as_u64).unwrap_or(0);
    let isrc = t.get("external_ids").and_then(|e| str_field(e, "isrc"));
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

pub fn parse_album(a: &Value) -> Option<AlbumDto> {
    let id = str_field(a, "id")?;
    let title = str_field(a, "name")?;
    let artist = a
        .get("artists")
        .and_then(Value::as_array)
        .map(|arr| arr.iter().filter_map(|x| str_field(x, "name")).collect::<Vec<_>>().join(", "))
        .unwrap_or_default();
    let year = str_field(a, "release_date").and_then(|d| d.get(0..4).and_then(|y| y.parse::<i32>().ok()));
    let track_count = a.get("total_tracks").and_then(Value::as_u64).unwrap_or(0) as u32;
    let cover_url = pick_image(a.get("images"));
    Some(AlbumDto {
        id,
        title,
        artist,
        year,
        track_count,
        cover_url,
    })
}

pub fn parse_artist(a: &Value) -> Option<ArtistDto> {
    let id = str_field(a, "id")?;
    let name = str_field(a, "name")?;
    let cover_url = pick_image(a.get("images"));
    Some(ArtistDto {
        id,
        name,
        cover_url,
    })
}

pub fn parse_playlist(p: &Value) -> Option<PlaylistDto> {
    if !p.is_object() {
        return None;
    }
    let id = str_field(p, "id")?;
    let name = str_field(p, "name")?;
    let owner = p
        .get("owner")
        .and_then(|o| str_field(o, "display_name").or_else(|| str_field(o, "id")));
    let track_count = p
        .get("tracks")
        .and_then(|t| t.get("total"))
        .or_else(|| p.get("items").and_then(|t| t.get("total")))
        .and_then(Value::as_u64)
        .unwrap_or(0) as u32;
    let cover_url = pick_image(p.get("images"));
    Some(PlaylistDto {
        id,
        name,
        owner,
        track_count,
        cover_url,
    })
}

fn pick_image(images: Option<&Value>) -> Option<String> {
    let arr = images?.as_array()?;
    if arr.is_empty() {
        return None;
    }
    arr.iter()
        .find(|i| i.get("width").and_then(Value::as_u64).is_some_and(|w| w <= 700))
        .or_else(|| arr.first())
        .and_then(|i| str_field(i, "url"))
}

fn str_field(v: &Value, key: &str) -> Option<String> {
    v.get(key).and_then(Value::as_str).map(str::to_string)
}

fn extract_error(v: &Value, status: u16) -> String {
    v.get("error_description")
        .and_then(Value::as_str)
        .map(str::to_string)
        .or_else(|| {
            v.get("error").and_then(|e| {
                e.as_str()
                    .map(str::to_string)
                    .or_else(|| e.get("message").and_then(Value::as_str).map(str::to_string))
            })
        })
        .unwrap_or_else(|| format!("Spotify HTTP {status}"))
}

pub fn parse_spotify_track_page(val: &Value, offset: usize, limit: usize, wrapped_key: bool) -> TrackPageDto {
    let mut tracks = Vec::new();
    if let Some(items) = val.get("items").and_then(Value::as_array) {
        for e in items {
            let obj = if wrapped_key {
                e.get("track").filter(|x| x.is_object()).or_else(|| e.get("item"))
            } else {
                Some(e)
            };
            if let Some(t) = obj.and_then(parse_track) {
                tracks.push(t);
            }
        }
    }
    let total = val
        .get("total")
        .and_then(Value::as_u64)
        .map(|n| n as usize)
        .unwrap_or_else(|| offset + tracks.len());
    let has_more = (offset + tracks.len()) < total && !tracks.is_empty();
    TrackPageDto { tracks, total, offset, limit, has_more }
}

#[cfg(test)]
mod tests {
    use super::*;
    use librespot_metadata::lyrics::{Colors, LyricsInner};

    #[test]
    fn strips_spotify_ogg_header_at_0xa7() {
        let mut raw = vec![0xAA; OGG_SPOTIFY_HEADER_LEN];
        raw.extend_from_slice(b"OggS\x00\x02payload");
        let clean = strip_spotify_ogg_header(raw);
        assert_eq!(&clean[..4], b"OggS");
        assert_eq!(clean.len(), 13);
    }

    #[test]
    fn converts_spotify_line_synced_lyrics_to_lrc() {
        let lrc = Lyrics {
            colors: Colors { background: 0, highlight_text: 0, text: 0 },
            has_vocal_removal: false,
            lyrics: LyricsInner {
                is_dense_typeface: false,
                is_rtl_language: false,
                language: "en".into(),
                lines: vec![
                    librespot_metadata::lyrics::Line { start_time_ms: "12340".into(), end_time_ms: "15000".into(), words: "Hello world".into() },
                    librespot_metadata::lyrics::Line { start_time_ms: "65050".into(), end_time_ms: "70000".into(), words: "Second line".into() },
                ],
                provider: "Musixmatch".into(),
                provider_display_name: "Musixmatch".into(),
                provider_lyrics_id: "1".into(),
                sync_lyrics_uri: "".into(),
                sync_type: SyncType::LineSynced,
            },
        };
        let dto = format_spotify_lyrics(&lrc).unwrap();
        assert_eq!(dto.synced_lrc.as_deref(), Some("[00:12.34] Hello world\n[01:05.05] Second line\n"));
        assert_eq!(dto.plain.as_deref(), Some("Hello world\nSecond line"));
        assert_eq!(dto.source, "Spotify");
    }

    #[test]
    fn parses_spotify_search_and_skips_local_and_episodes() {
        let json = serde_json::json!({
            "tracks": { "items": [
                { "id": "t1", "name": "Song", "type": "track", "duration_ms": 200000, "artists": [{"name": "A"}], "album": {"name": "Al", "images": [{"url": "https://img/300", "width": 300}]} },
                { "id": "t2", "name": "Loc", "is_local": true },
                { "id": "e1", "name": "Ep", "type": "episode" }
            ] },
            "albums": { "items": [{"id": "al1", "name": "Al", "release_date": "2024-01-01", "total_tracks": 12, "artists": [{"name": "A"}]}] }
        });
        let s = parse_search(&json);
        assert_eq!(s.tracks.len(), 1);
        assert_eq!(s.tracks[0].cover_url.as_deref(), Some("https://img/300"));
        assert_eq!(s.albums[0].year, Some(2024));
    }

    #[test]
    fn parses_pathfinder_search_v2() {
        let json = serde_json::json!({
            "data": {
                "searchV2": {
                    "tracksV2": { "items": [{
                        "item": { "data": {
                            "uri": "spotify:track:6rqhFgbbKwnb9MLmUQDhG6",
                            "name": "FRO!",
                            "artists": { "items": [{ "profile": { "name": "Art" } }] },
                            "albumOfTrack": { "name": "Alb", "coverArt": { "sources": [{ "url": "https://img/640", "width": 640 }] } },
                            "duration": { "totalMilliseconds": 185000 }
                        } }
                    }] },
                    "albums": { "items": [{
                        "data": {
                            "uri": "spotify:album:abc123",
                            "name": "Alb",
                            "artists": { "items": [{ "profile": { "name": "Art" } }] },
                            "date": { "year": 2025 },
                            "coverArt": { "sources": [{ "url": "https://img/alb", "width": 300 }] }
                        }
                    }] },
                    "artists": { "items": [{
                        "data": {
                            "uri": "spotify:artist:art123",
                            "profile": { "name": "Art" },
                            "visuals": { "avatarImage": { "sources": [{ "url": "https://img/art", "width": 300 }] } }
                        }
                    }] },
                    "playlists": { "items": [{
                        "data": {
                            "uri": "spotify:playlist:pl123",
                            "name": "Mix",
                            "ownerV2": { "data": { "name": "Owner" } },
                            "images": { "items": [{ "sources": [{ "url": "https://img/pl", "width": 300 }] }] }
                        }
                    }] }
                }
            }
        });
        let s = parse_pathfinder_search(&json, "all");
        assert_eq!(s.tracks.len(), 1);
        assert_eq!(s.tracks[0].id, "6rqhFgbbKwnb9MLmUQDhG6");
        assert_eq!(s.tracks[0].artist, "Art");
        assert_eq!(s.albums[0].year, Some(2025));
        assert_eq!(s.artists[0].id, "art123");
        assert_eq!(s.playlists[0].owner.as_deref(), Some("Owner"));
    }

    #[test]
    fn parses_spotify_track_page_with_total() {
        let json = serde_json::json!({
            "total": 120,
            "items": [
                { "track": { "id": "t1", "name": "Song 1", "type": "track", "duration_ms": 180000, "artists": [{"name": "A"}] } },
                { "track": { "id": "t2", "name": "Song 2", "type": "track", "duration_ms": 190000, "artists": [{"name": "B"}] } }
            ]
        });
        let p = parse_spotify_track_page(&json, 50, 50, true);
        assert_eq!(p.tracks.len(), 2);
        assert_eq!(p.total, 120);
        assert_eq!(p.offset, 50);
        assert_eq!(p.limit, 50);
        assert!(p.has_more);
    }
}
