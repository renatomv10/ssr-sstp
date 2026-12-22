$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$python = Join-Path $PSScriptRoot ".venv\Scripts\python.exe"
if (-not (Test-Path $python)) {
    Write-Host "Criando ambiente virtual..." -ForegroundColor Cyan
    python -m venv .venv
    & (Join-Path $PSScriptRoot ".venv\Scripts\pip.exe") install -r requirements.txt
}

Write-Host "Iniciando Emulador SSR / SSTP em http://127.0.0.1:8088 ..." -ForegroundColor Green
& $python -m uvicorn app.main:app --host 127.0.0.1 --port 8088 --reload
