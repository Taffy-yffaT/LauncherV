# WinUI theme system acceptance report

Date: 2026-11-30
Build: Debug, `net8.0-windows10.0.22621.0`, x64
Evidence root: `.build-state/live-acceptance-20261130/`

## Summary

The latest Debug build passed with zero errors and zero warnings. The video presenter teardown still clears the source and detaches the custom `MediaPlayer` before disposal. A later closeout removes the fullscreen presenter transition: launcher intro playback keeps its normal, unmaximized window geometry while hiding the title bar; restoration is implemented but the latest end-to-end reset path still needs a clean live run. The same playback presentation event now covers game-loading playback, and the visible return button has been removed while keyboard return remains. The settings detail page now retains a fixed-width navigation column, uses a separate palette-derived surface, and slides right on entry / left on exit on cubic Bézier splines; Enter toggles a focused ToggleSwitch. V Legacy and V Classic layered loading previously reached a drawn first frame; the V New / GTA Online first-frame regression was separately reproduced and fixed, with focused renderer tests added.

The work is not a full release sign-off. Mouse-click skip and audible overlap of rapid UI WAVs were not independently verified. Signed-in account theme entitlement and live playback of IV, V New, Online, and VI were also outside this run.

## Results

| Area | Result | Evidence |
| --- | --- | --- |
| Debug build with WinUI Analyzer 0.8.0 (`PrivateAssets=all`) | PASS, latest closeout build: 0 errors, 0 warnings | `.build-state/windowed-theme-playback/build.log` |
| Localized launcher strings | PASS, 253 keys in each of `zh-CN`, `en`, `ja`, `zh-Hant` | Parsed `launcher-strings.json` |
| Interactive XAML automation IDs | PASS, 68 controls scanned; none missing or duplicated | XML scan of project XAML |
| Connection routing smoke | PASS, 17 checks | Temporary net8 harness linked `tests/connection-smoke/Program.cs` |
| Theme store | PASS, all six packages installed, reloaded, and uninstalled | `.build-state/theme-store-acceptance-final/ThemeStoreAcceptance.exe` |
| Renderer JavaScript syntax and V renderer harness | PASS; one first-frame signal, two layers drawn before it, HUD layers present | `node --check`; `.build-state/v-legacy-webview/v-legacy-smoke.mjs` |
| V Legacy live WebView | PASS: `ls14` selected, prepared, drawn, and first frame accepted; two-layer HUD rendered | `.build-state/live-acceptance-20261130/42-v10-game-loading-3s.png`; WinApp debug output |
| V Classic live WebView | PASS: `loadingscreen1` selected, prepared, drawn, and first frame accepted | `.build-state/live-acceptance-20261130/49-vclassic-debug-loading.png`; WinApp debug output |
| V Classic scene loop completeness | PASS by manifest check: all 12 non-opening scenes included; omitted `loadingscreen20` appended | Current `assets/themeplayer/v-renderer.js` |
| Launcher intro window behavior | PASS visually: latest patch preserves unmaximized window bounds and hides title-bar chrome without entering fullscreen; Space and click skip remain wired in code (latest skip paths not independently re-verified) | `.build-state/windowed-theme-playback/home-before.png`, `intro-playing.png`; same bounds were observed during playback |
| Game-loading chrome | CODE PASS / LIVE VISUAL NOT RE-VERIFIED: game and intro share `PlaybackPresentationChanged`; the return button is removed, Esc/Backspace routes remain | `LauncherThemePlayback.xaml`, `LauncherThemePlayback.xaml.cs` |
| V New / GTA Online renderer | PASS, 4 focused tests for first-frame drawing in game/launcher modes against installed packs | `tests/edition-renderer/edition-renderer.test.mjs` |
| Official theme naming | PASS, six generated archive names and manifest display names match requested names, with stable IDs | `.build-state/theme-naming-check/` |
| Named package install | PASS, all six `.vitheme` files with spaces in their names installed, reloaded and uninstalled through the real store implementation | `.build-state/theme-store-acceptance/ThemeStoreAcceptance.csproj` run against `.build-state/theme-naming-check/` |
| Settings nav geometry / secondary surface | CODE PASS / live screenshot pending: 320-DIP navigation column remains fixed when detail opens; palette-derived detail surface is distinct, with high-contrast palette handling | `SettingsPane.xaml`, `SettingsPane.xaml.cs` |
| Settings page motion / Enter toggles | CODE PASS / UIA keyboard pass pending: negative-X entrance (left→right), negative-X exit (right→left), cubic Bézier `KeySpline`; Enter toggles focused `ToggleSwitch` once per key-down | `SettingsPane.xaml.cs` |
| Loading text punctuation | PASS in formatter: trim trailing ASCII / Chinese full-stop punctuation from custom information; V layout suffix remains authored ellipsis | `LauncherThemePlayback.xaml.cs`, `launcher-strings.json` |
| Launch sound routing | CODE PASS / WAV MIX NOT VERIFIED: selected sound explicitly starts before launch and button cannot double-register | `MainWindow.xaml.cs`, `MainWindow.Themes.cs` |
| Space-key intro skip | CODE PASS / latest windowed skip not independently re-verified; prior test was on the superseded fullscreen presenter | `.build-state/live-acceptance-20261130/41-space-skip-restored.png` (historical) |
| Mouse-click intro skip | NOT VERIFIED: desktop automation declined to foreground the non-foreground target window | WinApp UI foreground guard |
| Settings layout and UI sound selector | PASS visually at 1262x711; narrow category/detail layout and separate sound card fit and scroll | `.build-state/live-acceptance-20261130/44-v10-personalization.png`, `45-v10-theme-sound-card.png` |
| Rapid overlapping UI WAV playback | CODE UPDATED, MIX NOT VERIFIED: each trigger owns a separate player; no final loopback capture was made | `LauncherThemeSoundPlayer.cs` |
| Signed-in account color entitlements | NOT TESTED: the isolated account remained signed out | `.build-state/live-acceptance-20261130/44-v10-personalization.png` |

