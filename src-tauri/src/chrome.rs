// The window's frame (two-row top bar plan S4, §16 "Two-row title bar"). With the Title bar setting `Querithm (two
// rows)` the app draws row 1 and the window buttons itself, so the window has no system title bar: none at all on
// Windows and Linux, an overlaid one on macOS (the traffic lights over row 1). Linux keeps its system frame by default
// (owner, plan §3.3): without it there may be no shadow, and the resize edges may not work on some Wayland desktops; a
// Linux user who picks `Querithm (two rows)` gets the frameless window from the next start.
//
// The setting lives in the engine's store, which the shell never reads (§4), so, as with the theme (theme.rs), the webview
// tells the shell (`app_chrome_keep`, src/app/windowChrome.ts) and the shell keeps one word in `<app config dir>/chrome`,
// beside grants.json and outside every webview fs scope. At the next start the shell creates the main window with that
// frame, still hidden, and tells the page which frame it got (`window.__QUERITHM_TITLE_BAR__`), so the layout follows
// the frame for the whole run whatever the store says (a store reset, a write that failed).
//
// The file is only a copy: missing, unreadable or holding anything else, Windows and macOS start with the app's title bar
// and Linux with the system's (the setting's defaults). At most `MAX_LEN + 1` bytes of it are read: a large file put
// there costs no memory. The window is built once with its frame, never switched at run time.
use std::io::Read;
use std::path::Path;

use tauri::{App, AppHandle, Manager, Runtime, WebviewWindow, WebviewWindowBuilder};

use crate::theme::Keeper;
use crate::{close, shell_log};

/// Beside grants.json and theme in the app config directory.
pub const FILE: &str = "chrome";
const TMP_FILE: &str = "chrome.tmp";

/// The Title bar setting as the webview names it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Style {
    /// `Querithm (two rows)`: the app draws the title bar.
    App,
    /// The system's title bar and one row of tools.
    System,
}

/// The longest text `parse` reads: one of the two words with some whitespace.
const MAX_LEN: usize = 16;

/// `app` or `system`, nothing else (the file and the command's argument are both untrusted).
pub fn parse(text: &str) -> Option<Style> {
    if text.len() > MAX_LEN {
        return None;
    }
    match text.trim() {
        "app" => Some(Style::App),
        "system" => Some(Style::System),
        _ => None,
    }
}

fn word(style: Style) -> &'static str {
    match style {
        Style::App => "app",
        Style::System => "system",
    }
}

/// The style kept in `file`, if it holds one.
pub fn read(file: &Path) -> Option<Style> {
    read_from(std::fs::File::open(file).ok()?)
}

/// The style in what `source` holds, reading at most one byte more than `parse` accepts (anything longer is no style).
fn read_from(source: impl Read) -> Option<Style> {
    let mut bytes = Vec::with_capacity(MAX_LEN + 1);
    source
        .take(MAX_LEN as u64 + 1)
        .read_to_end(&mut bytes)
        .ok()?;
    parse(std::str::from_utf8(&bytes).ok()?)
}

/// The frame this start gets: the kept one, else the platform's default (the app's title bar; the system's on Linux).
pub fn started(kept: Option<Style>, linux: bool) -> Style {
    match kept {
        Some(style) => style,
        None if linux => Style::System,
        None => Style::App,
    }
}

/// What the page reads before its first script runs: the frame the window was built with.
fn page_script(style: Style) -> String {
    format!("window.__QUERITHM_TITLE_BAR__={:?};", word(style))
}

/// Builds the main window from its tauri.conf.json entry (`create: false` there) with the kept frame. Hidden, as
/// configured: `window_state::restore` shows it.
pub fn create_main<R: Runtime>(
    app: &App<R>,
    config_dir: Option<&Path>,
) -> tauri::Result<WebviewWindow<R>> {
    let style = started(
        config_dir.and_then(|d| read(&d.join(FILE))),
        cfg!(target_os = "linux"),
    );
    let config = app
        .config()
        .app
        .windows
        .iter()
        .find(|w| w.label == close::MAIN)
        .ok_or(tauri::Error::WindowNotFound)?;
    let builder = WebviewWindowBuilder::from_config(app.handle(), config)?
        .initialization_script(page_script(style));
    // Windows and Linux: no system title bar at all (row 1 has the window buttons).
    #[cfg(not(target_os = "macos"))]
    let builder = builder.decorations(style == Style::System);
    // Row 1 is 32 px; the traffic lights sit in its left 78 px (TitleBar.tsx).
    #[cfg(target_os = "macos")]
    let builder = match style {
        Style::App => builder
            .title_bar_style(tauri::TitleBarStyle::Overlay)
            .hidden_title(true)
            .traffic_light_position(tauri::LogicalPosition::new(13.0, 16.0)),
        Style::System => builder,
    };
    builder.build()
}

