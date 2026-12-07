// Memory of the shell and its webview (memory audit 2026-11-27 §8: N-R2, H4, M11). Each part is for one OS and fails
// soft: a step that cannot be applied is logged and the app runs as it did before.
//
// - Windows (N-R2): while the main window is minimized or hidden, WebView2 is asked for its LOW memory target
//   (`ICoreWebView2_19::SetMemoryUsageTargetLevel`), and for NORMAL again once it shows. A WebView2 runtime without that
//   interface is logged once and left alone. No browser arguments are set here: `additionalBrowserArgs` would replace
//   wry's own disabled features, and a V8 heap cap (`--js-flags=--max-old-space-size`) turns memory pressure into
//   renderer crashes while Arrow buffers live outside that heap anyway.
// - Linux with glibc (H4): at most 2 malloc arenas and 2 Tokio workers, set first thing in `main`, before any thread.
// - Linux (M11): WebKitGTK's document-viewer cache model, meant for a view of one local document: the app loads one
//   local page and never browses.

/// The memory target asked of the webview.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[cfg_attr(not(windows), allow(dead_code))]
pub enum Level {
    Normal,
    Low,
}

/// Low while the window cannot be seen (minimized or hidden), else Normal.
#[cfg_attr(not(windows), allow(dead_code))]
pub fn level_for(minimized: bool, visible: bool) -> Level {
    if minimized || !visible {
        Level::Low
    } else {
        Level::Normal
    }
}

/// Follows the window: of the many window events (every resize step, every focus change) only a change of level asks
/// the webview anything. Starts at Normal, which is where WebView2 starts.
#[derive(Debug)]
#[cfg_attr(not(windows), allow(dead_code))]
pub struct Follower {
    asked: Level,
    off: bool,
}

#[cfg_attr(not(windows), allow(dead_code))]
impl Follower {
    pub const fn new() -> Self {
        Self { asked: Level::Normal, off: false }
    }

    /// The level to ask for now, or None when it is the one asked for last (or the runtime cannot take one).
    pub fn next(&mut self, minimized: bool, visible: bool) -> Option<Level> {
        if self.off {
            return None;
        }
        let want = level_for(minimized, visible);
        if want == self.asked {
            return None;
        }
        self.asked = want;
        Some(want)
    }

    /// The runtime refused a target (lacks the interface): nothing more is asked. True the first time, so the caller logs once.
    pub fn turn_off(&mut self) -> bool {
        !std::mem::replace(&mut self.off, true)
    }

    /// Reverts an optimistic level change that could not be applied, unless a newer transition superseded it.
    pub fn revert(&mut self, failed: Level) {
        if self.asked == failed {
            self.asked = match failed {
                Level::Low => Level::Normal,
                Level::Normal => Level::Low,
            };
        }
    }
}

#[cfg(windows)]
const E_NOINTERFACE: windows::core::HRESULT = windows::core::HRESULT(0x8000_4002_u32 as i32);

#[cfg(windows)]
static FOLLOWER: std::sync::Mutex<Follower> = std::sync::Mutex::new(Follower::new());

#[cfg(windows)]
fn follower() -> std::sync::MutexGuard<'static, Follower> {
    FOLLOWER.lock().unwrap_or_else(|e| e.into_inner())
}

/// N-R2: called on the main window's resize and focus events (main thread). Asks WebView2 for the level the window's
/// state calls for, when it changed.
#[cfg(windows)]
pub fn follow_window(window: &tauri::WebviewWindow) {
    let minimized = window.is_minimized().unwrap_or(false);
    let visible = window.is_visible().unwrap_or(true);
    // The lock is let go before `with_webview`, whose closure may run at once on this thread and take it again.
    let next = follower().next(minimized, visible);
    let Some(level) = next else { return };
    let asked = window.with_webview(move |webview| {
        if let Err(e) = set_target(&webview, level) {
            let mut f = follower();
            if e.code() == E_NOINTERFACE {
                if f.turn_off() {
                    drop(f);
                    crate::shell_log::write("info", &format!("WebView2 memory target not available (older runtime?), left as it is: {e}"));
                }
            } else {
                f.revert(level);
                drop(f);
                crate::shell_log::write("warn", &format!("WebView2 memory target not applied: {e}"));
            }
        }
    });
    if let Err(e) = asked {
        follower().revert(level);
        crate::shell_log::write("warn", &format!("WebView2 memory target not asked: {e}"));
    }
}

