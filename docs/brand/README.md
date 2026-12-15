# Querithm brand assets

The mark: a Q built from table cells. A ring of seven cells (the three outer corners are quarter circles, so the ring
fits one circle) and the cell of the bottom-right corner, which sits loose, 24 units out along the diagonal: that step is the tail.
It has no background in any theme. Every file below is drawn from the same geometry: a 3 × 3 grid of 96-unit cells
with 20-unit gaps, the centre left empty.

| File | Use |
|---|---|
| `querithm-logo.svg` | Master app icon, square with padding. Source of every generated icon. |
| `querithm-mark.svg` | The mark cropped tight, for small UI sizes (top bar). |
| `querithm-mark-16.svg` | Drawn on the 16 px grid, where the normal drawing goes soft. Same as `public/favicon.svg`. |
| `querithm-wordmark.svg` | Mark + name, for light backgrounds. |
| `querithm-wordmark-dark.svg` | Mark + name, for dark backgrounds. |
| `querithm-icon-dark.svg`, `querithm-icon-brand.svg` | The mark on a rounded tile (dark, or white on the brand blue). Not used by the app. |
| `querithm-mono-white.svg`, `querithm-mono-black.svg` | One colour, for print and stamps. |

Colours: ring `#38BDF8 → #2F6FED → #1D4ED8`, tail `#67E8F9 → #06B6D4`. On a white start screen the ring starts at
`#0EA5E9` and the tail runs `#06B6D4 → #0891B2`, so both stay readable.

## Where the mark is used

| Place | File |
|---|---|
| App icons (window, taskbar, Dock, Start menu, Linux desktop entry, Windows Store tiles) | `src-tauri/icons/*` |
| Windows installer (.exe) icon, uninstaller icon, header and welcome/finish sidebar | `src-tauri/tauri.conf.json` → `bundle.windows.nsis`, images in `src-tauri/installer/` |
| Windows MSI banner and welcome dialog | `bundle.windows.wix`, images in `src-tauri/installer/` |
| macOS disk image background | `bundle.macOS.dmg`, `src-tauri/installer/dmg-background.png` |
| Start screen and its animation | `index.html` (`#splash`), `public/boot-splash.css` |
| Top bar, welcome screen, About | `src/app/Logo.tsx` |
| Browser tab (dev web mode) | `public/favicon.svg` |
| README | the two wordmarks |

Keep `icons/icon.png` (512 px) first in `bundle.icon`: on Linux and macOS the app window takes the first PNG of that
list as its icon, and Linux installs every listed PNG into the icon theme at its size.

## Regenerating

App icons, after changing `querithm-logo.svg`:

```bash
pnpm tauri icon docs/brand/querithm-logo.svg
rm -rf src-tauri/icons/android src-tauri/icons/ios   # mobile targets are not built
cp docs/brand/querithm-logo.svg src-tauri/icons/icon.svg
```

`icon.ico` is then rebuilt from hand-checked PNGs (16, 24, 32, 48, 64 and 256 px; the 16 px one is
`querithm-mark-16.svg` drawn on its pixel grid), because the generated 16 px icon is blurry. Use a tool that stores
every frame as an 8-bit RGBA PNG (not BMP: ImageMagick writes frames under 256 px as BMP unless told otherwise), since
the test below reads only that format; keep the 16 px image first. The 256 px image is `icons/128x128@2x.png` as generated: Windows
shows that frame on the desktop and in Explorer's large views, so a badly cropped one breaks the installed app's icon.
`scripts/__tests__/appIcons.test.ts` checks that every frame holds the whole mark.

The installer images are fixed sizes and must be 24-bit BMP for NSIS and WiX:

| File | Size |
|---|---|
| `nsis-header.bmp` | 150 × 57 |
| `nsis-sidebar.bmp` | 164 × 314 |
| `wix-banner.bmp` | 493 × 58 (the installer writes its title on the left, so keep the left side white) |
| `wix-dialog.bmp` | 493 × 312 (the picture fills the left 164 px; the installer writes on the white right side) |
| `dmg-background.png` | 660 × 400 (app icon at 180, 170; Applications at 480, 170) |
