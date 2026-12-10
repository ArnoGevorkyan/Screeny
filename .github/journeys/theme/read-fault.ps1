param([Parameter(Mandatory)][string] $Observation)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Observation -PathType Leaf)) { return }
$exit = Get-Content -LiteralPath $Observation | Select-String '^EARLY EXIT pid=(\d+) utc=(\S+)' | Select-Object -Last 1
if (-not $exit) { return }
$screenyPid = [uint32]$exit.Matches[0].Groups[1].Value
$detectedAt = [DateTimeOffset]::Parse($exit.Matches[0].Groups[2].Value).LocalDateTime
$filter = @{
    LogName = 'Application'
    ProviderName = 'Application Error'
    Id = 1000
    StartTime = $detectedAt.AddSeconds(-30)
}
try {
    $events = @(Get-WinEvent -FilterHashtable $filter)
} catch {
    if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound,*') { throw }
    $events = @()
}

foreach ($event in $events) {
    $fields = @{}
    foreach ($field in ([xml]$event.ToXml()).Event.EventData.Data) {
        $fields[[string]$field.Name] = [string]$field.'#text'
    }
    if ($fields.AppName -ne 'Screeny.exe' -or $fields.ProcessId -notmatch '^0x([0-9a-f]{1,8})$' -or
        [Convert]::ToUInt32($Matches[1], 16) -ne $screenyPid) { continue }
    $module = if ($fields.ModuleName -match '^[a-z0-9_.-]+$') { $fields.ModuleName } else { 'unavailable' }
    $code = if ($fields.ExceptionCode -match '^(0x)?[0-9a-f]{8}$') { $fields.ExceptionCode } else { 'unavailable' }
    Write-Output "Application Error 1000: utc=$($event.TimeCreated.ToUniversalTime().ToString('O')) pid=$screenyPid module=$module exception=$code"
    return
}
Write-Output "No matching Application Error 1000 for Screeny pid=$screenyPid."