static KEEPER: Keeper = Keeper::new(FILE, TMP_FILE);

/// The webview loaded the Title bar setting (or the user changed it): kept for the next start.
#[tauri::command]
pub async fn app_chrome_keep(app: AppHandle, style: String) -> Result<(), String> {
    let ticket = KEEPER.ticket();
    let style = parse(&style).ok_or_else(|| "unknown title bar".to_string())?;
    let dir = app.path().app_config_dir().map_err(|e| e.to_string())?;
    KEEPER
        .keep(ticket, &dir, word(style))
        .map(|_| ())
        .map_err(|e| {
            shell_log::write("warn", &format!("title bar setting not kept: {e}"));
            e.to_string()
        })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_two_words_are_read() {
        assert_eq!(parse("app"), Some(Style::App));
        assert_eq!(parse("system\n"), Some(Style::System));
        assert_eq!(parse(" app "), Some(Style::App));
    }

    #[test]
    fn anything_else_is_not_read() {
        for other in [
            "",
            "App",
            "SYSTEM",
            "native",
            "app system",
            "../grants.json",
            "\0",
            "dark",
            "app\0",
            "ａｐｐ",
        ] {
            assert_eq!(parse(other), None, "{other:?}");
        }
        assert_eq!(parse(&format!("app{}", " ".repeat(16))), None);
    }

    #[test]
    fn the_kept_frame_starts_and_with_none_kept_linux_keeps_the_systems() {
        assert_eq!(started(None, false), Style::App);
        assert_eq!(started(Some(Style::App), false), Style::App);
        assert_eq!(started(Some(Style::System), false), Style::System);
        // Linux: the system's frame by default (owner, plan §3.3); the app's when the user chose it.
        assert_eq!(started(None, true), Style::System);
        assert_eq!(started(Some(Style::System), true), Style::System);
        assert_eq!(started(Some(Style::App), true), Style::App);
    }

    /// A source that never ends: reading it whole never returns.
    struct Endless(u8);
    impl Read for Endless {
        fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
            buf.fill(self.0);
            Ok(buf.len())
        }
    }

    #[test]
    fn at_most_one_byte_past_a_word_is_read() {
        assert_eq!(read_from(Endless(b' ')), None);
        assert_eq!(read_from(Endless(b'a')), None);
        assert_eq!(read_from("system".as_bytes()), Some(Style::System));
        assert_eq!(
            read_from(format!("app{}", " ".repeat(13)).as_bytes()),
            Some(Style::App)
        );
        assert_eq!(read_from(format!("app{}", " ".repeat(14)).as_bytes()), None);
        // Valid UTF-8 cut inside a character by the limit: no style, never a panic.
        assert_eq!(read_from("ａｐｐａｐｐ".as_bytes()), None);
    }

    #[test]
    fn the_page_is_told_the_frame_as_a_quoted_word() {
        assert_eq!(
            page_script(Style::App),
            r#"window.__QUERITHM_TITLE_BAR__="app";"#
        );
        assert_eq!(
            page_script(Style::System),
            r#"window.__QUERITHM_TITLE_BAR__="system";"#
        );
    }

    #[test]
    fn a_missing_or_damaged_file_keeps_nothing_and_a_kept_word_reads_back() {
        let dir = std::env::temp_dir().join(format!("querithm-chrome-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let file = dir.join(FILE);
        assert_eq!(read(&file), None);
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(&file, [0xff, 0xfe, 0x00]).unwrap();
        assert_eq!(read(&file), None);
        std::fs::write(&file, "frameless").unwrap();
        assert_eq!(read(&file), None);
        // A large file of garbage, or a word followed by megabytes of it: no style.
        std::fs::write(&file, vec![b'x'; 4 << 20]).unwrap();
        assert_eq!(read(&file), None);
        let mut big = b"system".to_vec();
        big.resize(4 << 20, b' ');
        std::fs::write(&file, big).unwrap();
        assert_eq!(read(&file), None);
        // A directory where the file should be: no style.
        std::fs::remove_file(&file).unwrap();
        std::fs::create_dir(&file).unwrap();
        assert_eq!(read(&file), None);
        std::fs::remove_dir(&file).unwrap();
        std::fs::write(&file, "frameless").unwrap();
        // A damaged file starts like no file.
        assert_eq!(started(read(&file), false), Style::App);
        assert_eq!(started(read(&file), true), Style::System);
        let keeper = Keeper::new(FILE, TMP_FILE);
        let (older, newer) = (keeper.ticket(), keeper.ticket());
        assert!(keeper.keep(newer, &dir, word(Style::System)).unwrap());
        assert!(!keeper.keep(older, &dir, word(Style::App)).unwrap());
        assert_eq!(read(&file), Some(Style::System));
        assert!(!dir.join(TMP_FILE).exists());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
