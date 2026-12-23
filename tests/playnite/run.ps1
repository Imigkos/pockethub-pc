# CI: runs PocketHub PC and a real Playnite side by side, plays a game, and checks what the add-on reported.
param([Parameter(Mandatory)][string]$PocketHub, [Parameter(Mandatory)][string]$Screenshots)
$ErrorActionPreference = 'Stop'
$log = "$env:LOCALAPPDATA\PocketHub\PC\pockethub-pc.log"
$data = "$env:APPDATA\Playnite"

function Wait-For([string]$what, [int]$seconds, [scriptblock]$test) {
    for ($i = 0; $i -lt $seconds; $i++) { if (& $test) { "OK: $what"; return }; Start-Sleep 1 }
    throw "Timed out waiting for: $what"
}
function Save-Screen([string]$name) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
    [System.Drawing.Graphics]::FromImage($bitmap).CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    New-Item -ItemType Directory -Force $Screenshots | Out-Null
    $bitmap.Save("$Screenshots\$name.png")
    "SCREENSHOT-$name-BASE64:" + [Convert]::ToBase64String([IO.File]::ReadAllBytes("$Screenshots\$name.png"))
}
function In-Log([string]$text) { (Test-Path $log) -and [bool](Select-String -Path $log -SimpleMatch $text -Quiet) }

# A game that runs for a while, then quits by itself.
New-Item -ItemType Directory -Force C:\testgame | Out-Null
Set-Content C:\testgame\game.cs 'class Game { static void Main() { System.Threading.Thread.Sleep(40000); } }'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /out:C:\testgame\TestGame.exe C:\testgame\game.cs
if ($LASTEXITCODE) { throw 'csc failed' }

$release = Invoke-RestMethod https://api.github.com/repos/JosefNemec/Playnite/releases/latest -Headers @{ Authorization = "Bearer $env:GH_TOKEN" }
$asset = $release.assets | Where-Object name -Match '^Playnite\d+\.exe$' | Select-Object -First 1 # not the 1065to1067.exe patches
if (!$asset) { throw "No installer in $($release.assets.name)" }
"Playnite $($release.tag_name): $($asset.name)"
Invoke-WebRequest $asset.browser_download_url -OutFile C:\playnite-setup.exe
# The installer opens Playnite when it is done, so wait for the installer alone (-Wait would wait for Playnite too).
$setup = Start-Process C:\playnite-setup.exe -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/DIR=C:\Playnite' -PassThru
if (!$setup.WaitForExit(120000)) { throw 'The Playnite installer did not finish' }
Start-Sleep 5
Get-Process Playnite* | Stop-Process -Force
Start-Sleep 2
# Killed while starting, Playnite would offer safe mode (without add-ons) next time. Start from nothing instead; CI machine only.
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This test erases Playnite data; it only runs in CI.' }
Remove-Item -Recurse -Force $data -ErrorAction SilentlyContinue
$playnite = 'C:\Playnite\Playnite.DesktopApp.exe'
if (!(Test-Path $playnite)) { Get-ChildItem C:\Playnite -ErrorAction SilentlyContinue; throw 'Playnite did not install' }
# Playnite registers its links when it runs; here the test does, so PocketHub can find it before the first run.
New-Item -Force 'HKCU:\Software\Classes\Playnite\shell\open\command' -Value "`"$playnite`" --uridata `"%1`"" | Out-Null
New-Item -ItemType Directory -Force "$data\Extensions\PocketHub_PC" | Out-Null
# A database path is what makes Playnite skip its first-run wizard.
@{ DatabasePath = "$data\library"; FirstTimeWizardComplete = $true } | ConvertTo-Json | Set-Content "$data\config.json"
Copy-Item -Recurse "$PSScriptRoot\testgame" "$data\Extensions\PocketHub_Test"
# An older add-on is there: PocketHub PC must bring it up to date by itself.
Set-Content "$data\Extensions\PocketHub_PC\extension.yaml" "Id: PocketHub_PC`nVersion: 0.1"

$app = Start-Process $PocketHub -PassThru
try {
    Wait-For 'PocketHub PC updated the add-on' 30 { Test-Path "$data\Extensions\PocketHub_PC\PocketHubPlaynite.dll" }
    $desk = Start-Process $playnite -PassThru
    Wait-For 'the add-on connected' 120 { In-Log 'Playnite is open (add-on 1.0)' }
    Wait-For 'the game started' 60 { In-Log 'Test Game started (process ' }
    $line = (Select-String -Path $log -SimpleMatch 'Test Game started (process ' | Select-Object -First 1).Line
    if ($line -notmatch "process $((Get-Process TestGame).Id)\)") { throw "Wrong process: $line" }
    Wait-For 'the library arrived' 30 { In-Log 'library with 1 games' }
    Save-Screen 'playnite-running'
    Wait-For 'the game stopped' 90 { In-Log 'Test Game stopped' }
    Start-Sleep 8
    $saved = Get-Content "$env:LOCALAPPDATA\PocketHub\PC\playnite-library.json" -Raw
    $saved
    $game = ($saved | ConvertFrom-Json).games[0]
    if (!$game.installed -or $game.genres[0] -ne 'Test genre' -or $game.playtime -le 7200) { throw 'The saved library is wrong' }
    Start-Process $playnite -ArgumentList '--shutdown'
    Wait-For 'Playnite said goodbye' 30 { In-Log 'Playnite closed' }
}
finally {
    '--- PocketHub PC log'; Get-Content $log -ErrorAction SilentlyContinue
    '--- Playnite logs'; Get-Content "$data\playnite.log", "$data\extensions.log" -Tail 60 -ErrorAction SilentlyContinue
    Save-Screen 'playnite-end'
    Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue
    if ($desk) { Stop-Process -Id $desk.Id -Force -ErrorAction SilentlyContinue }
}
