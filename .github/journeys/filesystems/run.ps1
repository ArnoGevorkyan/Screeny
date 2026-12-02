param([Parameter(Mandatory = $true)][string]$Output)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not [IO.Path]::IsPathFullyQualified($Output)) { throw 'Output must be an absolute directory path' }
New-Item -ItemType Directory -Force -Path $Output | Out-Null
$log = Join-Path $Output 'filesystems.txt'
$work = Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { $Output }) ('screeny-filesystems-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$created = @()
$stage = 'setup'
try {
    Start-Transcript -Path $log -Force | Out-Null
    Write-Host 'Source-backed native probe: production storage sources, not the WinUI application assembly.'
    $stage = 'build'
    $build = Join-Path $work 'probe'
    dotnet build "$PSScriptRoot/Probe.csproj" -c Release -o $build -v quiet
    if ($LASTEXITCODE -ne 0) { throw "build expected=0 found=$LASTEXITCODE" }
    $stage = 'volumes'
    foreach ($fs in @('fat32', 'exfat')) {
        $used = @((Get-Volume | Where-Object DriveLetter | ForEach-Object { [string]$_.DriveLetter }) + (Get-PSDrive -PSProvider FileSystem | ForEach-Object { $_.Name }))
        $letter = @([char[]]'ZYXWVUTSRQPONMLKJIHGFED' | ForEach-Object { [string]$_ } | Where-Object { $_ -notin $used }) | Select-Object -First 1
        if (-not $letter) { throw 'drive letter expected=unused found=none' }
        $vhd = Join-Path $work "$fs.vhdx"
        $diskpart = Join-Path $work "$fs.txt"
        $created += $vhd
        @("create vdisk file=`"$vhd`" maximum=1024 type=expandable", "select vdisk file=`"$vhd`"", 'attach vdisk', 'convert mbr', 'create partition primary', "format fs=$fs quick label=SCREENY", "assign letter=$letter") | Set-Content -Path $diskpart -Encoding ascii
        & diskpart /s $diskpart
        if ($LASTEXITCODE -ne 0) { throw "diskpart expected=0 found=$LASTEXITCODE" }
        $image = Get-DiskImage -ImagePath $vhd
        $partition = @($image | Get-Disk | Get-Partition | Where-Object DriveLetter -eq $letter)
        if ($partition.Count -ne 1) { throw "owned partition expected=1 found=$($partition.Count)" }
        $actual = (Get-Volume -DriveLetter $letter).FileSystem
        Write-Host "VOLUME expected=$fs found=$actual letter=$letter"
        if ($actual -ine $fs) { throw "filesystem expected=$fs found=$actual" }
        $stage = "$fs-save-recovery"
        & dotnet (Join-Path $build 'Probe.dll') "${letter}:\ledger"
        if ($LASTEXITCODE -ne 0) {
            Write-Host "FAIL $stage expected=probe-exit-0 found=$LASTEXITCODE"
            $failed = $true
        }
    }
    if (-not $failed) { Write-Host 'PASS FAT32 and exFAT save recovery' }
} catch {
    Write-Host "FAIL stage=$stage $($_.Exception.Message)"
    $failed = $true
} finally {
    foreach ($vhd in $created) {
        if (Test-Path -LiteralPath $vhd) {
            try { Dismount-DiskImage -ImagePath $vhd -ErrorAction Stop } catch {
                $image = Get-DiskImage -ImagePath $vhd -ErrorAction SilentlyContinue
                if ($image -and $image.Attached) { Write-Host "FAIL cleanup expected=detached found=attached"; $failed = $true }
            }
        }
    }
    try { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop } catch { Write-Host 'FAIL cleanup expected=removed found=retained'; $failed = $true }
    Stop-Transcript | Out-Null
}
if ($failed) { exit 1 }
