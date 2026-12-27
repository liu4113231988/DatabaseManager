param (
    [Parameter(Mandatory)]
    [string] $PackagePath,
    [switch] $Managed
)

$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackagePath).Path
$exe = Join-Path $package 'DatabaseManager.exe'
$log = Join-Path $package 'smoke.log'
foreach ($file in @($exe, (Join-Path $package 'sqlite3mc.dll'), (Join-Path $package 'Config/Template/Data/profiles.db3'))) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing Native AOT package file: $file" }
}
$label = if ($Managed) { 'Windows x64' } else { 'Native AOT' }
# 记录原始字节数，便于在后续依赖升级时直接比较相同发布类型。
$packageBytes = (Get-ChildItem -LiteralPath $package -Recurse -File | Measure-Object -Property Length -Sum).Sum
Write-Host "$label executable bytes: $((Get-Item -LiteralPath $exe).Length); package bytes: $packageBytes"
if ($Managed) {
    foreach ($file in @('coreclr.dll', 'hostfxr.dll', 'System.Private.CoreLib.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $package $file) -PathType Leaf)) { throw "Missing self-contained Windows runtime: $file" }
    }
    if (Get-ChildItem -LiteralPath $package -Recurse -Filter 'NPOI*.dll' -File) { throw 'Unexpected NPOI library' }
}
$forbidden = if ($Managed) { @('Profiles') } else { @('coreclr.dll', 'hostfxr.dll', 'Profiles') }
foreach ($name in $forbidden) {
    if (Test-Path -LiteralPath (Join-Path $package $name)) { throw "Unexpected ${label} package entry: $name" }
}

$work = (New-Item -ItemType Directory -Path (Join-Path $env:TEMP "dbm-aot-$([Guid]::NewGuid())")).FullName
Write-Host "$label smoke results: $work"
foreach ($suite in @('p0', 'p2')) {
    $process = Start-Process -FilePath $exe -ArgumentList '--smoke', "--$suite" -WorkingDirectory $work -PassThru
    try {
        if (!$process.WaitForExit(180000)) {
            $process.Kill()
            throw "$label $suite timed out"
        }
        if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $work "artifacts/$suite-ui/passed.txt"))) {
            throw "$label $suite failed with exit code $($process.ExitCode)"
        }
        Write-Host "$label $suite passed"
    }
    catch {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log }
        throw
    }
    finally {
        $process.Dispose()
    }
}
