[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-p]{32}$')][string]$ChromeExtensionId,
    [Parameter(Mandatory)][ValidatePattern('^[a-p]{32}$')][string]$EdgeExtensionId,
    [Parameter(Mandatory)][string]$NativeHostPath,
    [string]$ManifestDirectory = (Join-Path $PSScriptRoot 'dev')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Registrasi native messaging development hanya berjalan pada Windows.' }
$NativeHostPath = [IO.Path]::GetFullPath($NativeHostPath)
if (-not (Test-Path -LiteralPath $NativeHostPath -PathType Leaf)) {
    throw "Executable native host tidak ditemukan: $NativeHostPath"
}
$utf8 = New-Object System.Text.UTF8Encoding($false)
New-Item -ItemType Directory -Path $ManifestDirectory -Force | Out-Null

function Write-HostManifest([string]$Name, [object]$Content) {
    $path = Join-Path $ManifestDirectory $Name
    $json = $Content | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($path, $json, $utf8)
    return $path
}

function Register-HostManifest([string]$RegistryPath, [string]$ManifestPath) {
    $key = "HKCU:\Software\$RegistryPath\id.monitoring.kantor.agent"
    New-Item -Path $key -Force | Out-Null
    Set-Item -Path $key -Value $ManifestPath
}

$chromiumPath = Write-HostManifest 'chromium.json' ([ordered]@{
    name = 'id.monitoring.kantor.agent'
    description = 'Native messaging host Monitoring Kantor — development'
    path = $NativeHostPath
    type = 'stdio'
    allowed_origins = @("chrome-extension://$ChromeExtensionId/", "chrome-extension://$EdgeExtensionId/")
})
$firefoxPath = Write-HostManifest 'firefox.json' ([ordered]@{
    name = 'id.monitoring.kantor.agent'
    description = 'Native messaging host Monitoring Kantor — development'
    path = $NativeHostPath
    type = 'stdio'
    allowed_extensions = @('monitoring-kantor@example.local')
})

Register-HostManifest 'Google\Chrome\NativeMessagingHosts' $chromiumPath
Register-HostManifest 'Microsoft\Edge\NativeMessagingHosts' $chromiumPath
Register-HostManifest 'Mozilla\NativeMessagingHosts' $firefoxPath
Write-Host "Manifest development ditulis ke $ManifestDirectory"
Write-Host 'Registrasi HKCU selesai. Ini bukan force-install atau konfigurasi produksi.'
