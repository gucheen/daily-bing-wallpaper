param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
$version = '7.1.1'
$expectedHash = '8a5a6711c3766a6e5fb74f280ba0e3551e719ce94538d901fdbd1f8f9920b3f0'
$destinationPath = [IO.Path]::GetFullPath($Destination)
$download = Join-Path ([IO.Path]::GetTempPath()) "daily-wallpaper-innosetup-$version-x64.exe"

Invoke-WebRequest "https://github.com/jrsoftware/issrc/releases/download/is-7_1_1/innosetup-$version-x64.exe" -OutFile $download
if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $expectedHash) {
    throw 'Inno Setup download checksum mismatch'
}
$installation = Start-Process -FilePath $download -ArgumentList @(
    '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER', '/NOICONS',
    '/MERGETASKS=!fileassoc', ('/DIR="' + $destinationPath + '"')
) -WindowStyle Hidden -Wait -PassThru
if ($installation.ExitCode -ne 0) { throw "Inno Setup installation failed: $($installation.ExitCode)" }

$compiler = Join-Path $destinationPath 'ISCC.exe'
$engine = Join-Path $destinationPath 'ISCmplr.dll'
if (-not (Test-Path -LiteralPath $compiler) -or -not (Test-Path -LiteralPath $engine)) {
    throw "Inno Setup compiler missing in $destinationPath"
}
$actualVersion = (& $compiler --version | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $actualVersion -ne $version) {
    throw "Inno Setup compiler version verification failed (got '$actualVersion', expected '$version')"
}
Write-Output "Installed Inno Setup $version at $compiler"
