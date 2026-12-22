// The window's own frame on the screens drawn without the top bars (two-row top bar S4): before the app is ready, the
// engine error screen and the root error screen. A window without the system's title bar (chrome.rs) must still move
// and close there: a 32 px drag strip (the start screen is a drag area itself, index.html) and, on Windows, the window
// buttons above everything, the start screen included.
import { windowChrome } from "./windowChrome";
import { WindowControls } from "./WindowControls";

/** Room at the top of an error screen for the drag strip; none with the system's title bar. */
export const bootFramePad = () => (windowChrome() === "none" ? "" : "pt-[32px]");

export function BootFrame({ error }: { error?: boolean }) {
  const chrome = windowChrome();
  if (chrome === "none") return null;
  return (
    <>
      {error && <div data-tauri-drag-region="" data-q-boot-drag="" className="fixed top-0 inset-x-0 h-[32px]" />}
      {chrome === "custom" && (
        <div className="fixed top-0 right-0 z-[10001]">
          <WindowControls />
        </div>
      )}
    </>
  );
}
