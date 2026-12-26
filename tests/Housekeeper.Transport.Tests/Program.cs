using Housekeeper.Core;
using System.Runtime.InteropServices;
using System.Text.Json;
int ok = 0, bad = 0;
void Check(bool success, string label) { Console.WriteLine($"{(success ? "PASS" : "FAIL")} {label}"); if (success) ok++; else bad++; }
const string repo = "https://github.com/aghamorad/Housekeeper-Windows";
const string tag = "v0.3.0", name = "Housekeeper-0.3.0-Windows-x64.zip";
string offer = repo + "/releases/download/" + tag + "/";
string sha = new string('a', 64);
using var intelOnly = JsonDocument.Parse(JsonSerializer.Serialize(new { tag_name = tag, html_url = repo + "/releases/tag/" + tag, draft = false, prerelease = false, assets = new[] { new { name, browser_download_url = offer + name }, new { name = "SHA256SUMS.txt", browser_download_url = offer + "SHA256SUMS.txt" } } }));
Check(SystemEngines.SelectWindowsAsset(intelOnly.RootElement, Architecture.X64).AssetName == name, "matching x64 archive selected");
Check(SystemEngines.SelectWindowsAsset(intelOnly.RootElement, Architecture.Arm64).AssetName == null, "missing ARM64 package not silently replaced by x64");
Check(SystemEngines.ParseExpectedSha256(sha + "  " + name, name) == sha, "one exact checksum accepted");
Check(SystemEngines.ParseExpectedSha256(sha + "  " + name + "\n" + new string('b', 64) + "  " + name, name) == null, "ambiguous manifest requires new review");
Check(!SystemEngines.IsNewerVersion("0.3.0-preview", "0.2.2"), "preview is not a newer stable release");
await Offline.Run(Check);
Console.WriteLine($"{ok} passed / {bad} failed"); return bad == 0 ? 0 : 1;
