#!/usr/bin/env python3
"""Housekeeper for Windows Harness & Drift Checker (stdlib-only)."""
from __future__ import annotations
import pathlib, re, struct, sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
ERRORS: list[str] = []
CHECKS: list[str] = []

def ok(m: str) -> None: CHECKS.append(f"[PASS] {m}")
def fail(m: str) -> None: ERRORS.append(f"[FAIL] {m}")
def read(rel: str) -> str:
    p = ROOT / rel
    if not p.exists(): fail(f"Missing {rel}"); return ""
    return p.read_text(encoding="utf-8")

core_v = re.search(r"<Version>([^<]+)</Version>", read("src/Housekeeper.Core/Housekeeper.Core.csproj"))
win_v = re.search(r"<Version>([^<]+)</Version>", read("src/Housekeeper.Windows/Housekeeper.Windows.csproj"))
sys_v = re.search(r'CurrentVersion\s*=\s*"([^"]+)"', read("src/Housekeeper.Core/SystemEngines.cs"))
vers = { "Core.csproj": core_v.group(1) if core_v else "", "Windows.csproj": win_v.group(1) if win_v else "", "SystemEngines.cs": sys_v.group(1) if sys_v else "" }
if len(set(vers.values())) != 1 or "" in vers.values(): fail(f"Version mismatch: {vers}")
else: ok(f"Version {next(iter(vers.values()))} aligned across Core, Windows, and SystemEngines")

ico = ROOT / "Resources/Icon.ico"
if not ico.exists(): fail("Missing Resources/Icon.ico")
else:
    raw = ico.read_bytes()
    r, t, c = struct.unpack("<HHH", raw[:6])
    if r == 0 and t == 1 and c >= 4: ok(f"Resources/Icon.ico valid ({c} sizes, {len(raw)} bytes)")
    else: fail("Resources/Icon.ico invalid header")

cs_files = list((ROOT / "src").rglob("*.cs"))
bad = []
for f in cs_files:
    txt = f.read_text(encoding="utf-8")
    if re.search(r"\bHttpListener\b", txt): bad.append(f"{f.relative_to(ROOT)}: HttpListener banned")
    if re.search(r"\bAssembly\.GetExecutingAssembly\(\)\.Location\b", txt): bad.append(f"{f.relative_to(ROOT)}: Assembly.Location banned")
if bad:
    for b in bad: fail(b)
else: ok(f"Windows portability static checks clean across {len(cs_files)} C# files")

html = read("src/Housekeeper.Windows/wwwroot/index.html")
if "Made by Morad" not in html: fail("index.html missing Made by Morad")
elif "function jsStr(s) { return esc(JSON.stringify(" not in html: fail("index.html jsStr must escape HTML")
elif "rant-game" in html.lower(): fail("index.html must never link private RANT")
else: ok("Windows UI attribution, HTML escaping, and privacy invariants verified")

notes = sorted((ROOT / "docs/failures").glob("*.md")) if (ROOT / "docs/failures").exists() else []
if not notes: fail("Missing docs/failures/*.md")
else: ok(f"Failure memory present ({len(notes)} notes)")

release = read("src/Housekeeper.Core/WindowsRelease.cs")
runner = read("src/Housekeeper.Windows/UpdateRunner.cs")
if all(x in release for x in ("SHA256SUMS.txt","AllowAutoRedirect = false","StageExeAsync","ExpectedSha256")) and "WindowsUpdateSwap.Apply" in runner:
    ok("Release verification and rollback wired; run Transport.Tests for behavioral evidence")
else:
    fail("Release verification/rollback wiring missing")

for c in CHECKS: print(c)
for e in ERRORS: print(e, file=sys.stderr)
print(f"\nHarness Check Summary: {len(CHECKS)} passed, {len(ERRORS)} failed")
sys.exit(0 if not ERRORS else 1)
