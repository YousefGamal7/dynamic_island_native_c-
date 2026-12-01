param (
    [string]$Title = "Antigravity Build Complete",
    [string]$Message = "Native WPF Dynamic Island is running with ~30 MB RAM",
    [string]$Type = "success",
    [string]$Source = "Antigravity",
    [int]$Port = 3030
)

$payload = @{ title = $Title; message = $Message; type = $Type; source = $Source } | ConvertTo-Json
Invoke-RestMethod -Uri "http://127.0.0.1:$Port/notify" -Method Post -Body $payload -ContentType "application/json"