## Corrections made during acceptance

- The original fullscreen presenter test was superseded by a windowed playback implementation. The latest code keeps the overlapped presenter and resize border, hides only caption UI, and re-registers the custom title bar after playback cleanup.
- Fixed video teardown order: pause when allowed, clear `MediaPlayerElement.Source`, detach via `SetMediaPlayer(null)`, then remove and dispose. If detach fails, retry once and do not dispose a player still attached to the presenter.
- Sent the anonymous JSON heartbeat through the direct cookie-free client because the public proxy allowlist rejects requests with bodies; `InvalidOperationException` now degrades to unavailable presence instead of escaping the UI callback.
- V game loading now skips the authored opening scene, preserves the first manifest order, and appends any declared game scenes omitted from that order.
- Added debug-only stage messages for scene selection, resource readiness, drawing, and host first-frame acceptance.
- Added stable automation IDs to settings and repository flyout controls; added the private WinUI Analyzer package.

## Code review notes

The launcher is WinUI 3, not a WPF migration. The requested PowerToys `wpf-to-winui3-migration` skill was used only as a lifecycle/API reference. The latest Debug build emitted no warnings; an earlier build emitted eight `PRI249` resource-qualifier warnings for `THEME-PLAYER`, which were not suppressed. No Release publish or `dist` rebuild, narrow-window matrix, High Contrast session, actual launch WAV loopback, or signed-in account entitlement test was run. Loading playback title-bar absence is covered by shared code and XAML inspection but still needs a fresh live screenshot.

## Evidence chain

| Evidence | Finding | Path |
| --- | --- | --- |
| WER stowed context identified `CMediaPlayerPresenter::UpdateMediaPlayer` with `0x80004004`; source inspection found disposal without detaching the custom player | A native presenter/player lifetime error matched the crash site; teardown order was corrected and the final natural-end run passed | `LauncherThemePlayback.xaml.cs`; final fullscreen/restored screenshots above |
| Real WebView emitted `sceneSelected`, `sceneReady`, `frameDrawn`; C# logged accepted `firstFrame` | Layered V renderers now start at a game scene and avoid the preparation fallback in both tested variants | `assets/themeplayer/v-renderer.js`; V screenshots above |
| Six archives installed/reloaded/uninstalled; 17 connection smoke assertions passed | Theme resource/package validation and connection proxy allowlist regressions passed | `.build-state/theme-store-acceptance-final/`; `.build-state/connection-smoke-net8/` |
