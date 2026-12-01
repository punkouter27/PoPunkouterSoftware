# Opens the training Benchmark page (benchmark/page.html) for the PoBoxUnreal task: one button runs ~10 s of the real
# training loop (ppo.py) and records step time, machine and machine load in benchmark/history.json (commit it to
# compare laptops; export.py writes the newest steps_per_s into every card, R42). -Run: no page; runs one Benchmark in this console, records it and exits 0 (recorded) or 1.
$ErrorActionPreference = 'Stop'
$py = Join-Path $PSScriptRoot '.venv/Scripts/python.exe'
if (-not (Test-Path $py)) {
    Write-Host 'Creating the training environment (.venv from requirements.txt)...'
    uv venv (Join-Path $PSScriptRoot '.venv') --python 3.12
    uv pip install --python $py -r (Join-Path $PSScriptRoot 'requirements.txt')
}
& $py (Join-Path $PSScriptRoot 'benchmark/serve.py') @args
exit $LASTEXITCODE
