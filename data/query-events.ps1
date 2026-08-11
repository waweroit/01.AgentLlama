$since = (Get-Date).AddMinutes(-15)
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -ErrorAction SilentlyContinue |
    Where-Object { $_.ProviderName -in @('.NET Runtime', 'Application Error') -or $_.Message -like '*llama-agent*' } |
    Select-Object -First 20 TimeCreated, ProviderName, Id, Message |
    Format-List
