<#
.SYNOPSIS
    Builds the portable RigProof.exe (self-contained single file, no .NET install needed on the target PC).
.EXAMPLE
    ./build.ps1            # publishes to ./dist
#>
[CmdletBinding()]
param(
    [string]$Output = (Join-Path $PSScriptRoot 'dist')
)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet test --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Unit tests failed.' }

    if (Test-Path $Output) { Remove-Item $Output -Recurse -Force }
    dotnet publish src/RigProof.App/RigProof.App.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None -p:DebugSymbols=false -o $Output --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

    $exe = Join-Path $Output 'RigProof.exe'
    '{0}  ({1:N1} MB)' -f $exe, ((Get-Item $exe).Length / 1MB)
}
finally {
    Pop-Location
}
