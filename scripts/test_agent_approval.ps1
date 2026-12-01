param (
    [string]$Agent = "Antigravity",
    [string]$Prompt = "Allow agent to run 'dotnet publish -c Release'?",
    [int]$Port = 3030
)

$payload = @{ agent = $Agent; prompt = $Prompt; timeout = 60 } | ConvertTo-Json
Write-Host "Waiting for Accept/Reject click on the Dynamic Island..." -ForegroundColor Cyan
$res = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/agent/approval" -Method Post -Body $payload -ContentType "application/json"
$res | Format-List
