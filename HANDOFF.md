# Housekeeper for Windows — Agent Handoff

## Project Overview
- **Repo / Folder:** `/Users/Morad/C3PO/Housekeeper-Windows` (symlinked to `/Volumes/SANDISK-MO/AI Work/Projects/Housekeeper-Windows`)
- **GitHub:** `https://github.com/aghamorad/Housekeeper-Windows`
- **Architecture:** .NET 8 (`Housekeeper.Core` pure `net8.0` library + `Housekeeper.Windows` WinForms System Tray + pure loopback `TcpListener` HTTP/1.1 host + Hovering Two-Sheet Maroon Liquid Glass UI + `Housekeeper.Core.Tests` 9-suite regression runner).

## Current State (2026-12-17) — `v0.2.2`
- **Local PC Storage Check & Optional Local Ollama Q&A (`Program.cs`, `wwwroot/index.html`):**
  - Added `/api/review` (`ReviewPc()`) and the Overview **Talk to Housekeeper → Check my PC** card so users can check free drive space and clean-up candidates offline with zero setup.
  - Added optional `/api/ask` (`AskAsync()`) wiring to local Ollama (`127.0.0.1:11434`, `qwen2.5:3b` on >=15 GiB RAM PCs or `qwen2.5:1.5b` otherwise) for plain-language storage questions.
- **Security Hardening (`3f8c2c2`, `LoopbackHttpServer.cs`, `SystemEngines.cs`):**
  - Blocked cross-site localhost CSRF requests and enforced fail-closed SHA-256 verification during 1-click in-app self-updates.
- **Verified & Packaged:** `script/check_harness.py` (`5/5`), `Housekeeper.Core.Tests` (`10/10` suites), `scan_ui_slop.py` (`0 BAN / 0 WARN`), cross-compiled `Housekeeper-0.2.2-Windows-x64.zip` and `Housekeeper-0.2.2-Windows-arm64.zip` + `SHA256SUMS.txt`.

## Previous State (2026-12-02) — `v0.2.0` / `v0.2.1`
- **Hardened Windows Portability & Security (lessons from RouteSweep for Windows):**
  - Replaced `HttpListener` with pure `TcpListener(IPAddress.Loopback, 0)` (`LoopbackHttpServer.cs`) — zero `http.sys` ACL errors, zero UAC elevation, zero Windows Firewall prompts.
  - Added single-instance Mutex + Named-Pipe wake-up, isolated Edge/Chrome/Brave App Mode shell (`--user-data-dir`, `--disable-extensions`, default-browser fallback), and real multi-resolution `Resources/Icon.ico` extracted from macOS Housekeeper's `AppIcon.icns`.
  - Fixed lexicographic version comparison bug with numeric `SystemEngines.IsNewerVersion` (`0.10.0 > 0.9.0`), added `SystemEngines.IsProtectedPath` refusal guard before Quarantine moves, and HTML-escaped all dynamic filenames in `wwwroot/index.html`.
- **Hovering Two-Sheet Maroon Liquid Glass UI + 4-Step Interactive Spotlight Guided Tutorial:**
  - Upgraded to Rule 15 Hovering Two-Sheet Maroon Liquid Glass (Dark & Light themes, `A-`/`A`/`A+` zoom + `Ctrl+`/`Ctrl-`, Space Lens folder drill-down, 1-click Open Quarantine Folder, Update Available pop-up, More Apps by Morad including RouteSweep).
  - Added first-launch 4-step spotlight + curved-arrow speech-bubble tutorial (replayable via **Guide**).
- **Harness Engineering & Packaging (`AGENTS.md`, `docs/failures/001`, `script/check_harness.py`, `script/package_windows.sh`):**
  - Packaged self-contained single-file `Housekeeper-0.2.0-Windows-x64.zip` and `Housekeeper-0.2.0-Windows-arm64.zip` + `SHA256SUMS.txt`.