#[cfg(windows)]
fn set_target(webview: &tauri::webview::PlatformWebview, level: Level) -> windows::core::Result<()> {
    use webview2_com::Microsoft::Web::WebView2::Win32::{
        ICoreWebView2_19, COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW, COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL,
    };
    use windows::core::Interface;
    let target = match level {
        Level::Low => COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW,
        Level::Normal => COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL,
    };
    // SAFETY: `with_webview` runs this on the main thread, which owns the WebView2 controller; each call takes and
    // returns owned COM interface pointers. A runtime without ICoreWebView2_19 fails the cast (E_NOINTERFACE).
    unsafe {
        let base = webview.controller().CoreWebView2()?;
        let v19: ICoreWebView2_19 = base.cast()?;
        v19.SetMemoryUsageTargetLevel(target)
    }
}

/// glibc's `M_ARENA_MAX` (malloc.h: `#define M_ARENA_MAX -8`).
#[cfg(all(target_os = "linux", target_env = "gnu"))]
const M_ARENA_MAX: std::os::raw::c_int = -8;

/// H4: at most 2 malloc arenas (glibc makes up to 8 per core, 64 MiB each, as threads allocate) and a Tokio runtime
/// with 2 workers instead of one per core. Call first in `main`: arenas already made stay, and the runtime must be set
/// before Tauri makes its own. A step that fails leaves the default.
#[cfg(all(target_os = "linux", target_env = "gnu"))]
pub fn limit_linux_threads_and_arenas() {
    extern "C" {
        fn mallopt(param: std::os::raw::c_int, value: std::os::raw::c_int) -> std::os::raw::c_int;
    }
    // SAFETY: glibc's mallopt takes two ints and only changes allocator settings; no other thread runs yet.
    if unsafe { mallopt(M_ARENA_MAX, 2) } != 1 {
        crate::shell_log::write("warn", "malloc arena limit not set");
    }
    match tokio::runtime::Builder::new_multi_thread().worker_threads(2).enable_all().build() {
        // Tauri keeps only the handle, and its own default runtime is never dropped either: this one lives as long.
        Ok(runtime) => tauri::async_runtime::set(Box::leak(Box::new(runtime)).handle().clone()),
        Err(e) => crate::shell_log::write("warn", &format!("2-worker runtime not made, using the default: {e}")),
    }
}

/// M11: the document-viewer cache model for the main window's web context. Called in setup.
#[cfg(target_os = "linux")]
pub fn document_viewer_cache(window: &tauri::WebviewWindow) {
    let asked = window.with_webview(|webview| {
        use webkit2gtk::{CacheModel, WebContextExt, WebViewExt};
        match webview.inner().context() {
            Some(context) => context.set_cache_model(CacheModel::DocumentViewer),
            None => crate::shell_log::write("warn", "WebKit cache model not set: the webview has no context"),
        }
    });
    if let Err(e) = asked {
        crate::shell_log::write("warn", &format!("WebKit cache model not set: {e}"));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_window_that_cannot_be_seen_asks_for_low_and_a_shown_one_for_normal() {
        assert_eq!(level_for(true, true), Level::Low);
        assert_eq!(level_for(false, false), Level::Low);
        assert_eq!(level_for(true, false), Level::Low);
        assert_eq!(level_for(false, true), Level::Normal);
    }

    #[test]
    fn only_a_change_of_level_asks_the_webview() {
        let mut f = Follower::new();
        // Resizes and focus changes of a shown window: WebView2 already starts at Normal.
        assert_eq!(f.next(false, true), None);
        assert_eq!(f.next(false, true), None);
        // Minimized: once, however many events follow (resize to 0 x 0, focus lost).
        assert_eq!(f.next(true, true), Some(Level::Low));
        assert_eq!(f.next(true, true), None);
        assert_eq!(f.next(true, false), None);
        // Restored: once.
        assert_eq!(f.next(false, true), Some(Level::Normal));
        assert_eq!(f.next(false, true), None);
        // Hidden without being minimized.
        assert_eq!(f.next(false, false), Some(Level::Low));
    }

    #[test]
    fn a_runtime_that_refuses_is_never_asked_again_and_logged_once() {
        let mut f = Follower::new();
        assert_eq!(f.next(true, true), Some(Level::Low));
        assert!(f.turn_off());
        assert!(!f.turn_off());
        assert_eq!(f.next(false, true), None);
        assert_eq!(f.next(true, true), None);
    }

    #[test]
    fn reverting_a_failed_transition_allows_retrying_without_clobbering_a_newer_one() {
        let mut f = Follower::new();
        assert_eq!(f.next(true, true), Some(Level::Low));
        f.revert(Level::Low);
        assert_eq!(f.next(true, true), Some(Level::Low));
        // A newer transition arrived before the stale revert: revert is ignored.
        assert_eq!(f.next(false, true), Some(Level::Normal));
        f.revert(Level::Low);
        assert_eq!(f.next(false, true), None);
    }
}
