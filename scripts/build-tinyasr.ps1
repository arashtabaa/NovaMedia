# Builds tinyasr.dll for Windows x64 from the pinned upstream commit.
# Upstream ships a static library; Nova Media loads it through P/Invoke, so this adds cdylib
# to the crate types in the throwaway checkout. No model files are downloaded here.
param(
    [string]$Commit = "caecfc07cc1ebc5cc13337642ae7641c56455a6d",
    [string]$OutDir = "third_party/tinyasr"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot -Parent
$work = Join-Path $repo "artifacts/tinyasr-src"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Force (Split-Path $work -Parent) | Out-Null

git clone --filter=blob:none --no-checkout https://github.com/dkaraush/tinyasr.git $work
if ($LASTEXITCODE -ne 0) { throw "tinyasr clone failed" }
git -C $work sparse-checkout init --cone
git -C $work sparse-checkout set src include
git -C $work checkout $Commit
if ($LASTEXITCODE -ne 0) { throw "tinyasr checkout $Commit failed" }
# Files outside the sparse cone that the build needs.
git -C $work checkout $Commit -- Cargo.toml LICENSE README.md

$cargoToml = Join-Path $work "Cargo.toml"
$text = Get-Content $cargoToml -Raw
$text = $text.Replace('crate-type = ["rlib", "staticlib"]', 'crate-type = ["rlib", "staticlib", "cdylib"]')
Set-Content $cargoToml $text -Encoding utf8

rustup target add x86_64-pc-windows-msvc
if ($LASTEXITCODE -ne 0) { throw "rustup target add failed" }
# Static CRT: the shipped DLL must not depend on a separately installed VC++ runtime.
$env:RUSTFLAGS = "-C target-feature=+crt-static"
cargo build --manifest-path (Join-Path $work "Cargo.toml") --release --features c-api --target x86_64-pc-windows-msvc
if ($LASTEXITCODE -ne 0) { throw "tinyasr cargo build failed" }

$dll = Join-Path $work "target/x86_64-pc-windows-msvc/release/tinyasr.dll"
if (-not (Test-Path $dll)) { throw "tinyasr.dll was not produced at $dll" }
$dest = Join-Path $repo $OutDir
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item $dll (Join-Path $dest "tinyasr.dll") -Force
Copy-Item (Join-Path $work "LICENSE") (Join-Path $dest "tinyasr-LICENSE.txt") -Force
$built = Join-Path $dest "tinyasr.dll"
$handle = [System.Runtime.InteropServices.NativeLibrary]::Load((Resolve-Path $built).Path)
try {
    foreach ($export in @("tinyasr_version", "tinyasr_load_file", "tinyasr_file_new", "tinyasr_file_push", "tinyasr_file_next", "tinyasr_session_new", "tinyasr_session_push", "tinyasr_session_finish", "tinyasr_session_set_context", "tinyasr_session_free")) {
        $address = [IntPtr]::Zero
        if (-not [System.Runtime.InteropServices.NativeLibrary]::TryGetExport($handle, $export, [ref]$address) -or $address -eq [IntPtr]::Zero) {
            throw "tinyasr.dll does not export $export"
        }
    }
} finally {
    [System.Runtime.InteropServices.NativeLibrary]::Free($handle)
}
Write-Host "tinyasr.dll: $((Get-Item $built).Length) bytes from $Commit; C API exports verified"
