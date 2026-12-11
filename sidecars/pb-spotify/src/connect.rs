use std::sync::Arc;
use std::time::{Duration, Instant};

use librespot_connect::{ConnectConfig, LoadRequest, LoadRequestOptions, Spirc};
use librespot_core::{
    authentication::Credentials, config::DeviceType, Session, SessionConfig, SpotifyId, SpotifyUri,
};
use librespot_metadata::{Metadata, Track};
use librespot_playback::{
    audio_backend::{Sink, SinkResult},
    config::PlayerConfig,
    convert::Converter,
    decoder::AudioPacket,
    mixer::{self, MixerConfig, NoOpVolume},
    player::{Player, PlayerEvent},
};
use serde::Serialize;
use tokio::sync::Mutex;

use crate::spotify::{track_from_metadata, TrackDto};

struct SilentPacedSink {
    next_deadline: Option<Instant>,
}

impl SilentPacedSink {
    fn new() -> Self {
        Self { next_deadline: None }
    }
}

impl Sink for SilentPacedSink {
    fn start(&mut self) -> SinkResult<()> {
        self.next_deadline = Some(Instant::now());
        Ok(())
    }

    fn stop(&mut self) -> SinkResult<()> {
        self.next_deadline = None;
        Ok(())
    }

    fn write(&mut self, packet: AudioPacket, _converter: &mut Converter) -> SinkResult<()> {
        let frames = match &packet {
            AudioPacket::Samples(s) => s.len() / 2,
            AudioPacket::Raw(_) => 0,
        };
        if frames > 0 {
            let chunk = Duration::from_secs_f64(frames as f64 / 44_100.0);
            let now = Instant::now();
            let target = self.next_deadline.unwrap_or(now) + chunk;
            if target > now {
                std::thread::sleep(target - now);
            }
            self.next_deadline = Some(target);
        }
        Ok(())
    }
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ConnectEventDto {
    pub kind: String, // "play" | "pause" | "resume" | "seek"
    pub track: Option<TrackDto>,
    pub position_ms: u32,
}

pub struct ConnectBridge {
    spirc: Mutex<Option<Spirc>>,
    events: Arc<Mutex<Vec<ConnectEventDto>>>,
    suppress_until: Arc<Mutex<Instant>>,
    last_track_id: Mutex<Option<String>>,
}

impl ConnectBridge {
    pub fn new() -> Self {
        Self {
            spirc: Mutex::new(None),
            events: Arc::new(Mutex::new(Vec::new())),
            suppress_until: Arc::new(Mutex::new(Instant::now())),
            last_track_id: Mutex::new(None),
        }
    }

    pub async fn start(&self, session_cfg: SessionConfig, access_token: String) -> Result<(), String> {
        self.shutdown().await;

        let session = Session::new(session_cfg, None);
        let creds = Credentials::with_access_token(access_token);
        let player = Player::new(
            PlayerConfig::default(),
            session.clone(),
            Box::new(NoOpVolume),
            || Box::new(SilentPacedSink::new()),
        );
        let mixer_builder = mixer::find(None).ok_or("No se encontró mixer de librespot")?;
        let mixer = mixer_builder(MixerConfig::default())
            .map_err(|e| format!("Error inicializando mixer: {e}"))?;

        let mut cfg = ConnectConfig::default();
        cfg.name = "PowerBay".into();
        cfg.device_type = DeviceType::Computer;

        let mut event_rx = player.get_player_event_channel();
        let (spirc, spirc_task) = Spirc::new(cfg, session.clone(), creds, player, mixer)
            .await
            .map_err(|e| format!("No se pudo iniciar Spotify Connect: {e}"))?;

        *self.spirc.lock().await = Some(spirc);

        let events = self.events.clone();
        let suppress = self.suppress_until.clone();
        tokio::spawn(spirc_task);
        tokio::spawn(async move {
            let mut active_track: Option<SpotifyUri> = None;
            while let Some(ev) = event_rx.recv().await {
                if Instant::now() < *suppress.lock().await {
                    if let PlayerEvent::Playing { track_id, .. } = ev {
                        active_track = Some(track_id);
                    }
                    continue;
                }
                match ev {
                    PlayerEvent::Playing { track_id, position_ms, .. } => {
                        let changed = active_track.as_ref() != Some(&track_id);
                        active_track = Some(track_id.clone());
                        if changed {
                            let dto = Track::get(&session, &track_id)
                                .await
                                .ok()
                                .and_then(|t| track_from_metadata(&t));
                            if dto.is_some() {
                                events.lock().await.push(ConnectEventDto {
                                    kind: "play".into(),
                                    track: dto,
                                    position_ms,
                                });
                            }
                        } else {
                            events.lock().await.push(ConnectEventDto {
                                kind: "resume".into(),
                                track: None,
                                position_ms,
                            });
                        }
                    }
                    PlayerEvent::Paused { position_ms, .. } => {
                        events.lock().await.push(ConnectEventDto {
                            kind: "pause".into(),
                            track: None,
                            position_ms,
                        });
                    }
                    PlayerEvent::PositionCorrection { position_ms, .. } => {
                        events.lock().await.push(ConnectEventDto {
                            kind: "seek".into(),
                            track: None,
                            position_ms,
                        });
                    }
                    _ => {}
                }
            }
        });

        Ok(())
    }

    pub async fn sync(&self, action: &str, track_id: Option<&str>, position_ms: u32) -> Result<(), String> {
        let guard = self.spirc.lock().await;
        let Some(spirc) = guard.as_ref() else {
            return Ok(());
        };
        *self.suppress_until.lock().await = Instant::now() + Duration::from_millis(1800);
        match action {
            "load" => {
                let Some(id) = track_id else { return Ok(()) };
                if SpotifyId::from_base62(id).is_err() {
                    return Ok(());
                }
                *self.last_track_id.lock().await = Some(id.to_string());
                let _ = spirc.activate();
                spirc
                    .load(LoadRequest::from_tracks(
                        vec![format!("spotify:track:{id}")],
                        LoadRequestOptions {
                            start_playing: true,
                            seek_to: position_ms,
                            ..Default::default()
                        },
                    ))
                    .map_err(|e| format!("Spotify Connect load falló: {e}"))?;
            }
            "play" => {
                let _ = spirc.activate();
                let _ = spirc.play();
            }
            "pause" => {
                let _ = spirc.pause();
            }
            "seek" => {
                let _ = spirc.set_position_ms(position_ms);
            }
            _ => {}
        }
        Ok(())
    }

    pub async fn drain_events(&self) -> Vec<ConnectEventDto> {
        let mut g = self.events.lock().await;
        std::mem::take(&mut *g)
    }

    pub async fn shutdown(&self) {
        if let Some(sp) = self.spirc.lock().await.take() {
            let _ = sp.shutdown();
        }
        self.events.lock().await.clear();
    }
}
