#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use serde_json::{json, Value};
use std::io::{BufRead, BufReader, Write};
use std::os::windows::{fs::OpenOptionsExt, process::CommandExt};
use std::process::{Child, ChildStdin, ChildStdout, Command, Stdio};
use std::sync::Mutex;
use tauri::Manager;

struct Service {
    child: Child,
    input: ChildStdin,
    output: BufReader<ChildStdout>,
}

impl Service {
    fn open() -> Result<Self, String> {
        let directory = std::env::current_exe().map_err(|e| e.to_string())?;
        let backend = directory.with_file_name("VicePort.Service.exe");
        let mut child = Command::new(&backend)
            .creation_flags(0x08000000)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|e| format!("Service local introuvable à {}. {e}", backend.display()))?;
        let input = child
            .stdin
            .take()
            .ok_or("Entrée du service indisponible.")?;
        let output = BufReader::new(
            child
                .stdout
                .take()
                .ok_or("Sortie du service indisponible.")?,
        );
        Ok(Self {
            child,
            input,
            output,
        })
    }

    fn exchange(&mut self, action: &str, args: Value) -> Result<Value, String> {
        serde_json::to_writer(&mut self.input, &json!({ "action": action, "args": args }))
            .map_err(|e| e.to_string())?;
        self.input.write_all(b"\n").map_err(|e| e.to_string())?;
        self.input.flush().map_err(|e| e.to_string())?;
        let mut line = String::new();
        if self
            .output
            .read_line(&mut line)
            .map_err(|e| e.to_string())?
            == 0
        {
            return Err("Le service local s’est arrêté. Rouvre l’application.".into());
        }
        let reply: Value = serde_json::from_str(&line).map_err(|e| e.to_string())?;
        if let Some(error) = reply.get("error").and_then(Value::as_str) {
            return Err(error.into());
        }
        Ok(reply.get("data").cloned().unwrap_or(Value::Null))
    }
}

impl Drop for Service {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

type Session = Mutex<Option<Service>>;

#[tauri::command]
async fn service(app: tauri::AppHandle, action: String, args: Value) -> Result<Value, String> {
    let restart = action == "apply-app-update";
    let args = if restart {
        json!({ "appPid": std::process::id() })
    } else {
        args
    };
    let handle = app.clone();
    let response = tauri::async_runtime::spawn_blocking(move || {
        let state = handle.state::<Session>();
        let mut session = state.lock().map_err(|_| "Le service ne répond plus.")?;
        if session.is_none() {
            *session = Some(Service::open()?);
        }
        session
            .as_mut()
            .ok_or("Le service est indisponible.")?
            .exchange(&action, args)
    })
    .await
    .map_err(|e| e.to_string())??;
    if restart {
        app.exit(0);
    }
    Ok(response)
}

#[tauri::command]
fn open_repository(app: tauri::AppHandle, url: String) -> Result<(), String> {
    use tauri_plugin_opener::OpenerExt;
    if !url.starts_with("https://") {
        return Err("Le lien doit utiliser HTTPS.".into());
    }
    app.opener()
        .open_url(url, None::<&str>)
        .map_err(|e| e.to_string())
}

fn main() {
    if let Ok(exe) = std::env::current_exe() {
        let guard = exe.with_file_name(".viceport-update.lock");
        for _ in 0..240 {
            match std::fs::OpenOptions::new()
                .read(true)
                .share_mode(0)
                .open(&guard)
            {
                Err(error) if error.raw_os_error() == Some(32) => {
                    std::thread::sleep(std::time::Duration::from_millis(250));
                }
                _ => break,
            }
        }
    }
    tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, _, _| {
            if let Some(window) = app.get_webview_window("main") {
                let _ = window.unminimize();
                let _ = window.set_focus();
            }
        }))
        .manage(Session::new(None))
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_opener::init())
        .invoke_handler(tauri::generate_handler![service, open_repository])
        .build(tauri::generate_context!())
        .expect("impossible de démarrer VicePort")
        .run(|app, event| {
            if let tauri::RunEvent::Exit = event {
                let session = app.state::<Session>();
                if let Ok(mut state) = session.lock() {
                    if let Some(mut service) = state.take() {
                        let _ = service.exchange("shutdown", json!({}));
                    }
                };
            }
        });
}
