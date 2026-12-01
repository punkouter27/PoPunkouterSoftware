# training-dashboard.ps1 - a self-updating local page for a cloud training job (cloud-train.ps1).
#   powershell -File docs\unite\tasks\poboxunreal\training-dashboard.ps1 [-Job pbu-...] [-EveryMinutes 5] [-Once] [-NoOpen]
# Every few minutes it reads the job's job.json, status.json and train.log from the bucket and rewrites
# runs/training-dashboard.html, which reloads itself every 60 s. It stops (after a final write) when the job ends.
# Nothing is published: the page is a local file.
param(
    [string]$Job = '',
    [double]$EveryMinutes = 5,
    [switch]$Once,
    [switch]$NoOpen
)
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot   # this task folder
$Cfg = Get-Content (Join-Path $Root 'cloud/cloud.json') -Raw | ConvertFrom-Json
$Jobs = "gs://$($Cfg.bucket)/jobs"
$Gcloud = (Get-Command gcloud -ErrorAction SilentlyContinue)?.Source
if (-not $Gcloud) { $Gcloud = Join-Path $env:LOCALAPPDATA 'Google/Cloud SDK/google-cloud-sdk/bin/gcloud.cmd' }
$Out = Join-Path $Root 'runs/training-dashboard.html'
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null

function Read-Gs([string]$url) {
    $o = & $Gcloud storage cat $url "--project=$($Cfg.project)" 2>$null
    if ($LASTEXITCODE) { $null } else { ($o | ForEach-Object { "$_" }) -join "`n" }
}
function Enc([string]$s) { [System.Net.WebUtility]::HtmlEncode($s) }

if (-not $Job) {
    $names = & $Gcloud storage ls "$Jobs/" "--project=$($Cfg.project)" 2>$null | Where-Object { $_ -match '/jobs/(pbu-[^/]+)/$' } | ForEach-Object { $Matches[1] }
    $Job = @($names | Sort-Object)[-1]
    if (-not $Job) { throw 'no cloud jobs found' }
}

function Chart([double[]]$x, [double[]]$y, [string]$label, [string]$fmt, [double]$fixedMax = 0) {
    $w = 640; $h = 170; $pl = 46; $pr = 12; $pt = 12; $pb = 24
    if ($y.Count -lt 2) { return "<div class='chart'><h3>$label</h3><p class='muted'>waiting for data</p></div>" }
    $xmin = $x[0]; $xmax = $x[-1]; if ($xmax -le $xmin) { $xmax = $xmin + 1 }
    $ymin = 0.0; $ymax = $fixedMax -gt 0 ? $fixedMax : [math]::Max(1e-9, ($y | Measure-Object -Maximum).Maximum * 1.1)
    $pts = for ($i = 0; $i -lt $y.Count; $i++) {
        $px = $pl + ($x[$i] - $xmin) / ($xmax - $xmin) * ($w - $pl - $pr)
        $py = $pt + (1 - ($y[$i] - $ymin) / ($ymax - $ymin)) * ($h - $pt - $pb)
        '{0:0.#},{1:0.#}' -f $px, $py
    }
    $grid = foreach ($f in 0, 0.5, 1) {
        $gy = $pt + (1 - $f) * ($h - $pt - $pb); $v = $ymin + $f * ($ymax - $ymin)
        "<line x1='$pl' x2='$($w-$pr)' y1='$gy' y2='$gy' class='grid'/><text x='$($pl-6)' y='$($gy+4)' class='tick' text-anchor='end'>$($v.ToString($fmt))</text>"
    }
    $xl = "<text x='$pl' y='$($h-6)' class='tick'>$('{0:N1}M' -f ($xmin/1e6))</text><text x='$($w-$pr)' y='$($h-6)' class='tick' text-anchor='end'>$('{0:N1}M steps' -f ($xmax/1e6))</text>"
    $last = $y[-1].ToString($fmt)
    "<div class='chart'><h3>$label <span class='val'>$last</span></h3><svg viewBox='0 0 $w $h' role='img' aria-label='$label'>$($grid -join '')$xl<polyline points='$($pts -join ' ')' class='line'/></svg></div>"
}

