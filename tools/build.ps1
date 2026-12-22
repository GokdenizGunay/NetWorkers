# Yayınlanacak kurulum dosyasını üretir: publish\NetWorkers-Kurulum.exe
param(
    [string]$Version = "1.3.0",
    [string]$Output = (Join-Path $PSScriptRoot "..\publish"),
    [int]$Quality = 9
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
New-Item -ItemType Directory -Force $Output | Out-Null
$Output = (Resolve-Path $Output).Path
$work = Join-Path $Output "obj-$Version"
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
$app = Join-Path $work "app"
$stub = Join-Path $work "stub"

# NativeAOT bağlayıcısı Visual Studio'yu vswhere ile bulur.
$env:PATH += ";${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
$numbers = @("-p:Version=$Version", "-p:FileVersion=$Version.0", "-p:AssemblyVersion=$Version.0", "-p:InformationalVersion=$Version")

function Publish($project, $target, $extra) {
    dotnet publish (Join-Path $root "src\$project\$project.csproj") -c Release -r win-x64 -o $target -v q --nologo @numbers @extra
    if ($LASTEXITCODE -ne 0) { throw "$project derlenemedi" }
}
# Kurulum programı diğerlerinden bağımsızdır; onlarla aynı anda derlenir.
$aot = Start-Process dotnet -NoNewWindow -PassThru -ArgumentList (@("publish", "`"$(Join-Path $root 'src\NetWorkers.Setup\NetWorkers.Setup.csproj')`"", "-c", "Release", "-r", "win-x64", "-o", "`"$stub`"", "-v", "q", "--nologo") + $numbers)
$null = $aot.Handle

# Hizmet uygulamayı da içerir; ikisi aynı klasörde aynı .NET dosyalarını paylaşır.
$common = @("--self-contained", "true", "-p:DebugType=none", "-p:SatelliteResourceLanguages=tr")
Publish "NetWorkers.Service" $app $common
Publish "NetWorkers" $app $common
$aot.WaitForExit()
if ($aot.ExitCode -ne 0) { throw "NetWorkers.Setup derlenemedi" }
Get-ChildItem $app -Recurse -Filter *.pdb | Remove-Item
Copy-Item (Join-Path $stub "NetWorkers.Setup.exe") $app

$setup = Join-Path $Output "NetWorkers-Kurulum.exe"
dotnet run (Join-Path $root "tools\pack.cs") -- $app (Join-Path $stub "NetWorkers.Setup.exe") $setup $Quality
if ($LASTEXITCODE -ne 0) { throw "Paketlenemedi" }
"SHA-256: " + (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
