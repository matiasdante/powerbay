use std::collections::HashMap;
use std::process::Stdio;
use tokio::process::Command;

/// Lanza un subproceso `pb-youtube --login` que abre WebView2 en Google Sign-In
/// y devuelve el mapa de cookies de `music.youtube.com` (incluidas HttpOnly).
pub async fn launch_login_subprocess() -> Result<HashMap<String, String>, String> {
    let exe = std::env::current_exe().map_err(|e| format!("No se pudo ubicar pb-youtube: {e}"))?;
    let output = Command::new(exe)
        .arg("--login")
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .output()
        .await
        .map_err(|e| format!("No se pudo abrir la ventana de inicio de sesión: {e}"))?;

    let stdout = String::from_utf8_lossy(&output.stdout);
    let stderr = String::from_utf8_lossy(&output.stderr);
    for line in stdout.lines().rev() {
        let trimmed = line.trim();
        if trimmed.starts_with('{') {
            let val: serde_json::Value = serde_json::from_str(trimmed)
                .map_err(|e| format!("Respuesta inválida del login: {e}"))?;
            if let Some(err) = val.get("error").and_then(|v| v.as_str()) {
                return Err(err.to_string());
            }
            if let Some(obj) = val.get("cookies").and_then(|v| v.as_object()) {
                let mut map = HashMap::new();
                for (k, v) in obj {
                    if let Some(s) = v.as_str() {
                        map.insert(k.clone(), s.to_string());
                    }
                }
                if !map.is_empty() {
                    return Ok(map);
                }
            }
        }
    }
    if !stderr.trim().is_empty() {
        return Err(stderr.trim().to_string());
    }
    Err("Inicio de sesión cancelado.".into())
}

#[cfg(windows)]
pub fn run_login_window_process() {
    use std::cell::RefCell;
    use std::io::Write;
    use std::rc::Rc;
    use tao::dpi::LogicalSize;
    use tao::event::{Event, WindowEvent};
    use tao::event_loop::{ControlFlow, EventLoop};
    use tao::window::WindowBuilder;
    use wry::{PageLoadEvent, WebContext, WebViewBuilder};

    let login_url = "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fmusic.youtube.com%2F";
    let event_loop = EventLoop::new();
    let window = match WindowBuilder::new()
        .with_title("PowerBay — Iniciar sesión en YouTube Music")
        .with_inner_size(LogicalSize::new(500.0, 680.0))
        .build(&event_loop)
    {
        Ok(w) => w,
        Err(e) => {
            println!("{}", serde_json::json!({ "error": format!("No se pudo crear ventana WebView2: {e}") }));
            let _ = std::io::stdout().flush();
            return;
        }
    };

    let temp_dir = std::env::temp_dir().join(format!("pb-youtube-login-{}", std::process::id()));
    let _ = std::fs::create_dir_all(&temp_dir);
    let mut web_ctx = WebContext::new(Some(temp_dir.clone()));

    let landed_ytm = Rc::new(RefCell::new(false));
    let landed_flag = landed_ytm.clone();

    let webview = match WebViewBuilder::with_web_context(&mut web_ctx)
        .with_url(login_url)
        .with_on_page_load_handler(move |event, url| {
            if matches!(event, PageLoadEvent::Finished) && url.starts_with("https://music.youtube.com") {
                *landed_flag.borrow_mut() = true;
            }
        })
        .build(&window)
    {
        Ok(wv) => wv,
        Err(e) => {
            let _ = std::fs::remove_dir_all(&temp_dir);
            println!("{}", serde_json::json!({ "error": format!("WebView2 no disponible: {e}") }));
            let _ = std::io::stdout().flush();
            return;
        }
    };

    let done = Rc::new(RefCell::new(false));
    event_loop.run(move |event, _, control_flow| {
        *control_flow = ControlFlow::WaitUntil(std::time::Instant::now() + std::time::Duration::from_millis(250));

        if *landed_ytm.borrow() && !*done.borrow() {
            if let Ok(cookies) = webview.cookies_for_url("https://music.youtube.com/") {
                let mut map = HashMap::new();
                for c in cookies {
                    map.insert(c.name().to_string(), c.value().to_string());
                }
                let has_auth = map.contains_key("SAPISID") || map.contains_key("__Secure-3PAPISID");
                if has_auth {
                    *done.borrow_mut() = true;
                    println!("{}", serde_json::json!({ "cookies": map }));
                    let _ = std::io::stdout().flush();
                    let _ = std::fs::remove_dir_all(&temp_dir);
                    *control_flow = ControlFlow::Exit;
                    return;
                }
            }
        }

        if let Event::WindowEvent { event: WindowEvent::CloseRequested, .. } = event {
            if !*done.borrow() {
                println!("{}", serde_json::json!({ "error": "Inicio de sesión cancelado." }));
                let _ = std::io::stdout().flush();
            }
            let _ = std::fs::remove_dir_all(&temp_dir);
            *control_flow = ControlFlow::Exit;
        }
    });
}

#[cfg(not(windows))]
pub fn run_login_window_process() {
    println!("{}", serde_json::json!({ "error": "El inicio de sesión con WebView2 solo está disponible en Windows." }));
}
