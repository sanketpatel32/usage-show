param([switch]$Check, [switch]$Live, [switch]$Install)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The Windows .NET Framework 4.x compiler is required.'
}
$output = Join-Path $PSScriptRoot 'build'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$sources = (Join-Path $PSScriptRoot 'Tray.cs'), (Join-Path $PSScriptRoot 'Quota.cs'), (Join-Path $PSScriptRoot 'ExtraQuotas.cs')
$references = '/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.Web.Extensions.dll','/r:System.Net.Http.dll','/r:System.Security.dll'
$app = Join-Path $output 'UsageShow.exe'
$compiled = Join-Path $output 'UsageShow.Next.exe'

& $compiler /nologo /optimize+ /codepage:65001 /target:winexe "/out:$compiled" @references @sources
if ($LASTEXITCODE -ne 0) { throw 'Usage Show build failed.' }

if ($Check -or $Live) {
    $checks = Join-Path $output 'UsageShow.Check.exe'
    & $compiler /nologo /optimize+ /codepage:65001 /target:exe "/out:$checks" @references @sources
    if ($LASTEXITCODE -ne 0) { throw 'Usage Show check build failed.' }
    & $checks --check
    if ($LASTEXITCODE -ne 0) { throw 'Usage Show checks failed.' }
    if ($Live) { & $checks --live }
}

function Stop-UsageShow([string]$Path) {
    Get-Process -Name UsageShow -ErrorAction SilentlyContinue |
        Where-Object Path -EQ $Path |
        ForEach-Object { $_.Kill(); $_.WaitForExit() }
}

if ($Install) { Stop-UsageShow $app }
Move-Item -LiteralPath $compiled -Destination $app -Force
Write-Output $app

if ($Install) {
    $programs = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\UsageShow'
    New-Item -ItemType Directory -Path $programs -Force | Out-Null
    $installed = Join-Path $programs 'UsageShow.exe'
    Stop-UsageShow $installed
    Copy-Item -LiteralPath $app -Destination $installed -Force

    $startup = [Environment]::GetFolderPath('Startup')
    $shortcutPath = Join-Path $startup 'Usage Show.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $installed
    $shortcut.WorkingDirectory = $programs
    $shortcut.Arguments = ''
    $shortcut.Description = 'Show coding-agent quotas in the Windows notification area.'
    $shortcut.Save()
    Start-Process -FilePath $shortcutPath -WindowStyle Hidden
    Write-Output $shortcutPath
}
