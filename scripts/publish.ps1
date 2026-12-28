[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    $local = Join-Path $root '.tools\dotnet'
    if (Test-Path -LiteralPath (Join-Path $local 'dotnet.exe')) {
        $env:DOTNET_ROOT = $local
        $env:PATH = "$local;$env:PATH"
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $stage = Join-Path $root ('artifacts\publish-' + [Guid]::NewGuid().ToString('N'))
    $output = Join-Path $root 'dist'
    dotnet publish .\TiebaAssistant.App\TiebaAssistant.App.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:PublishTrimmed=false -p:DebugType=embedded -p:DebugSymbols=true -o $stage
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
    $files = @(Get-ChildItem -LiteralPath $stage -Force)
    if ($files.Count -ne 1 -or $files[0].Name -ne 'TiebaAssistant.exe') {
        throw "Unexpected publish contents at $stage : $($files.Name -join ', ')"
    }
    [IO.Directory]::CreateDirectory($output) | Out-Null
    $other = @(Get-ChildItem -LiteralPath $output -Force | Where-Object Name -ne 'TiebaAssistant.exe')
    if ($other.Count -ne 0) { throw "Unexpected files in dist: $($other.Name -join ', ')" }
    $target = Join-Path $output 'TiebaAssistant.exe'
    Move-Item -LiteralPath $files[0].FullName -Destination $target -Force
    Remove-Item -LiteralPath $stage
    if (@(Get-ChildItem -LiteralPath $output -Force).Count -ne 1) { throw 'Invalid distribution' }
    Get-Item -LiteralPath $target | Select-Object FullName, Length
    Get-FileHash -LiteralPath $target -Algorithm SHA256 | Format-List
} finally {
    Pop-Location
}
