// Querithm shell (§4): owns the window, the secrets and the sidecar's life. No SQL, no parsing, no drivers.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod chrome;
mod close;
mod credential_guard;
mod files;
mod grants;
mod injection;
mod instance;
mod ipc;
mod keyring;
mod memory;
mod native;
mod shell_log;
mod sidecar;
mod theme;
mod updater;
mod window_state;

use tauri::{Manager, RunEvent, WindowEvent};

fn main() {
    // M18/M21: a panic leaves a crash record in the shell log before `panic = "abort"` ends the process (no threads spawned).
    shell_log::install_panic_hook();
    // H4: before any thread starts (Linux with glibc only; memory.rs).
    #[cfg(all(target_os = "linux", target_env = "gnu"))]
    memory::limit_linux_threads_and_arenas();
    let app = tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_fs::init())
        .plugin(tauri_plugin_updater::Builder::new().build())
        .plugin(window_state::plugin())
        .manage(ipc::Relay::default())
        .manage(sidecar::Supervisor::default())
        .manage(files::PickedFiles::default())
        .manage(updater::Updates::default())
        .manage(close::CloseGuard::default())
        .setup(|app| {
            // Phase D0c: the database-file grant registry, in the config directory no webview fs scope reaches.
            let grants = app.path().app_config_dir()?.join("grants.json");
            app.manage(files::DbGrants::load(grants));
            let data = app.path().data_dir().map(|d| d.join("querithm"));
            if let Ok(data) = &data {
                shell_log::init(data.join("logs"));
            }
            // The window is built here, hidden, with the kept frame (chrome.rs; a window that cannot be built fails the
            // start, as tauri.conf.json's own window would); it takes the kept theme's background, then shows where it
            // was closed, before the slower steps below (§16).
            let config_dir = app.path().app_config_dir().ok();
            let window = chrome::create_main(app, config_dir.as_deref())?;
            theme::apply(&window, config_dir.as_deref());
            // M11: WebKitGTK's document-viewer cache model (memory.rs).
            #[cfg(target_os = "linux")]
            memory::document_viewer_cache(&window);
            window_state::restore(&window);
            // M23: the first instance owns the saved tabs; a second window starts with a new tab.
            let workspace = data.as_deref().map(instance::claim).unwrap_or(instance::Workspace::UNCLAIMED);
            if workspace.owner {
                app.state::<files::DbGrants>().prune_unbound();
            }
            app.manage(workspace);
            // Spawned on the main thread: Linux PR_SET_PDEATHSIG fires when the *spawning thread* exits (§4 step 4). A
            // spawn that fails (M18: a quarantined or missing binary) never aborts the app: the window opens and says why.
            sidecar::start(app.handle());
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            ipc::rpc,
            ipc::results_next,
            ipc::results_discard,
            sidecar::sidecar_status,
            sidecar::sidecar_restart,
            sidecar::app_info,
            keyring::secret_set,
            keyring::secret_delete,
            keyring::secret_exists,
            keyring::secret_end_connection,
            files::import_pick_file,
            files::compare_pick_file,
            files::db_pick_file,
            files::db_grant_write,
            files::db_grant_read_only,
            updater::update_check,
            updater::update_download,
            updater::update_install,
            close::app_close_ack,
            close::app_close_answer,
            theme::app_theme_keep,
            chrome::app_chrome_keep,
        ])
        .build(tauri::generate_context!())
        .expect("failed to build the Querithm shell");

    app.run(|handle, event| match event {
        // H4: closing the main window first asks the webview what closing would end (src/app/quit.ts).
        RunEvent::WindowEvent { label, event: WindowEvent::CloseRequested { api, .. }, .. } if label == close::MAIN => {
            close::on_request(handle, || api.prevent_close());
        }
        // N-R2: a minimized or hidden main window asks WebView2 for its low memory target, a shown one for the normal
        // one (memory.rs). Minimizing resizes the window and takes its focus; restoring does both again.
        #[cfg(windows)]
        RunEvent::WindowEvent { label, event: WindowEvent::Resized(_) | WindowEvent::Focused(_), .. } if label == close::MAIN => {
            if let Some(window) = handle.get_webview_window(close::MAIN) {
                memory::follow_window(&window);
            }
        }
        // The OS quitting the app while the window is open (macOS Quit) asks the same; a programmatic exit or restart
        // (code set) never waits.
        RunEvent::ExitRequested { code: None, api, .. } if handle.get_webview_window(close::MAIN).is_some() => {
            close::on_request(handle, || api.prevent_exit());
        }
        RunEvent::Exit => {
            // §4 step 5: system.shutdown, wait 2 s, then kill.
            handle.state::<sidecar::Supervisor>().shutdown();
        }
        _ => {}
    });
}
