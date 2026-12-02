# 001 — Windows http.sys ACLs, Lexicographic Version Compare & Unescaped HTML Filenames

## Summary
Inspecting Housekeeper for Windows `v0.1.0` against lessons learned in RouteSweep for Windows revealed three latent failure modes:
1. `Program.cs` used `System.Net.HttpListener`, which can fail with `Access is denied` on non-admin or hardened Windows PCs.
2. `SystemEngines.CheckSelfUpdateAsync` compared versions with `string.Compare`, which misorders `"0.10.0"` as older than `"0.9.0"`.
3. `wwwroot/index.html` interpolated folder and file names directly into `innerHTML` without HTML escaping.

## Root Cause
Early `v0.1.0` prototype relied on `http.sys`, lexicographic version comparison, and raw template-literal HTML interpolation.

## Detection & Prevention
- Replaced `HttpListener` with pure loopback `TcpListener` (`LoopbackHttpServer.cs`).
- Replaced `string.Compare` with numeric `SystemEngines.IsNewerVersion` + regression test Suite 8 (`0.10.0 > 0.9.0`).
- Added `SystemEngines.IsProtectedPath` guard + regression test Suite 9.
- Added `esc()` and `jsStr()` HTML escaping across `wwwroot/index.html`.
- Automated static drift check `script/check_harness.py` blocks `HttpListener`, `Assembly.Location`, and version drift.

## Evidence
- `src/Housekeeper.Windows/LoopbackHttpServer.cs`, `src/Housekeeper.Core/SystemEngines.cs`, `tests/Housekeeper.Core.Tests/Program.cs`, `script/check_harness.py`.
