# Build the optional Windows x64 renderer. Requires Git, Cargo and a Windows linker.
$ErrorActionPreference = 'Stop'
if (!(& rustc -vV | Select-String '^host: x86_64-pc-windows-')) {
    throw 'Build the optional renderer with an x64 Windows Rust toolchain.'
}
$revision = 'b8cf0b581fc3df214bc77757a590cfe22c87eea3'
$remote = 'https://github.com/gelenmedya/rustyfiles.git'
$upstream = Join-Path $PSScriptRoot 'upstream'
function Invoke-GlassGit {
    & git -C $upstream @args
    if ($LASTEXITCODE -ne 0) { throw 'Could not get rf-glass.' }
}
if (!(Test-Path -LiteralPath $upstream)) {
    $null = New-Item -ItemType Directory -Path $upstream
    Invoke-GlassGit init --quiet
    Invoke-GlassGit remote add origin $remote
    Invoke-GlassGit sparse-checkout set crates/rf-glass
    Invoke-GlassGit fetch --depth=1 --filter=blob:none origin $revision
    Invoke-GlassGit checkout --quiet --detach $revision
}
if ((Invoke-GlassGit rev-parse HEAD) -ne $revision -or (Invoke-GlassGit status --porcelain)) {
    throw "Expected a clean rf-glass checkout at $revision in $upstream."
}
$target = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $PSScriptRoot 'target' }
& cargo build --manifest-path (Join-Path $PSScriptRoot 'Cargo.toml') --locked --release --target-dir $target
if ($LASTEXITCODE -ne 0) { throw 'Native build failed.' }
$bin = Join-Path $PSScriptRoot 'bin/win-x64'
$null = New-Item -ItemType Directory -Force -Path $bin
Copy-Item -LiteralPath (Join-Path $target 'release/wall_glass.dll') -Destination (Join-Path $bin 'wall_glass.dll')
