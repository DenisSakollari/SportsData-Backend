$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
if (!(Test-Path '.env')) { Copy-Item '.env.example' '.env'; Write-Host 'Created local .env. Edit credentials before using live mode.' }
docker compose up --build -d
if ($LASTEXITCODE -ne 0) { throw 'Docker failed. Start Docker Desktop and check docker compose logs.' }
Write-Host 'Open http://localhost:8080 after the containers start. View logs with docker compose logs -f api.'
