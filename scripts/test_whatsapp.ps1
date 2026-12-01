param (
    [string]$Sender = "Sarah Jenkins",
    [string]$Message = "Hey! Testing native WPF WhatsApp pill!",
    [int]$Port = 3030
)

$payload = @{ title = $Sender; message = $Message; type = "whatsapp"; source = "WhatsApp"; icon = "whatsapp" } | ConvertTo-Json
Invoke-RestMethod -Uri "http://127.0.0.1:$Port/notify" -Method Post -Body $payload -ContentType "application/json"
