# Changelog

## 0.2.1 (6 Dec 2026)

- A manual "Program path" for a subscription program (Codex, Claude Code, ...) that points at a folder or file that no longer exists is no longer ignored in silence. Rimling still falls back to finding the program itself, but now says so in the status line and in the settings ("The path you entered for ... no longer exists. Rimling ignored it and is using the program it found instead."), shows the same note in the setup assistant, and offers a "Clear path" button. Nothing is cleared without you clicking it.
- On Windows, a path into an old versioned Microsoft Store install folder is flagged when a newer version sits next to it.
- Windows: Rimling now also looks for the Microsoft Store install of Codex and for its app alias (`%LOCALAPPDATA%\Microsoft\WindowsApps\codex.exe`). The exact Store folder layout has not been verified on a Windows machine yet; if Rimling still cannot find Codex, enter the path to `codex.exe` by hand and tell us where it was.
- The support report shows only whether the path is none, ok, missing or stale (never the path itself).
- New texts in all 14 languages.

## 0.2.0 (28 Sep 2026)

See [UPDATE_0.2.0.md](UPDATE_0.2.0.md) (German).
