# Housekeeper for Windows — Agent Instructions & Harness Rules

## Architecture
- `src/Housekeeper.Core/`: Pure `net10.0` cross-platform library (Cloudflare Clean VPN X25519 + WARP + Clean IPv4 scanner, Safe Quarantine, Space Lens, Speed Test, Iranian DNS presets, numeric SemVer self-updater).
- `src/Housekeeper.Windows/`: `net10.0-windows` WinForms System Tray + pure loopback `TcpListener` HTTP/1.1 host (`LoopbackHttpServer.cs`) + Hovering Two-Sheet Maroon Liquid Glass UI (`wwwroot/index.html`) with interactive spotlight tutorial.
- `tests/Housekeeper.Core.Tests/`: Zero-NuGet regression suite (9 suites).

## Mandatory Invariants
1. **Never permanently delete user files** — always move to `~/Housekeeper Quarantine` and enforce `SystemEngines.IsProtectedPath`.
2. **Never use `HttpListener` or `Assembly.Location`** in `Housekeeper.Windows` (`LoopbackHttpServer` avoids `http.sys` ACL errors; `Environment.ProcessPath` works in single-file builds).
3. **Never use lexicographic `string.Compare` for version checks** — always use `SystemEngines.IsNewerVersion`.
4. **Always HTML-escape dynamic filenames/output (`esc()` / `jsStr()`)** in `wwwroot/index.html`.
5. **Keep `"Made by Morad"` visible** and keep `"More Apps by Morad"` strictly limited to public repos (never link `RANT`).

## Verification Commands
```bash
python3 script/check_harness.py
bash script/package_windows.sh
```
