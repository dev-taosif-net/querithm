# Release verification

## A4. Windows benchmark and native Linux webview

- [ ] On Windows, run `pnpm bench` with the Docker fixture on an idle machine. Start by checking metrics 1, 4, 7, 11, 22 and 23, which the last Windows baseline in [architecture §14](../ARCHITECTURE.md#14-performance-gates-and-benchmark-procedure) marked over budget. Also check whether the previously reported SQLite file-grant error still interrupts the benchmark.
- [ ] Measure startup and the applicable UI metrics in the packaged Windows app. Launch the executable directly with `QUERITHM_BENCH=1` and collect `querithm/bench/app-*.json` from the app's OS data directory. The `--app` wrapper uses Unix process tools. Record headless and native results separately.
- [ ] On Linux, rerun metrics 3, 4 and 12 in the native WebKitGTK app with `WEBKIT_DISABLE_COMPOSITING_MODE` unset and set. The existing decision is to keep compositing on. Record the two runs and revisit that decision only if the native results warrant it.
- [ ] Profile reproducible misses before changing code. Record the build, fixture, platform, results and any accepted baseline in architecture §§14 and 16.

## D0. Keyring bypass coverage

- [ ] In a packaged Tauri app, open a passwordless profile and verify the native request path skips credential-store lookup. Open a password-authenticated fixture profile as the control. The existing Rust and dev-bridge tests cover the decision in isolation.

## App Themes startup measurement

- [ ] On a packaged app, measure the interval between the native window showing and the first webview paint. Check that the splash and the first rendered frame use the saved app theme in both fixed-theme and match-system modes. Start with Windows and repeat on the other release platforms as available. The build and webview timings already recorded in the spec do not cover this interval. [Theme architecture](../app-themes/architecture.md)
