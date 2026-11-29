$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir

$tier = "All"
$selfTest = $false
$targetIp = $null
$port = $null
$reportDir = Join-Path $scriptDir "reports"
$gradleOffline = $false

$i = 0
while ($i -lt $args.Count) {
    $raw = [string]$args[$i]
    $key = ""
    $inlineVal = $null

    $eqIdx = $raw.IndexOf("=")
    if ($eqIdx -gt 0) {
        $key = $raw.Substring(0, $eqIdx).TrimStart("-").ToLowerInvariant()
        $inlineVal = $raw.Substring($eqIdx + 1)
    }
    else {
        $key = $raw.TrimStart("-").ToLowerInvariant()
    }

    if ($key -eq "tier") {
        if ($null -ne $inlineVal) {
            $tier = $inlineVal
        }
        else {
            $i++
            if ($i -ge $args.Count) { throw "Missing value for $raw" }
            $tier = [string]$args[$i]
        }
    }
    elseif ($key -eq "selftest" -or $key -eq "self-test") {
        $selfTest = $true
    }
    elseif ($key -eq "targetip" -or $key -eq "target-ip") {
        if ($null -ne $inlineVal) {
            $targetIp = $inlineVal
        }
        else {
            $i++
            if ($i -ge $args.Count) { throw "Missing value for $raw" }
            $targetIp = [string]$args[$i]
        }
    }
    elseif ($key -eq "port") {
        if ($null -ne $inlineVal) {
            $port = [string]$inlineVal
        }
        else {
            $i++
            if ($i -ge $args.Count) { throw "Missing value for $raw" }
            $port = [string]$args[$i]
        }
    }
    elseif ($key -eq "reportdir" -or $key -eq "report-dir") {
        if ($null -ne $inlineVal) {
            $reportDir = $inlineVal
        }
        else {
            $i++
            if ($i -ge $args.Count) { throw "Missing value for $raw" }
            $reportDir = [string]$args[$i]
        }
    }
    elseif ($key -eq "reporoot" -or $key -eq "repo-root") {
        if ($null -ne $inlineVal) {
            $repoRoot = $inlineVal
        }
        else {
            $i++
            if ($i -ge $args.Count) { throw "Missing value for $raw" }
            $repoRoot = [string]$args[$i]
        }
    }
    elseif ($key -eq "gradleoffline" -or $key -eq "gradle-offline") {
        $gradleOffline = $true
    }
    else {
        throw "Unknown argument: $raw"
    }

    $i++
}

$dotnetRoot = Join-Path $repoRoot "dotnet_sdk"
$dotnetExe = Join-Path $dotnetRoot "dotnet.exe"
if (-not (Test-Path $dotnetExe)) {
    Write-Error "Portable .NET SDK not found at '$dotnetExe'."
    exit 1
}

$env:DOTNET_ROOT = $dotnetRoot
$env:PATH = "$dotnetRoot;$env:PATH"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"

if (-not $selfTest -and ($tier -ieq "All" -or $tier -ieq "Tier2" -or $tier -ieq "Tier4")) {
    $locks = Get-CimInstance Win32_Process | Where-Object {
        $_.Name -eq "WindowsAgent.exe" -or ($_.Name -eq "dotnet.exe" -and $_.CommandLine -like "*WindowsAgent*")
    }
    if ($locks) {
        Write-Warning "Detected running WindowsAgent process(es). Windows build checks may fail with MSB3027 file lock."
    }
}

$harnessDir = Join-Path $scriptDir "E2EHarness"
$harnessProj = Join-Path $harnessDir "E2EHarness.csproj"
$assetsJson = Join-Path $harnessDir "obj\project.assets.json"

if (-not (Test-Path $assetsJson)) {
    Write-Host "[E2E] Generating offline project assets (zero NuGet packages)..."
    & $dotnetExe restore $harnessProj --nologo
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Offline restore of E2EHarness failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
}

Write-Host "[E2E] Building E2EHarness (Release, --no-restore, UseAppHost=false)..."
& $dotnetExe build $harnessProj -c Release --no-restore --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "Build of E2EHarness failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

$outDir = Join-Path $harnessDir "bin\Release\net9.0"
$harnessDll = Join-Path $outDir "E2EHarness.dll"
$harnessExe = Join-Path $outDir "E2EHarness.exe"

if (-not (Test-Path $harnessDll)) {
    Write-Error "Expected harness assembly not found at '$harnessDll'."
    exit 1
}
if (Test-Path $harnessExe) {
    Write-Error "WDAC policy violation: unsigned apphost '$harnessExe' was emitted despite UseAppHost=false."
    exit 1
}

$harnessArgs = @("--tier", $tier, "--report-dir", $reportDir, "--repo-root", $repoRoot)
if ($selfTest) {
    $harnessArgs += "--self-test"
}
if (-not [string]::IsNullOrWhiteSpace($targetIp)) {
    $harnessArgs += @("--target-ip", $targetIp)
}
if (-not [string]::IsNullOrWhiteSpace($port)) {
    $harnessArgs += @("--port", $port)
}
if ($gradleOffline) {
    $harnessArgs += "--gradle-offline"
}

& $dotnetExe $harnessDll @harnessArgs
exit $LASTEXITCODE
