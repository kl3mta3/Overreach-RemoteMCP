# Quick reachability check against a running Overreach server, from a client PC that has
# already trusted the server certificate. Needs a bearer token from a completed pairing.
#
#   .\scripts\test-connection.ps1 -ServerName Xilften
#   .\scripts\test-connection.ps1 -ServerName Xilften -Port 8765 -Token <token>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ServerName,
    [int]$Port = 8765,
    [string]$Token = $env:OVERREACH_MCP_TOKEN
)
$ErrorActionPreference = 'Stop'
if (-not $Token) { $Token = Read-Host 'Bearer token' }
$uri = "https://${ServerName}:$Port/health"
$result = Invoke-RestMethod -Uri $uri -Headers @{ Authorization = "Bearer $Token" } -Method Get
$result | Format-List
Write-Host "MCP endpoint: https://${ServerName}:$Port/mcp"
