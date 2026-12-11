mod cache;
mod server;
mod tidal;

use rand::RngCore;
use server::AppState;
use std::io::{Read, Write};
use std::net::SocketAddr;
use std::sync::Arc;
use tokio::net::TcpListener;
use tokio::sync::Notify;

#[tokio::main]
async fn main() {
    let _ = rustls::crypto::ring::default_provider().install_default();

    let mut token_bytes = [0u8; 32];
    rand::rng().fill_bytes(&mut token_bytes);
    let token = hex::encode(token_bytes);

    let addr: SocketAddr = "127.0.0.1:0".parse().unwrap();
    let listener = TcpListener::bind(addr).await.expect("bind 127.0.0.1:0");
    let port = listener.local_addr().unwrap().port();

    let state = Arc::new(AppState::new(token.clone(), port));
    let shutdown = Arc::new(Notify::new());

    // Handshake obligatorio en la primera línea de stdout.
    println!("{}", serde_json::json!({ "port": port, "token": token }));
    let _ = std::io::stdout().flush();

    // Se cierra solo cuando PowerBay cierra stdin (EOF).
    let sd = shutdown.clone();
    std::thread::spawn(move || {
        let mut stdin = std::io::stdin().lock();
        let mut buf = [0u8; 64];
        loop {
            match stdin.read(&mut buf) {
                Ok(0) | Err(_) => {
                    sd.notify_waiters();
                    break;
                }
                Ok(_) => {}
            }
        }
    });

    loop {
        tokio::select! {
            _ = shutdown.notified() => break,
            accepted = listener.accept() => {
                let Ok((stream, _)) = accepted else { break; };
                let st = state.clone();
                tokio::spawn(async move {
                    server::serve_connection(stream, st).await;
                });
            }
        }
    }
}
