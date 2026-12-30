# Builds the installer: menu package + program files -> 7z archive -> appended to SetupStub.exe.
# The Setup project runs it after every build.
param([string]$Bin, [string]$Stub, [string]$Work, [string]$Output, [string]$SdkTools)
$ErrorActionPreference = 'Stop'

$Bin = (Resolve-Path $Bin).Path.TrimEnd('\')
$stage = Join-Path $Work 'stage'
$archive = Join-Path $Work 'files.7z'
Remove-Item $stage, $archive -Recurse -Force -ErrorAction SilentlyContinue
New-Item $stage -ItemType Directory -Force | Out-Null

# Windows App SDK brings texts of its controls in 80+ languages, and 7Rar has only English
$names = Get-ChildItem $Bin -Recurse -File | ForEach-Object { $_.FullName.Substring($Bin.Length + 1) } |
    Where-Object { $_ -notmatch '\.(pdb|xml|ilk|exp|lib)$|^7Rar-Setup' -and
                   ($_ -notmatch '^[a-z]{2,3}(-\w+)+\\' -or $_ -match '^en-us\\') }
foreach ($required in '7Rar.exe', '7z.dll', '7z.exe', '7RarShell.dll', '7z.sfx', '7zCon.sfx', 'Uninstall.exe', 'License.txt') {
    if ($names -notcontains $required) { throw "$required is not in $Bin. Build the whole solution." }
}
foreach ($name in $names) {
    $target = Join-Path $stage $name
    New-Item (Split-Path $target) -ItemType Directory -Force | Out-Null
    Copy-Item (Join-Path $Bin $name) $target
}

$makeappx = Join-Path $SdkTools 'makeappx.exe'
# /nv: the manifest names program files that are not in the package
& $makeappx pack /o /nv /d (Join-Path $PSScriptRoot 'Package') /p (Join-Path $stage '7RarMenu.msix') | Out-Null
if ($LASTEXITCODE) { throw "makeappx failed: $LASTEXITCODE" }

# Uninstall.exe removes exactly the files of this list
$list = @($names) + '7RarMenu.msix'
if ($list -match '[^\x20-\x7e]') { throw 'Uninstall.exe supports only ASCII file names.' }
[IO.File]::WriteAllText((Join-Path $stage 'files.lst'), (($list -join "`r`n") + "`r`n"), [Text.Encoding]::ASCII)

# The decoder in Setup supports only LZMA without filters
Push-Location $stage
try { & (Join-Path $Bin '7z.exe') a $archive * -r -m0=LZMA -mf=off -md=32m -ms=64m -mx=7 -bso0 -bsp0 }
finally { Pop-Location }
if ($LASTEXITCODE) { throw "7z failed: $LASTEXITCODE" }

$out = [IO.File]::Create($Output)
try {
    foreach ($part in $Stub, $archive) {
        $in = [IO.File]::OpenRead($part)
        try { $in.CopyTo($out) } finally { $in.Dispose() }
    }
}
finally { $out.Dispose() }
Remove-Item $stage -Recurse -Force
Write-Host "$Output ($([math]::Round((Get-Item $Output).Length / 1MB, 1)) MB, $($list.Count) files)"