function Write-Page {
    $j = Read-Gs "$Jobs/$Job/job.json"; $jj = $j ? ($j | ConvertFrom-Json) : $null
    $s = Read-Gs "$Jobs/$Job/status.json"; $ss = $s ? ($s | ConvertFrom-Json) : $null
    $log = Read-Gs "$Jobs/$Job/train.log"
    $state = $ss ? $ss.state : 'starting'
    $alive = $false
    if ($jj) { $vm = & $Gcloud compute instances list "--filter=name=$($jj.vm)" '--format=value(name)' "--project=$($Cfg.project)" 2>$null; $alive = [bool]$vm }
    $ended = $state -match '^(finished|failed|interrupted)'
    if (-not $ended -and -not $alive -and $jj -and ([datetimeoffset]::UtcNow - [datetimeoffset]$jj.started).TotalMinutes -gt 10) { $state = 'lost'; $ended = $true }

    $rows = @()
    if ($log) {
        foreach ($m in [regex]::Matches($log, '(?m)^it\s+(\d+)\s+steps\s+([\d,]+)\s+wall\s+(\d+)s\s+(\d+)\s+sps\s+ret\s+(-?[\d.]+)\s+len\s+([\d.]+)s\s+fall\s+([\d.]+)')) {
            $rows += [pscustomobject]@{ It = [int]$m.Groups[1].Value; Steps = [double]($m.Groups[2].Value -replace ',', ''); Wall = [int]$m.Groups[3].Value
                Sps = [int]$m.Groups[4].Value; Ret = [double]$m.Groups[5].Value; Len = [double]$m.Groups[6].Value; Fall = [double]$m.Groups[7].Value }
        }
    }
    # keep the charts light: at most ~400 points
    $step = [math]::Max(1, [math]::Ceiling($rows.Count / 400)); $pick = @(for ($i = 0; $i -lt $rows.Count; $i += $step) { $rows[$i] }); if ($rows.Count) { $pick += $rows[-1] }
    $X = [double[]]($pick | ForEach-Object Steps)
    $now = Get-Date
    $hours = $jj ? [math]::Round((((($ended -and $ss) ? [datetimeoffset]$ss.time : [datetimeoffset]::UtcNow) - [datetimeoffset]$jj.started).TotalHours), 2) : 0
    $cap = $jj ? $jj.hours_cap : 0
    $usd = [math]::Round($hours * $Cfg.approxUsdPerHour, 2)
    $last = $rows.Count ? $rows[-1] : $null
    $pct = $cap ? [math]::Min(100, [math]::Round(100 * $hours / $cap)) : 0
    $tail = $log ? (($log -split "`n") | Select-Object -Last 12) -join "`n" : '(no log yet: the VM syncs it every 5 minutes)'
    $badge = switch -regex ($state) { 'finished' { 'ok' } 'fail|lost|interrupt' { 'bad' } default { 'run' } }
    $refresh = $ended ? '' : "<meta http-equiv='refresh' content='60'>"
    $kpi = if ($last) {
        "<div class='kpis'><div><b>$('{0:N1}' -f ($last.Steps/1e6))M</b><span>steps</span></div><div><b>$($last.Len.ToString('0.00')) s</b><span>episode length</span></div><div><b>$($last.Fall.ToString('0.00'))</b><span>fall rate</span></div><div><b>$($last.Sps)</b><span>steps/s</span></div></div>"
    } else { "<p class='muted'>Training hasn't logged yet.</p>" }
    $html = @"
<!doctype html><html lang='en'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>$refresh
<title>Cloud Training Status</title>
<style>
:root{--bg:#f7f7f5;--card:#fff;--fg:#1d1d1b;--muted:#6b6b66;--line:#2f6fdb;--grid:#e4e4df;--ok:#1f8a4c;--bad:#c0392b;--run:#2f6fdb}
@media (prefers-color-scheme:dark){:root{--bg:#151514;--card:#1f1f1d;--fg:#ececea;--muted:#9a9a94;--line:#6ea1ff;--grid:#33332f;--ok:#4cc27e;--bad:#ff6b5b;--run:#6ea1ff}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.45 system-ui,-apple-system,Segoe UI,sans-serif}
main{max-width:900px;margin:0 auto;padding:20px 16px 40px}h1{font-size:22px;margin:0 0 4px}h3{font-size:14px;margin:0 0 6px;color:var(--muted);font-weight:600}
.card{background:var(--card);border-radius:12px;padding:16px;margin-top:14px;box-shadow:0 1px 2px rgba(0,0,0,.06)}
.muted{color:var(--muted)}.badge{display:inline-block;padding:2px 10px;border-radius:99px;color:#fff;font-weight:600;font-size:13px}
.ok{background:var(--ok)}.bad{background:var(--bad)}.run{background:var(--run)}
.kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(140px,1fr));gap:10px}.kpis div{display:flex;flex-direction:column}.kpis b{font-size:22px}.kpis span{color:var(--muted);font-size:13px}
.bar{height:8px;background:var(--grid);border-radius:99px;overflow:hidden;margin-top:8px}.bar i{display:block;height:100%;background:var(--run)}
.charts{display:grid;grid-template-columns:1fr;gap:14px}@media(min-width:760px){.charts{grid-template-columns:1fr 1fr}}
svg{width:100%;height:auto}.line{fill:none;stroke:var(--line);stroke-width:2}.grid{stroke:var(--grid)}.tick{fill:var(--muted);font-size:11px}.val{color:var(--fg);float:right}
pre{white-space:pre-wrap;word-break:break-all;font-size:12px;margin:0;color:var(--muted)}
</style></head><body><main>
<h1>Cloud training: $(Enc ($jj ? $jj.run : $Job))</h1>
<div class='muted'>$(Enc $Job) · $(Enc ($jj ? "$($jj.machine), $($jj.zone)" : '')) · skill $(Enc ($jj -and $jj.skill ? $jj.skill : '?'))</div>
<div class='card'><span class='badge $badge'>$(Enc $state)</span> &nbsp; $hours h of $cap h cap · about `$$usd of credit
<div class='bar'><i style='width:$pct%'></i></div></div>
<div class='card'>$kpi
<p class='muted' style='margin:10px 0 0'>Good signs: episode length climbing, fall rate dropping below 1.00. The release bar is fewer than 1 fall per minute in all 10 test conditions, checked after the run comes home.</p></div>
<div class='card charts'>
$(Chart $X ([double[]]($pick | ForEach-Object Len)) 'Episode length (s)' '0.00')
$(Chart $X ([double[]]($pick | ForEach-Object Fall)) 'Fall rate (share of episodes)' '0.00' 1.0)
$(Chart $X ([double[]]($pick | ForEach-Object Ret)) 'Reward per episode' '0')
$(Chart $X ([double[]]($pick | ForEach-Object Sps)) 'Speed (steps/s)' '0')
</div>
<div class='card'><h3>End of the log</h3><pre>$(Enc $tail)</pre></div>
<p class='muted'>Updated $($now.ToString('yyyy-MM-dd HH:mm')) · $(if ($ended) { 'the job has ended; this page no longer refreshes' } else { "refreshes every minute; new data every $EveryMinutes min" })</p>
</main></body></html>
"@
    [IO.File]::WriteAllText($Out, $html)
    Write-Host ("{0:HH:mm} {1} {2} h, {3} log rows -> {4}" -f $now, $state, $hours, $rows.Count, $Out)
    return $ended
}

$ended = Write-Page
if (-not $NoOpen) { Start-Process $Out }
while (-not $Once -and -not $ended) {
    Start-Sleep -Seconds ([int]($EveryMinutes * 60))
    try { $ended = Write-Page } catch { Write-Host "update failed: $_" }
}
